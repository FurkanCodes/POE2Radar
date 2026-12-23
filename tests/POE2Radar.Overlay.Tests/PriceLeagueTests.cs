using System.Text.Json;
using Newtonsoft.Json.Linq;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Pricing;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class PriceLeagueTests
{
    [Theory]
    [InlineData("Auto", "Conquerors of Wraeclast", "", "Conquerors of Wraeclast")]
    [InlineData("Auto", "HC SSF Conquerors of Wraeclast", "", "HC Conquerors of Wraeclast")]
    [InlineData("", " Standard ", "", "Standard")]
    [InlineData("Auto", "", "Standard", "Standard")]   // loading screen: keep the last one
    [InlineData("Auto", "", "", "")]                   // not known yet: no guess
    [InlineData("Hardcore", "Standard", "", "Hardcore")]
    public void Resolve_FollowsTheGameUnlessPicked(string setting, string game, string last, string expected)
        => Assert.Equal(expected, PriceLeague.Resolve(setting, game, last));

    [Fact]
    public void OldPerFeatureLeagues_AreIgnored()
    {
        const string old = """{ "lootTracker": { "league": "Forgotten Rites", "priceSource": 1 }, "ritual": { "league": "Runes of Aldur" } }""";
        var s = JsonSerializer.Deserialize<RadarSettings>(old, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Assert.True(PriceLeague.IsAuto(s.Pricing.League));
    }

    [Theory]
    [InlineData("""{"core":{"primary":"divine","rates":{"exalted":300,"chaos":24}}}""")]
    [InlineData("""{"core":{"primary":"exalted","rates":{"divine":0.0033333333333,"chaos":0.08}}}""")]
    [InlineData("""{"core":{"primary":"chaos","rates":{"divine":0.0416666666667,"exalted":12.5}}}""")]
    public void Rates_AreTheSameWhateverThePrimaryCurrency(string json)
    {
        var (_, divine, exalted) = PoeNinjaPriceFetcher.ReadRates(JObject.Parse(json), 0, 0);
        Assert.Equal(24, divine, 3);
        Assert.Equal(0.08, exalted, 5);
    }
}
