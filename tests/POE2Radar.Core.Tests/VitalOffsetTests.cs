using POE2Radar.Core.Game;
using Xunit;

namespace POE2Radar.Core.Tests;

public class VitalOffsetTests
{
    [Theory]
    [InlineData(0x1B0, 0x1B0, 0x208, 0x248)] // in place, whatever the numbers in it are
    [InlineData(0x1B8, 0x1B8, 0x210, 0x250)] // moved up by a patch
    [InlineData(0x1A8, 0x1A8, 0x1F8, 0x230)] // moved down
    [InlineData(-1, 0x100, 0x400)]           // nothing near: do not guess
    public void NearestVital_FindsTheBlockThatPointsBack(int expected, params int[] blocks)
        => Assert.Equal(expected, Poe2Live.NearestVital(blocks.Contains, 0x1B0));
}
