using POE2Radar.Overlay.Pickup;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class LootLabelTextTests
{
    [Theory]
    [InlineData("Exalted Orb", "Exalted Orb")]
    [InlineData("5x Exalted Orb", "Exalted Orb")]
    [InlineData("12 x Exalted Orb", "Exalted Orb")]
    [InlineData("754 Gold", "Gold")]
    [InlineData("Midnight Dirk (Tier 3)", "Midnight Dirk")]
    [InlineData("Headhunter\nHeavy Belt", "Headhunter")]
    [InlineData("Headhunter\nHeavy Belt", "Heavy Belt")]
    [InlineData("Uncut Skill Gem (Level 19)", "Uncut Skill Gem (Level 19)")]
    public void LabelStandsForTheItem(string text, string name) => Assert.Contains(name, LootLabelText.Names(text));

    [Theory]
    [InlineData(0.0, "ex", "<0.1 ex")]
    [InlineData(0.9, "ex", "0.9 ex")]
    [InlineData(0.003, "divine", "<0.01 div")]
    public void SmallPricesStayReadable(double value, string currency, string text)
    {
        Assert.Equal(text, RadarApp.LootPriceText(value, currency));
        Assert.True(POE2Radar.Overlay.Pricing.PriceText.TrySplit(text, out _, out _));
    }

    [Fact]
    public void GroundListIsWhereMostItemNamesAre()
    {
        Assert.Equal(1, LootLabelText.GroundList([(1, true), (1, false), (1, true), (2, true), (3, false)]));
        // One item only: a tooltip has more lines around the name than the list on the ground.
        Assert.Equal(1, LootLabelText.GroundList([(2, true), (2, false), (2, false), (1, true)]));
        Assert.Equal(0, LootLabelText.GroundList([(2, false), (0, true)]));
    }
}
