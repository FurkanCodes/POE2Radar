using System.Numerics;
using POE2Radar.Overlay.Navigation;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class PathLanesTests
{
    private const float Spacing = 1.5f, Gap = 3.2f;

    private static Vector2[] Line(params (int, int)[] corners) => PathLanes.FromGoal(corners, Spacing);

    private static float Between(Vector2[] line, Vector2 at)
        => PathLanes.Nearest(line, at, Spacing, float.MaxValue).Distance;

    [Fact]
    public void RoutesOnTheSameWay_LieSideBySideAndPartWithoutCrossing()
    {
        // Up is the left side when walking to the right.
        var placed = PathLanes.Separate([Line((0, 0), (100, 0), (150, -50)), Line((0, 1), (100, 1), (200, 1)), Line((0, 0), (100, 0), (150, 50))],
            Spacing, Gap, 3).Select(l => l.Points).ToArray();

        float YAt50(int i) => placed[i].MinBy(p => MathF.Abs(p.X - 50f)).Y;
        Assert.InRange(YAt50(1) - YAt50(0), Gap * 0.9f, Gap * 1.1f);
        Assert.InRange(YAt50(2) - YAt50(1), Gap * 0.9f, Gap * 1.1f);
        // They squeeze a little at a sharp corner, but never touch.
        foreach (var point in placed[0].Where(p => p.X > 20f)) Assert.True(Between(placed[1], point) > Gap * 0.5f);
        foreach (var point in placed[2].Where(p => p.X > 20f)) Assert.True(Between(placed[1], point) > Gap * 0.5f);
    }

    [Fact]
    public void GoalOnTheWay_StillGetsItsOwnLane()
    {
        var placed = PathLanes.Separate([Line((0, 0), (80, 0)), Line((0, 0), (200, 0))], Spacing, Gap, 3).Select(l => l.Points).ToArray();

        Assert.InRange(Between(placed[1], placed[0].MinBy(p => MathF.Abs(p.X - 40f))), Gap * 0.9f, Gap * 1.1f);
        Assert.InRange(placed[1].MinBy(p => MathF.Abs(p.X - 150f)).Y, -0.1f, 0.1f);
    }

    [Fact]
    public void RoutesApart_AreNotMoved()
    {
        Vector2[][] lines = [Line((0, 0), (0, 100)), Line((60, 0), (60, 100))];
        Assert.Equal(lines, PathLanes.Separate(lines, Spacing, Gap, 3).Select(l => l.Points));
    }

    [Fact]
    public void LanesStartAtThePlayer()
    {
        var placed = PathLanes.Separate([Line((0, 0), (80, 0)), Line((0, 0), (200, 0))], Spacing, Gap, 3).Select(l => l.Points).ToArray();
        Assert.All(placed, line => Assert.InRange(line[0].Length(), 0f, 0.01f));
    }

    [Fact]
    public void Corners_KeepTheShape()
    {
        var line = Line((0, 0), (100, 0), (100, 80));
        var simple = PathLanes.Corners(line, 0.4f).Select(i => line[i]).ToArray();
        Assert.InRange(simple.Length, 3, 8);
        Assert.All(line, p => Assert.InRange(PathLanes.Nearest(simple, p, 1000f, float.MaxValue).Distance, 0f, 0.41f));
    }

    [Fact]
    public void ManyRoutes_ShareTheRoomOfThree()
    {
        var lines = Enumerable.Range(0, 7).Select(i => Line((0, 0), (200, 0), (300, (i - 3) * 40))).ToArray();
        var lanes = PathLanes.Separate(lines, Spacing, Gap, 3);
        var y = lanes.Select(l => l.Points.MinBy(p => MathF.Abs(p.X - 100f)).Y).Order().ToArray();

        Assert.InRange(y[^1] - y[0], Gap * 1.8f, Gap * 2.2f);
        Assert.All(y.Zip(y.Skip(1), (a, b) => b - a), gap => Assert.InRange(gap, Gap / 3f * 0.8f, Gap / 3f * 1.2f));
        Assert.All(lanes, l => Assert.InRange(l.Width[60], 0.3f, 0.37f));
        Assert.All(lanes, l => Assert.InRange(l.Width[^1], 0.9f, 1f));
    }
}
