using System.Numerics;
using POE2Radar.Overlay.Navigation;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class MapLanesTests
{
    private static SelectedPath Path(string id, (int x, int y) goal, params (int x, int y)[] points)
        => new(0, id, id, false, default, 0f, 0f, points, goal);

    /// <summary>The planner's route from here, a little different every time, like in the game.</summary>
    private static SelectedPath Planned(string id, int x, int wobble, int goalY)
        => Path(id, (300, goalY), (x, 0), (x + 20, wobble), (200, 0), (300, goalY));

    [Fact]
    public void Lines_StayTheSame_WhileThePlayerWalksAlongThem()
    {
        var lanes = new MapLanes();
        var (line, before) = (new List<Vector2>(), new List<Vector2>());
        for (var x = 0; x <= 150; x++)
        {
            var player = new Vector2(x, 0.4f);
            lanes.Update([Planned("a", x, x % 3 - 1, 0), Planned("b", x, x % 2, 60)], player, 3f);
            lanes.Line(0, player, line);
            Assert.Equal(player, line[0]);
            Assert.All(line.Skip(1), p => Assert.True(p.X > x, $"{p} is behind the player at {x}"));
            // Everything well ahead is where it was one step earlier.
            if (x > 0) Assert.Equal(before.Where(p => p.X > x + 15), line.Where(p => p.X > x + 15));
            (before, line) = (line, before);
        }
        Assert.Equal(1, lanes.Version);
    }

    [Fact]
    public void Line_IsReplaced_WhenThePlayerLeavesItOrTheGoalMoves()
    {
        var lanes = new MapLanes();
        lanes.Update([Planned("a", 0, 0, 0)], Vector2.Zero, 3f);
        lanes.Update([Planned("a", 10, 0, 0)], new Vector2(10, 3), 3f);
        Assert.Equal(1, lanes.Version);
        lanes.Update([Planned("a", 10, 0, 0)], new Vector2(10, 9), 3f);
        Assert.Equal(2, lanes.Version);
        lanes.Update([Planned("a", 10, 0, 40)], new Vector2(10, 9), 3f);
        Assert.Equal(3, lanes.Version);

        lanes.Update([], Vector2.Zero, 3f);
        lanes.Update([Path("none", default)], Vector2.Zero, 3f);
        var line = new List<Vector2>();
        lanes.Line(0, Vector2.Zero, line);
        Assert.Empty(line);
    }

    [Fact]
    public void Line_EndsAtTheGoal_WhenThePlayerIsNearlyThere()
    {
        var lanes = new MapLanes();
        var line = new List<Vector2>();
        lanes.Update([Path("a", (3, 0), (0, 0), (3, 0))], Vector2.Zero, 3f);
        lanes.Line(0, Vector2.Zero, line);
        Assert.Equal([Vector2.Zero, new Vector2(3, 0)], line);
    }
}
