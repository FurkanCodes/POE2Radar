using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay.Navigation;

/// <summary>
/// The routes for one of the maps, side by side where they share a way. The planner sends a slightly different route
/// every few steps, so like <see cref="GroundPath"/> each line stays as it is while the player walks along it, and only
/// a real change (off the line, new goal, clearly other length) replaces it.
/// </summary>
public sealed class MapLanes
{
    private const float Spacing = 2f;         // cells between two points
    private const float OffLine = 5f;         // cells beside the line before it is replaced
    private const float JoinAhead = 4f;       // cells; the line leads from the player to this far ahead

    private sealed class Route
    {
        public string Id = "";
        public (int x, int y) Goal;
        public NumVec2[] Way = [];     // as planned
        public NumVec2[] Lane = [];    // moved into its lane; same number of points
        public int[] Corners = [];     // the points of the lane that matter for drawing
        public float At;               // where the player is, counted in points
    }

    private List<Route> _routes = [];
    private float _gap;

    /// <summary>Goes up when a line was replaced.</summary>
    public int Version { get; private set; }

    /// <param name="gap">Cells between two lanes.</param>
    public void Update(ReadOnlySpan<SelectedPath> paths, NumVec2 player, float gap)
    {
        var changed = paths.Length != _routes.Count || MathF.Abs(gap - _gap) > _gap * 0.02f;
        var routes = new List<Route>(paths.Length);
        for (var n = 0; n < paths.Length; n++)
        {
            var path = paths[n];
            var old = n < _routes.Count && _routes[n].Id == path.TargetId ? _routes[n] : _routes.Find(r => r.Id == path.TargetId);
            if (old is null || n >= _routes.Count || !ReferenceEquals(old, _routes[n])) changed = true;
            if (old is not null && Keep(old, path, player)) { routes.Add(old); continue; }
            changed = true;
            routes.Add(new Route
            {
                Id = path.TargetId,
                Goal = Goal(path),
                Way = PathLanes.FromGoal(NavigationPathBuilder.BuildForwardPath(path.Points, path.LiveGoal), Spacing),
            });
        }
        _routes = routes;
        if (!changed) return;

        _gap = gap;
        Version++;
        var lanes = PathLanes.Separate(routes.ConvertAll(r => r.Way), Spacing, gap, 5);
        for (var n = 0; n < routes.Count; n++)
            (routes[n].Lane, routes[n].Corners) = (lanes[n].Points, PathLanes.Corners(lanes[n].Points, 0.4f));
    }

    /// <summary>Points to draw for route <paramref name="n"/>, from the player to the goal.</summary>
    public void Line(int n, NumVec2 player, List<NumVec2> points)
    {
        points.Clear();
        var (lane, corners) = (_routes[n].Lane, _routes[n].Corners);
        if (lane.Length == 0) return;
        points.Add(player);
        var join = _routes[n].At + Math.Max(JoinAhead, _routes.Count > 1 ? _gap * 2f : 0f) / Spacing;
        if (join < lane.Length - 1)
            points.Add(NumVec2.Lerp(lane[(int)join], lane[(int)join + 1], join - (int)join));
        foreach (var corner in corners)
            if (corner > join) points.Add(lane[corner]);
        if (points.Count == 1) points.Add(lane[^1]);
    }

    private static (int x, int y) Goal(in SelectedPath path)
        => path.LiveGoal ?? (path.Points.Length > 0 ? path.Points[^1] : default);

    private static bool Keep(Route route, in SelectedPath path, NumVec2 player)
    {
        if (route.Way.Length < 2 || path.Points.Length == 0 || Goal(path) != route.Goal) return false;

        // Only around where the player was: routes can pass one spot twice.
        var first = Math.Max(0, (int)(route.At - 15f / Spacing));
        var last = Math.Min(route.Way.Length - 2, (int)(route.At + 45f / Spacing));
        var (at, best) = (route.At, float.MaxValue);
        for (var i = first; i <= last; i++)
        {
            var step = route.Way[i + 1] - route.Way[i];
            var squared = step.LengthSquared();
            var t = squared < 1e-6f ? 0f : Math.Clamp(NumVec2.Dot(player - route.Way[i], step) / squared, 0f, 1f);
            var distance = NumVec2.DistanceSquared(player, route.Way[i] + step * t);
            if (distance < best) (best, at) = (distance, i + t);
        }
        if (best > OffLine * OffLine) return false;

        var (length, from) = (0f, player);
        foreach (var (x, y) in path.Points)
        {
            var to = new NumVec2(x, y);
            length += NumVec2.Distance(from, to);
            from = to;
        }
        length += NumVec2.Distance(from, new NumVec2(route.Goal.x, route.Goal.y));
        var left = (route.Way.Length - 1 - at) * Spacing;
        if (MathF.Abs(length - left) > 12f + left * 0.05f) return false;
        route.At = at;
        return true;
    }
}
