using System.Text.Json;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Web;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class AtlasRouteCustomizationTests
{
    [Fact]
    public void Defaults_PreserveCurrentAtlasRouteAppearance()
    {
        var settings = new RadarSettings();

        Assert.Equal("#3BDBFF", settings.AtlasManualRouteColor);
        Assert.Equal("#FFFFFF", settings.AtlasSearchRouteColor);
        Assert.Equal(0.95f, settings.AtlasRouteOpacity);
    }

    [Fact]
    public void EveryContentGetsASwitch_AndTheUsersChoicesStay()
    {
        var settings = new RadarSettings();
        settings.Migrate();
        var group = Assert.Single(settings.AtlasRouteGroups, g => g.BuiltInKey == RadarSettings.AtlasContentGroupKey);
        Assert.Equal(POE2Radar.Core.Game.AtlasCatalog.Shared.MapContents.Count, group.Entries.Count);
        Assert.All(group.Entries, e => Assert.False(e.DrawPath));
        Assert.Contains(group.Entries, e => e.Match == "content:Corrupted Nexus");
        Assert.Contains(group.Entries, e => e.Match == "content:Grand Mirror");

        // An update that knows more content adds it without touching the rest.
        group.Entries.First(e => e.Name == "Grand Mirror").DrawPath = true;
        group.Entries.RemoveAll(e => e.Name == "Corrupted Nexus");
        Assert.True(settings.Migrate());
        Assert.True(group.Entries.First(e => e.Name == "Grand Mirror").DrawPath);
        Assert.Contains(group.Entries, e => e.Match == "content:Corrupted Nexus");
        Assert.False(settings.Migrate());
    }

    [Fact]
    public void ContentGetsItsOwnColor_ButAPickedOneStays()
    {
        var settings = new RadarSettings();
        settings.Migrate();
        var entries = settings.AtlasRouteGroups.Single(g => g.BuiltInKey == RadarSettings.AtlasContentGroupKey).Entries;
        string ColorOf(string name) => entries.Single(e => e.Name == name).Color;
        var main = new[] { "Powerful Map Boss", "Breach", "Ritual", "Delirium", "Abyss", "Expedition", "Vaal Beacons", "Corrupted Nexus", "Grand Mirror" };
        Assert.Equal(main.Length, main.Select(ColorOf).Distinct().Count());
        Assert.All(POE2Radar.Core.Game.AtlasCatalog.Shared.MapContents, c =>
        {
            Assert.Matches("^#[0-9A-F]{6}$", c.Color);
            Assert.NotEqual("Other", c.Section);
            Assert.NotEqual("#FFD933", c.Color);
        });

        Assert.All(POE2Radar.Core.Game.AtlasCatalog.Shared.MapContents.GroupBy(c => c.Section), g => Assert.Single(g, c => c.IsSectionMain));

        // A config from before the colors: all yellow, one picked by the user.
        foreach (var e in entries) e.Color = "#ffd933";
        entries.Single(e => e.Name == "Ritual").Color = "#123456";
        Assert.True(settings.Migrate());
        Assert.Equal("#123456", ColorOf("Ritual"));
        Assert.Equal(POE2Radar.Core.Game.AtlasCatalog.Shared.MapContents.Single(c => c.Name == "Breach").Color, ColorOf("Breach"));
        Assert.False(settings.Migrate());
    }

    [Fact]
    public void RouteGroupPatch_SanitizesColorsAndBounds()
    {
        using var document = JsonDocument.Parse(
            """
            [
              {
                "name": "  Boss targets  ",
                "builtInKey": "bosses",
                "color": "#12ab34",
                "lineThickness": 99,
                "maxHops": 900,
                "entries": [
                  {
                    "name": " Arbiter ",
                    "match": " name:Arbiter ",
                    "color": "invalid",
                    "maxHops": -20
                  }
                ]
              }
            ]
            """);

        var parsed = ApiServer.TryParseAtlasRouteGroups(document.RootElement, out var groups);

        Assert.True(parsed);
        var group = Assert.Single(groups);
        Assert.Equal("Boss targets", group.Name);
        Assert.Equal("#12AB34", group.Color);
        Assert.Equal(8f, group.LineThickness);
        Assert.Equal(500, group.MaxHops);
        var entry = Assert.Single(group.Entries);
        Assert.Equal("Arbiter", entry.Name);
        Assert.Equal("name:Arbiter", entry.Match);
        Assert.Equal("#12AB34", entry.Color);
        Assert.Equal(0, entry.MaxHops);
    }

    [Fact]
    public void Dashboard_ExposesAtlasRouteColorEditors()
    {
        var page = DashboardHtml.Page;

        Assert.Contains("data-set=\"atlasManualRouteColor\"", page);
        Assert.Contains("data-set=\"atlasSearchRouteColor\"", page);
        Assert.Contains("data-set=\"atlasRouteOpacity\"", page);
        Assert.Contains("id=\"atlasRouteColors\"", page);
        Assert.DoesNotContain("{{H.AtlasManualRouteColor}}", page);
        Assert.DoesNotContain("{{H.AtlasRouteGroupColor}}", page);
    }
}
