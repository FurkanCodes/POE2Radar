using POE2Radar.Overlay.Pricing;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class PriceTextTests
{
    [Theory]
    [InlineData("1.25 div", "1.25", "divine.png")]
    [InlineData("+300 ex", "+300", "exalted.png")]
    [InlineData("12.5 c", "12.5", "chaos.png")]
    [InlineData("3 chaos", "3", "chaos.png")]
    public void Price_BecomesNumberAndIcon(string text, string amount, string icon)
    {
        Assert.True(PriceText.TrySplit(text, out var foundAmount, out var foundIcon));
        Assert.Equal((amount, icon), (foundAmount, foundIcon));
    }

    [Theory]
    [InlineData("Unpriced")]
    [InlineData("—")]
    [InlineData("— ex")]
    [InlineData("")]
    [InlineData(null)]
    public void OtherText_StaysText(string? text)
        => Assert.False(PriceText.TrySplit(text, out _, out _));
}
