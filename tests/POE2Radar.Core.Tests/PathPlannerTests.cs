using POE2Radar.Core.Game;
using POE2Radar.Core.Pathfinding;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class PathPlannerTests
{
    [Fact]
    public void AStar_DoesNotCrossBlockedDiagonalCorner()
    {
        var terrain = Terrain(3, 3, blocked: [(1, 0), (0, 1)]);
        var reader = new TerrainCellReader(terrain);
        var astar = new AStar(3, 3);

        var path = astar.FindPath(reader, new PathCell(0, 0), new PathCell(2, 2), flatCost: true);

        Assert.False(path.Found);
    }

    [Fact]
    public void PathSmoother_LineOfSightDoesNotRecreateBlockedCornerShortcut()
    {
        var terrain = Terrain(3, 3, blocked: [(1, 0), (0, 1)]);
        var reader = new TerrainCellReader(terrain);

        Assert.False(PathSmoother.HasLineOfSight(reader, 0, 0, 2, 2));
    }

    [Fact]
    public void PlanToReachableTarget_BlockedCentroidRoutesToNearbyWalkableCell()
    {
        var terrain = Terrain(12, 7, blocked: [(8, 3)]);
        var planner = new PathPlanner();

        var plan = planner.PlanToReachableTarget(terrain, (1, 3), (8, 3), goalSearchRadius: 2);

        Assert.Equal(RoutePlanStatus.Planned, plan.Status);
        Assert.NotEmpty(plan.Waypoints);
        Assert.NotEqual((8, 3), plan.ResolvedGoal);
        Assert.NotNull(plan.ResolvedGoal);
        Assert.InRange(plan.ResolvedGoal!.Value.x, 6, 10);
    }

    [Fact]
    public void PlanToReachableTarget_UnreachableTargetReturnsNoPath()
    {
        var blocked = Enumerable.Range(0, 7).Select(y => (5, y)).ToArray();
        var terrain = Terrain(12, 7, blocked);
        var planner = new PathPlanner();

        var plan = planner.PlanToReachableTarget(terrain, (1, 3), (8, 3), goalSearchRadius: 2);

        Assert.Equal(RoutePlanStatus.NoPath, plan.Status);
        Assert.Empty(plan.Waypoints);
    }

    [Fact]
    public void PlanToReachableTarget_DoorOverrideCanOpenKnownDoorCell()
    {
        var blocked = Enumerable.Range(0, 7).Select(y => (5, y)).ToArray();
        var terrain = Terrain(12, 7, blocked);
        var planner = new PathPlanner();

        var plan = planner.PlanToReachableTarget(
            terrain,
            (1, 3),
            (8, 3),
            goalSearchRadius: 2,
            forcedWalkable: [new PathCell(5, 3)]);

        Assert.Equal(RoutePlanStatus.Planned, plan.Status);
        Assert.NotEmpty(plan.Waypoints);
        Assert.Contains(plan.Waypoints, p => p.x > 5);
    }

    [Fact]
    public void Routes_AreValidAndReachEverythingAStarReaches()
    {
        var random = new Random(7);
        for (var map = 0; map < 40; map++)
        {
            const int size = 40;
            var blocked = Enumerable.Range(0, size * size).Where(_ => random.NextDouble() < 0.3)
                .Select(i => (i % size, i / size)).ToArray();
            var terrain = Terrain(size, size, blocked);
            var reader = new TerrainCellReader(terrain);
            var open = Enumerable.Range(0, size * size).Where(i => terrain.Walkable[i] != 0)
                .Select(i => (x: i % size, y: i / size)).ToArray();
            var planner = new PathPlanner();
            var goal = open[random.Next(open.Length)];
            for (var n = 0; n < 10; n++)
            {
                var start = open[random.Next(open.Length)];
                var plan = planner.PlanToReachableTarget(terrain, start, goal, goalSearchRadius: 1);
                var goals = open.Where(c => Math.Pow(c.x - goal.x, 2) + Math.Pow(c.y - goal.y, 2) <= 1);
                var reachable = goals.Any(g => new AStar(size, size)
                    .FindPath(reader, new PathCell(start.x, start.y), new PathCell(g.x, g.y), flatCost: true).Found);
                Assert.Equal(reachable, plan.Status == RoutePlanStatus.Planned);
                if (!reachable) continue;
                Assert.Equal(start, plan.Waypoints[0]);
                for (var i = 1; i < plan.Waypoints.Count; i++)
                {
                    var (a, b) = (plan.Waypoints[i - 1], plan.Waypoints[i]);
                    Assert.True(PathSmoother.HasLineOfSight(reader, b.x, b.y, a.x, a.y)
                                || PathSmoother.HasLineOfSight(reader, a.x, a.y, b.x, b.y));
                }
            }
        }
    }

    [Fact]
    public void Route_KeepsAwayFromWallCorners()
    {
        // A wall with an opening around its lower end; the shortest way touches the corner at (30, 30).
        var terrain = Terrain(60, 60, Enumerable.Range(0, 31).Select(y => (30, y)).ToArray());

        var plan = new PathPlanner().PlanToReachableTarget(terrain, (10, 10), (50, 10), goalSearchRadius: 1);

        var nearest = plan.Waypoints.Min(p => Math.Max(Math.Abs(p.x - 30), Math.Max(0, p.y - 30)));
        Assert.True(nearest >= 2, $"passes {nearest} cells from the corner");
    }

    [Fact]
    public void Route_StaysStillAheadWhileThePlayerWalks()
    {
        var walls = Enumerable.Range(0, 50).Select(y => (30, y))
            .Concat(Enumerable.Range(10, 50).Select(y => (60, y))).ToArray();
        var terrain = Terrain(100, 60, walls);
        var planner = new PathPlanner();
        var before = planner.PlanToReachableTarget(terrain, (5, 5), (95, 30), goalSearchRadius: 1).Waypoints;
        var step = (before[0].x + Math.Sign(before[1].x - before[0].x), before[0].y + Math.Sign(before[1].y - before[0].y));

        var after = planner.PlanToReachableTarget(terrain, step, (95, 30), goalSearchRadius: 1).Waypoints;

        Assert.Equal(before.TakeLast(3), after.TakeLast(3));
    }

    [Fact]
    public void Door_StaysOpenAfterItLeavesTheEntityList()
    {
        var terrain = Terrain(12, 7, Enumerable.Range(0, 7).Select(y => (5, y)).ToArray());
        var planner = new PathPlanner();
        Assert.Equal(RoutePlanStatus.NoPath, planner.PlanToReachableTarget(terrain, (1, 3), (8, 3), 2).Status);
        planner.PlanToReachableTarget(terrain, (1, 3), (8, 3), 2, forcedWalkable: [new PathCell(5, 3)]);

        Assert.Equal(RoutePlanStatus.Planned, planner.PlanToReachableTarget(terrain, (1, 3), (8, 3), 2).Status);
    }

    [Fact]
    public void PartialRoute_EndsNearestToTheTarget_AndIsReplacedOnceTheWayOpens()
    {
        var terrain = Terrain(12, 7, Enumerable.Range(0, 7).Select(y => (5, y)).ToArray());
        var planner = new PathPlanner();

        var partial = planner.PlanToReachableTarget(terrain, (1, 1), (8, 3), 1, allowPartialPath: true);
        Assert.True(partial.IsPartial);
        Assert.Equal((4, 3), partial.ResolvedGoal);
        Assert.Equal(RoutePlanStatus.NoPath, planner.PlanToReachableTarget(terrain, (1, 1), (8, 3), 1).Status);
        // Beyond the wall the target can be reached, so the partial route must not be reused.
        Assert.False(planner.PlanToReachableTarget(terrain, (11, 1), (8, 3), 1, allowPartialPath: true).IsPartial);
    }

    [Fact]
    public void NewArea_DoesNotUseTheOldMap()
    {
        var planner = new PathPlanner();
        planner.PlanToReachableTarget(Terrain(12, 7, []), (1, 3), (8, 3), 1);

        var walled = Terrain(12, 7, Enumerable.Range(0, 7).Select(y => (5, y)).ToArray());
        Assert.Equal(RoutePlanStatus.NoPath, planner.PlanToReachableTarget(walled, (1, 3), (8, 3), 1).Status);
    }

    private static Poe2Live.TerrainData Terrain(int width, int height, IReadOnlyList<(int x, int y)> blocked)
    {
        var data = Enumerable.Repeat((byte)1, width * height).ToArray();
        foreach (var (x, y) in blocked)
            data[y * width + x] = 0;
        return new Poe2Live.TerrainData(data, width, height);
    }
}
