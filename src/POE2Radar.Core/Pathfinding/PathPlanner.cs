using System.Diagnostics;
using POE2Radar.Core.Game;

namespace POE2Radar.Core.Pathfinding;

/// <summary>
/// Single entry point for draw-only path planning on the radar overlay. Given the live
/// terrain grid and a start/goal in grid coordinates, returns a short list of smoothed
/// grid waypoints, plus explicit planning status for diagnostics and rendering.
/// The cost to each target is worked out once and kept (<see cref="RouteField"/>), so asking again from
/// another position is almost free. Not thread-safe.
/// </summary>
public sealed class PathPlanner
{
    private const int MaxFields = 12;

    private sealed record Target(PathCell Goal, int Radius, PathCell[] Anchors)
    {
        public bool Matches(PathCell goal, int radius, IReadOnlyList<PathCell>? anchors)
            => Goal == goal && Radius == radius && Anchors.AsSpan().SequenceEqual((anchors ?? []).ToArray());
    }

    private sealed record Field(Target Target, RouteField Costs, int CandidateCount, bool IsPartial);

    private byte[]? _walkable;
    private RouteGrid? _grid;
    private readonly List<Field> _fields = new(); // most recently used last

    public readonly record struct RoutePlanResult(
        RoutePlanStatus Status,
        (int x, int y)? ResolvedGoal,
        IReadOnlyList<(int x, int y)> Waypoints,
        string FailureReason,
        double PlanMilliseconds,
        // Diagnostic fields populated for failure analysis.
        (int x, int y) StartCell = default,
        (int x, int y) GoalCell = default,
        bool StartSnapped = false,
        bool GoalSnapped = false,
        int CandidateCount = 0,
        int TerrainWidth = 0,
        int TerrainHeight = 0,
        bool IsPartial = false)
    {
        public static RoutePlanResult Failure(
            RoutePlanStatus status,
            string reason,
            double ms = 0,
            (int x, int y) startCell = default,
            (int x, int y) goalCell = default,
            bool startSnapped = false,
            bool goalSnapped = false,
            int candidateCount = 0,
            int terrainWidth = 0,
            int terrainHeight = 0)
            => new(status, null, Array.Empty<(int, int)>(), reason, ms,
                startCell, goalCell, startSnapped, goalSnapped, candidateCount, terrainWidth, terrainHeight, false);
    }

    /// <summary>
    /// Plan to a walkable candidate near the requested target. This avoids routing to a decorative
    /// centroid inside walls/scenery while keeping the marker itself at the real target location.
    /// </summary>
    public RoutePlanResult PlanToReachableTarget(
        Poe2Live.TerrainData terrain,
        (int x, int y) start,
        (int x, int y) goal,
        int goalSearchRadius = 24,
        IReadOnlyList<PathCell>? targetAnchors = null,
        IReadOnlyList<PathCell>? forcedWalkable = null,
        bool allowPartialPath = false)
    {
        var sw = Stopwatch.StartNew();

        if (terrain.Width <= 0 || terrain.Height <= 0 || terrain.Walkable.Length == 0)
            return RoutePlanResult.Failure(RoutePlanStatus.WaitingForTerrain, "terrain unavailable", sw.Elapsed.TotalMilliseconds,
                start, goal, false, false, 0, terrain.Width, terrain.Height);

        var grid = GridFor(terrain, forcedWalkable);
        var startCell = Clamp(new PathCell(start.x, start.y), terrain.Width, terrain.Height);
        var startSnapped = false;
        if (grid.NodeAt(startCell.X, startCell.Y) < 0)
        {
            var snapped = FindNearestWalkable(grid, startCell, maxRadius: 8);
            if (snapped is null)
                return RoutePlanResult.Failure(
                    RoutePlanStatus.NoWalkableStart,
                    "player is not on reachable walkable terrain",
                    sw.Elapsed.TotalMilliseconds,
                    (startCell.X, startCell.Y), goal, startSnapped, false, 0, terrain.Width, terrain.Height);
            startCell = snapped.Value;
            startSnapped = true;
        }

        var startNode = grid.NodeAt(startCell.X, startCell.Y);
        var goalCell = Clamp(new PathCell(goal.x, goal.y), terrain.Width, terrain.Height);
        var field = FieldFor(grid, startNode, goalCell, goalSearchRadius, targetAnchors, allowPartialPath, out var candidateCount);
        if (field is null)
            return RoutePlanResult.Failure(
                candidateCount == 0 ? RoutePlanStatus.NoReachableGoal : RoutePlanStatus.NoPath,
                candidateCount == 0 ? "no walkable cell near target" : "target area is not reachable from player",
                sw.Elapsed.TotalMilliseconds,
                (startCell.X, startCell.Y), goal, startSnapped, false, candidateCount, terrain.Width, terrain.Height);

        var route = field.Costs.Route(startNode);
        var waypoints = route.Select(c => (c.X, c.Y)).ToArray();
        return new RoutePlanResult(
            RoutePlanStatus.Planned,
            waypoints[^1],
            waypoints,
            field.IsPartial ? "partial path" : "",
            sw.Elapsed.TotalMilliseconds,
            (startCell.X, startCell.Y),
            goal,
            startSnapped,
            false,
            candidateCount,
            terrain.Width,
            terrain.Height,
            field.IsPartial);
    }

