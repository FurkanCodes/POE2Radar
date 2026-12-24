using POE2Radar.Overlay;
using POE2Radar.Overlay.Config;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class HpBarLookTests
{
    [Fact]
    public void NewDefaults_ReplaceOldOnes_ButKeepWhatWasSetByHand()
    {
        var bars = new HpBarSettings { Height = 5f, OffsetY = -30f, WidthNormal = 30f, WidthMagic = 38f, WidthRare = 90f, WidthUnique = 64f, BorderRare = 2f };

        bars.UseNewDefaults();

        Assert.Equal((8f, 0f, 128f, 128f, 90f, 128f, 0f),
            (bars.Height, bars.OffsetY, bars.WidthNormal, bars.WidthMagic, bars.WidthRare, bars.WidthUnique, bars.BorderRare));
    }

    [Theory]
    [InlineData(950, "950")]
    [InlineData(12345, "12.3K")]
    [InlineData(4560000, "4.56M")]
    public void ShortNumber_IsShort(int value, string expected) => Assert.Equal(expected, HpBarSettings.ShortNumber(value));
}
