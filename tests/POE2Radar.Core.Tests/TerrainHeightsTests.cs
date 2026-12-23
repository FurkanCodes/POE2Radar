using POE2Radar.Core.Game;
using Xunit;
using Vector2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Tests;

public sealed class TerrainHeightsTests
{
    private const float Step = 7.8125f;

    [Fact]
    public void DecodePatch_ReadsEverySizeTheGameUses()
    {
        Assert.All(TerrainHeights.DecodePatch([0xFE])!, v => Assert.Equal(-2, v));

        var twoHeights = new byte[69];
        (twoHeights[0], twoHeights[1], twoHeights[2]) = (5, 9, 0b0000_0010);
        Assert.Equal(new sbyte[] { 5, 9, 5 }, TerrainHeights.DecodePatch(twoHeights)![..3]);

        var fourHeights = new byte[137];
        (fourHeights[2], fourHeights[3], fourHeights[4]) = (7, 8, 0b00_00_11_10);
        Assert.Equal(new sbyte[] { 7, 8, 0 }, TerrainHeights.DecodePatch(fourHeights)![..3]);

        var sixteenHeights = new byte[281];
        (sixteenHeights[1], sixteenHeights[15], sixteenHeights[16]) = (3, 0xFF, 0xF1);
        Assert.Equal(new sbyte[] { 3, -1, 0 }, TerrainHeights.DecodePatch(sixteenHeights)![..3]);

        var plain = new byte[529];
        plain[528] = 42;
        Assert.Equal(42, TerrainHeights.DecodePatch(plain)![528]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(530)]
    public void DecodePatch_RejectsUnknownSizes(int size) => Assert.Null(TerrainHeights.DecodePatch(new byte[size]));

    [Fact]
    public void At_AddsTheTileBaseAndTurnsThePatch()
    {
        var patch = new sbyte[529];
        patch[0] = 4; // the patch's own first corner
        var heights = new TerrainHeights(2, 1, [new(10, 0, patch), new(20, 2, patch)]);

        Assert.Equal(-14 * Step, heights.At(0, 0));
        Assert.Equal(-10 * Step, heights.At(1, 0));
        Assert.Equal(-24 * Step, heights.At(23 + 22, 22)); // rotation 2 is a half turn
        Assert.Equal(-20 * Step, heights.At(23, 0));
    }

    [Fact]
    public void At_BlendsBetweenCellsAndStaysInsideTheArea()
    {
        var heights = new TerrainHeights(2, 1, [new(0, 0, null), new(8, 0, null)]);

        Assert.Equal(-4 * Step, heights.At(new Vector2(22.5f, 3f)), 3);
        Assert.Equal(0f, heights.At(-50, -50));
        Assert.Equal(-8 * Step, heights.At(new Vector2(9999f, 9999f)), 3);
        Assert.Equal(0f, heights.At(new Vector2(float.NaN, 1f)));
    }
}
