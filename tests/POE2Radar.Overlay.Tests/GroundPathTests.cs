using System.Numerics;
using POE2Radar.Overlay.Navigation;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class GroundPathTests
{
    private const float Frame = 1f / 144f;

    private static GroundPath Walk(GroundPath path, Vector2 player, (int, int)[] route, (int, int) goal, float seconds)
    {
        for (var t = 0f; t < seconds; t += Frame) path.Update(player, route, goal, null, 0f, Frame);
        return path;
    }

    private static float DistanceTo(GroundPath path, Vector2 at)
        => Enumerable.Range(0, path.Count).Min(i => Vector2.Distance(path.Grid(i), at));

    [Fact]
    public void Walking_WithASlightlyDifferentRouteEveryFewSteps_LeavesTheLineWhereItIs()
    {
        var path = Walk(new GroundPath(), Vector2.Zero, [(60, 0), (120, 40)], (180, 40), 1f);
        var before = Enumerable.Range(0, path.Count).Select(path.Grid).ToArray();

        for (var step = 1; step < 300; step++)
        {
            var player = new Vector2(step * 0.15f, MathF.Sin(step * 0.1f));
            var wobble = step / 14 % 2 == 0 ? 3 : -3;
            path.Update(player, [(60, wobble), (120, 40 + wobble)], (180, 40), null, 0f, Frame);
        }

        Assert.Equal(1, path.Version);
        Assert.All(Enumerable.Range(0, path.Count), i => Assert.InRange(Vector2.Distance(before[i], path.Grid(i)), 0f, 0.01f));
    }

    [Fact]
    public void NewWay_SlidesInsteadOfJumping()
    {
        var path = Walk(new GroundPath(), Vector2.Zero, [(100, 0)], (150, 0), 1f);

        // Off the old line by more than it tolerates: a new one is needed.
        var player = new Vector2(20, 8);
        (int, int)[] route = [(100, 8)];
        path.Update(player, route, (150, 0), null, 0f, Frame);
        Assert.Equal(2, path.Version);
        Assert.InRange(MathF.Abs(path.Grid(20).Y), 0f, 1f);
        var biggest = 0f;
        for (var frame = 0; frame < 200; frame++)
        {
            var last = path.Grid(20);
            path.Update(player, route, (150, 0), null, 0f, Frame);
            biggest = Math.Max(biggest, Vector2.Distance(last, path.Grid(20)));
        }
        Assert.InRange(biggest, 0f, 0.4f);
        Assert.InRange(path.Grid(20).Y, 7.5f, 8.5f);
    }

    [Fact]
    public void ClearlyShorterWay_IsTaken()
    {
        var path = Walk(new GroundPath(), Vector2.Zero, [(0, 80), (100, 80)], (100, 0), 0.5f);

        Walk(path, Vector2.Zero, [(50, 0)], (100, 0), 1f);

        Assert.Equal(2, path.Version);
        Assert.InRange(path.ToGoal(0), 99f, 101f);
    }

    [Fact]
    public void Corners_AreRoundedButStayNearTheRoute()
    {
        var path = Walk(new GroundPath(), Vector2.Zero, [(60, 0)], (60, 60), 0.5f);

        for (var i = 1; i < path.Count - 1; i++)
        {
            var (a, b) = (path.Grid(i) - path.Grid(i - 1), path.Grid(i + 1) - path.Grid(i));
            Assert.InRange(MathF.Acos(Math.Clamp(Vector2.Dot(Vector2.Normalize(a), Vector2.Normalize(b)), -1f, 1f)), 0f, 0.4f);
        }
        Assert.InRange(DistanceTo(path, new Vector2(60, 0)), 0.1f, 3f);
    }

    [Fact]
    public void LongRoute_IsExtendedWhileWalkingWithoutMoving()
    {
        var path = Walk(new GroundPath(), Vector2.Zero, [(1000, 0)], (2000, 0), 0.5f);
        for (var x = 0f; x < 600; x += 0.5f)
        {
            path.Update(new Vector2(x, 0), [(1000, 0)], (2000, 0), null, 0f, Frame);
            Assert.True(path.Grid(path.Count - 1).X - x >= GroundPath.Reach - 5f);
            Assert.All(Enumerable.Range(0, path.Count), i => Assert.InRange(path.Grid(i).Y, -0.01f, 0.01f));
        }
        Assert.InRange(path.Version, 2, 5);
    }

    [Fact]
    public void Opacity_LeavesTheFeetFreeAndFadesFarAway()
    {
        var path = Walk(new GroundPath(), Vector2.Zero, [(500, 0)], (900, 0), 1f);

        Assert.Equal(0f, path.Opacity(1));
        Assert.True(path.Opacity(20) > 0.95f);
        Assert.True(path.Opacity(100) < path.Opacity(60));
        Walk(path, new Vector2(40, 0), [(500, 0)], (900, 0), 1f);
        Assert.Equal(0f, path.Opacity(20));
    }

    [Fact]
    public void NoRoute_DrawsNothingEvenWithAGoal()
    {
        var path = Walk(new GroundPath(), Vector2.Zero, [(50, 0)], (90, 0), 0.5f);
        path.Update(Vector2.Zero, [], (90, 0), null, 0f, Frame);
        Assert.Equal(0, path.Count);
    }

    [Fact]
    public void Titles_StayOnTheirSpotWhileWalkingAndWhenTheRouteChanges()
    {
        var path = Walk(new GroundPath(), Vector2.Zero, [(500, 0)], (900, 0), 1f);
        var spots = path.Titles(5f).Select(a => path.At(a).Grid).ToArray();
        Assert.Equal(28f, spots[0].X, 1);
        Assert.Equal(GroundPath.TitleEvery, spots[1].X - spots[0].X, 1);

        for (var x = 0f; x < 60; x += 0.2f) path.Update(new Vector2(x, 0), [(500, 0)], (900, 0), null, 0f, Frame);
        Walk(path, new Vector2(60, 0), [(500, 0)], (900, 0), 1f);
        Assert.Equal(spots[1].X, path.At(path.Titles(5f).First()).Grid.X, 1);

        // Six cells beside the line: a new route from there.
        Walk(path, new Vector2(60, 6), [(100, 6), (500, 0)], (900, 0), 1f);
        Assert.Equal(2, path.Version);
        Assert.InRange(path.At(path.Titles(5f).First()).Grid.X, spots[1].X - 2f, spots[1].X + 2f);
    }

    [Fact]
    public void Titles_DoNotReachIntoTheGoal()
    {
        var path = Walk(new GroundPath(), Vector2.Zero, [(20, 0)], (36, 0), 1f);
        Assert.Empty(path.Titles(5f));
    }
}
