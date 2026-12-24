using System.Numerics;
using POE2Radar.Overlay.Navigation;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class AtlasPanTests
{
    private static readonly Vector2 Screen = new(3440, 1440);

    [Theory]
    [InlineData(300, -100)]
    [InlineData(-9000, 4000)]
    [InlineData(0, 700)]
    [InlineData(12000, 0)]
    public void DragStaysInsideTheAreaAndGoesTheRightWay(float x, float y)
    {
        var move = new Vector2(x, y);
        var way = AtlasPan.Next(Screen, move, [], _ => true);
        Assert.NotNull(way);
        var (min, max) = AtlasPan.Area(Screen);
        foreach (var p in new[] { way.Value.From, way.Value.To })
        {
            Assert.InRange(p.X, min.X - 1, max.X + 1);
            Assert.InRange(p.Y, min.Y - 1, max.Y + 1);
        }
        var step = way.Value.To - way.Value.From;
        Assert.True(step.Length() <= move.Length() + 1);
        Assert.True(Vector2.Dot(Vector2.Normalize(step), Vector2.Normalize(move)) > 0.999f);
    }

    [Fact]
    public void DragNeverStartsOnAMapOrOnAnOverlayWindow()
    {
        var maps = Enumerable.Range(0, 200).Select(i => new Vector4(i % 20 * 170, i / 20 * 140, 80, 80)).ToList();
        var way = AtlasPan.Next(Screen, new(5000, 300), maps, p => p.Y > 700);
        Assert.NotNull(way);
        var from = way.Value.From;
        Assert.True(from.Y > 700);
        Assert.DoesNotContain(maps, m => from.X > m.X && from.X < m.X + m.Z && from.Y > m.Y && from.Y < m.Y + m.W);
        Assert.Null(AtlasPan.Next(Screen, new(100, 0), [new(0, 0, 3440, 1440)], _ => true));
    }
}
