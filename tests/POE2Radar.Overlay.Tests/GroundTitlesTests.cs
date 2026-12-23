using System.Numerics;
using POE2Radar.Overlay.Navigation;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class GroundTitlesTests
{
    private const float Frame = 1f / 144f;

    /// <summary>The same steps as the overlay: lines, lanes, names.</summary>
    private sealed class World(params (string Name, (int, int)[] Route)[] routes)
    {
        public readonly GroundTitles Titles = new();
        private readonly GroundPath[] _paths = routes.Select(_ => new GroundPath()).ToArray();
        private int[] _versions = [];

        public void Step(Vector2 player, float seconds = Frame, int count = int.MaxValue, int wobble = 0)
        {
            var paths = _paths.Take(count).ToArray();
            for (var i = 0; i < paths.Length; i++)
            {
                var ahead = routes[i].Route.Where(p => p.Item1 > player.X + 5).Select(p => (p.Item1, p.Item2 + wobble)).ToArray();
                paths[i].Update(player, ahead, routes[i].Route[^1], null, 0f, seconds);
            }
            var versions = paths.Select(p => p.Version).ToArray();
            if (!versions.SequenceEqual(_versions))
            {
                var lanes = PathLanes.Separate(paths.Select(p => p.Line).ToArray(), GroundPath.Spacing, 3.2f, 3);
                for (var i = 0; i < paths.Length; i++) paths[i].Place(lanes[i].Points, lanes[i].Width);
                _versions = versions;
            }
            Titles.Update(paths.Select((p, i) => new GroundTitles.Route($"{i}", p, routes[i].Name, 6f)).ToArray(), seconds);
        }
    }

    [Fact]
    public void Name_StaysExactlyWhereItIs_WhileTheLineIsReplacedAgainAndAgain()
    {
        var world = new World(("Ritual", [(100, 0), (300, 0), (600, 0)]));
        for (var i = 0; i < 100; i++) world.Step(Vector2.Zero);
        var name = world.Titles.All[1];
        var (spot, way) = (name.Spot, name.Way);

        // Fighting: back and forth beside the line, so that it gets replaced.
        for (var i = 0; i < 600; i++) world.Step(new Vector2(20f + i * 0.05f, 9f * MathF.Sin(i * 0.03f)));

        Assert.Contains(name, world.Titles.All);
        Assert.Equal((spot, way, 1f), (name.Spot, name.Way, name.Opacity > 0.5f ? 1f : 0f));
    }

    [Fact]
    public void ManyRoutesOnOneWay_EachGetANameAndNoneOverlap()
    {
        var world = new World(Enumerable.Range(0, 7)
            .Select(i => ($"Name {i}", new[] { (100, 0), (200, 0), (300, 0), (400, (i - 3) * 60) })).ToArray());
        for (var i = 0; i < 200; i++) world.Step(Vector2.Zero);

        var names = world.Titles.All;
        Assert.Equal(7, names.Select(t => t.Text).Distinct().Count());
        for (var i = 0; i < names.Count; i++)
            for (var j = 0; j < i; j++)
            {
                // The way runs along X here: free space before and after, or beside each other.
                var away = Vector2.Abs(names[i].Spot - names[j].Spot);
                Assert.True(away.X > 12f || away.Y > GroundTitles.Height, $"{names[i].Text} on {names[j].Text}");
            }
    }

    [Fact]
    public void RouteThatGoesElsewhere_FadesItsNameOutInPlace()
    {
        var world = new World(("Ritual", [(100, 0), (300, 0)]), ("Breach", [(100, 0), (300, 0)]));
        for (var i = 0; i < 100; i++) world.Step(Vector2.Zero);
        var name = world.Titles.All.First(t => t.Text == "Breach");
        var spot = name.Spot;

        world.Step(Vector2.Zero, count: 1);
        Assert.Contains(name, world.Titles.All);
        Assert.InRange(name.Opacity, 0.5f, 0.99f);
        for (var i = 0; i < 60; i++) world.Step(Vector2.Zero, count: 1);
        Assert.DoesNotContain(name, world.Titles.All);
        Assert.Equal(spot, name.Spot);
    }

    [Fact]
    public void Line_LeavesRoomBeneathANameOnly()
    {
        var world = new World(("Ritual", [(100, 0), (300, 0)]));
        for (var i = 0; i < 100; i++) world.Step(Vector2.Zero);
        var name = world.Titles.All[0];

        Assert.Equal(0f, name.LineLeft(name.Spot), 2);
        Assert.Equal(1f, name.LineLeft(name.Spot + new Vector2(0, 3.2f)));
        Assert.Equal(1f, name.LineLeft(name.Spot + new Vector2(12, 0)));
    }
}