    /// <summary>
    /// The graph of this area. Doors stay open once seen: they leave the entity list when the player walks
    /// away, and a route must not break because of that.
    /// </summary>
    private RouteGrid GridFor(Poe2Live.TerrainData terrain, IReadOnlyList<PathCell>? forcedWalkable)
    {
        if (_grid is null || !ReferenceEquals(_walkable, terrain.Walkable)
            || _grid.Width != terrain.Width || _grid.Height != terrain.Height)
        {
            _fields.Clear();
            _walkable = terrain.Walkable;
            _grid = new RouteGrid(terrain.Walkable, terrain.Width, terrain.Height, forcedWalkable);
        }
        else if (forcedWalkable is not null && _grid.Open(forcedWalkable))
        {
            _fields.Clear();
        }
        return _grid;
    }

    private Field? FieldFor(
        RouteGrid grid, int start, PathCell goal, int radius, IReadOnlyList<PathCell>? anchors,
        bool allowPartialPath, out int candidateCount)
    {
        var known = _fields.FindIndex(f => f.Target.Matches(goal, radius, anchors));
        if (known >= 0)
        {
            var field = _fields[known];
            _fields.RemoveAt(known);
            // Dropped when the player got somewhere it does not cover, or a partial route is not wanted.
            if (field.Costs.Reaches(start) && (allowPartialPath || !field.IsPartial))
            {
                _fields.Add(field);
                candidateCount = field.CandidateCount;
                return field;
            }
        }

        var candidates = BuildGoalCandidates(grid, goal, radius, anchors);
        candidateCount = candidates.Count;
        if (candidateCount == 0) return null;

        var partial = false;
        var costs = new RouteField(grid, candidates.Select(c => grid.NodeAt(c.X, c.Y)));
        if (!costs.Reaches(start))
        {
            if (!allowPartialPath) return null;
            var nearest = RouteField.NearestReachable(grid, start, goal);
            if (nearest == start) return null;
            costs = new RouteField(grid, [nearest]);
            partial = true;
        }

        var added = new Field(new Target(goal, radius, (anchors ?? []).ToArray()), costs, candidateCount, partial);
        if (_fields.Count >= MaxFields) _fields.RemoveAt(0);
        _fields.Add(added);
        return added;
    }

    private const int MaxGoalCandidates = 64;

    private static List<PathCell> BuildGoalCandidates(
        RouteGrid grid,
        PathCell goal,
        int goalSearchRadius,
        IReadOnlyList<PathCell>? anchors)
    {
        goalSearchRadius = Math.Clamp(goalSearchRadius, 1, 128);
        var seen = new HashSet<int>();
        var candidates = new List<PathCell>();

        AddCandidatesAround(grid, goal, goalSearchRadius, seen, candidates);
        if (anchors is not null)
        {
            foreach (var anchor in anchors)
                AddCandidatesAround(grid, anchor, Math.Min(12, goalSearchRadius), seen, candidates);
        }

        candidates.Sort((a, b) =>
        {
            var da = DistanceSquared(a, goal);
            var db = DistanceSquared(b, goal);
            return da.CompareTo(db);
        });

        if (candidates.Count > MaxGoalCandidates)
            candidates.RemoveRange(MaxGoalCandidates, candidates.Count - MaxGoalCandidates);
        return candidates;
    }

    private static void AddCandidatesAround(
        RouteGrid grid,
        PathCell center,
        int radius,
        HashSet<int> seen,
        List<PathCell> candidates)
    {
        radius = Math.Clamp(radius, 1, 128);
        var r2 = radius * radius;
        for (var dy = -radius; dy <= radius; dy++)
        {
            for (var dx = -radius; dx <= radius; dx++)
            {
                if (dx * dx + dy * dy > r2) continue;
                var x = center.X + dx;
                var y = center.Y + dy;
                if ((uint)x >= (uint)grid.Width || (uint)y >= (uint)grid.Height) continue;
                if (grid.NodeAt(x, y) < 0) continue;
                var idx = y * grid.Width + x;
                if (!seen.Add(idx)) continue;
                candidates.Add(new PathCell(x, y));
            }
        }
    }

    private static PathCell? FindNearestWalkable(RouteGrid grid, PathCell center, int maxRadius)
    {
        if (grid.NodeAt(center.X, center.Y) >= 0) return center;
        for (var r = 1; r <= maxRadius; r++)
        {
            for (var dy = -r; dy <= r; dy++)
            {
                for (var dx = -r; dx <= r; dx++)
                {
                    if (Math.Abs(dx) != r && Math.Abs(dy) != r) continue;
                    var x = center.X + dx;
                    var y = center.Y + dy;
                    if ((uint)x >= (uint)grid.Width || (uint)y >= (uint)grid.Height) continue;
                    if (grid.NodeAt(x, y) >= 0) return new PathCell(x, y);
                }
            }
        }
        return null;
    }

    private static PathCell Clamp(PathCell c, int width, int height)
        => new(Math.Clamp(c.X, 0, Math.Max(0, width - 1)), Math.Clamp(c.Y, 0, Math.Max(0, height - 1)));

    private static int DistanceSquared(PathCell a, PathCell b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }
}
