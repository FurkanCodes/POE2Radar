using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Web;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class MapContentTests
{
    [Fact]
    public void Bar_ShowsOnlyWhatTheMapHolds()
    {
        Assert.Empty(ImGuiRadarOverlay.MapContentIcons(default));
        var icons = ImGuiRadarOverlay.MapContentIcons(new(3, 1, false, true, false, false, false, 2));
        Assert.Equal([("Breach Stronghold", 3), ("Ritual", 1), ("Supplies", 2)], icons.Select(i => (i.Name, i.Count)));
    }

    [Theory]
    [InlineData(100, 900, 100, 900)]
    [InlineData(-50, 5000, 0, 1380)]   // stays on the screen
    public void Bar_StaysWhereItIsDropped(float x, float y, float atX, float atY)
    {
        var style = new MapContentSettings();
        System.Numerics.Vector2 bar = new(300, 60), screen = new(3440, 1440);
        ImGuiRadarOverlay.PlaceContentBar(style, new(x, y), bar, screen);
        var at = ImGuiRadarOverlay.ContentBarCorner(style, bar, screen);
        Assert.Equal(atX, at.X, 0.01f);
        Assert.Equal(atY, at.Y, 0.01f);
    }

    [Theory]
    [InlineData(Poe2Live.Rarity.Normal, 30, true)]
    [InlineData(Poe2Live.Rarity.Normal, 31, false)]
    [InlineData(Poe2Live.Rarity.Rare, 10, true)]
    [InlineData(Poe2Live.Rarity.Unique, 6, false)]
    [InlineData(Poe2Live.Rarity.NonMonster, 1, false)]
    public void Cull_DependsOnRarity(Poe2Live.Rarity rarity, int left, bool expected)
    {
        Assert.Equal(expected, new HpBarSettings().CanCull(rarity, left, 100));
        Assert.False(new HpBarSettings { ShowCull = false }.CanCull(rarity, left, 100));
    }

    [Fact]
    public void OldBreachRule_AlsoFindsWhereItStarts()
    {
        var rule = new DisplayRule { Name = "Breach", Match = ["/Breach/"] };
        Assert.True(EndgameMechanicCatalog.AddBreachObjects([rule]));
        Assert.Equal(["/Breach/", "BrequelInitiator", "BrequelStabiliser"], rule.Match);
        Assert.False(EndgameMechanicCatalog.AddBreachObjects([rule]));
    }

    [Fact]
    public void OwnBreachRule_StaysInCharge_WhenTheUserHidTheDefaultOne()
    {
        var own = new DisplayRule { Name = "BrequelInitiator", Match = ["BrequelInitiator"] };
        var hidden = new DisplayRule { Name = "Breach", Match = ["/Breach/"], Hide = true };
        Assert.True(EndgameMechanicCatalog.AddBreachObjects([own, hidden]));
        Assert.Equal(["BrequelInitiator", "BrequelStabiliser"], own.Match);
        Assert.Equal(["/Breach/"], hidden.Match);
        Assert.Equal("Breach", PathContent.Of(own));
    }
}
