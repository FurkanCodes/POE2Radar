using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Web;
using SixLabors.ImageSharp;
using Xunit;
using GameVector3 = POE2Radar.Core.Game.Vector3;

namespace POE2Radar.Overlay.Tests;

public sealed class GameIconsTests
{
    private static readonly string Sheet = Path.Combine(AppContext.BaseDirectory, "Overlay", "icons.png");

    [Fact]
    public void EveryNamedIcon_IsOnTheSheet()
    {
        var info = Image.Identify(Sheet);
        Assert.Equal(1244, GameIcons.Count);
        Assert.True(info.Width / 64 * (info.Height / 64) >= GameIcons.Count);
        var icon = GameIcons.Get("ConquerorsEncounter");
        Assert.Equal((5, 85), (icon.Col, icon.Row));
        Assert.Null(GameIcons.Find("NoSuchIcon"));
        Assert.Null(GameIcons.Find(null));
    }

    [Fact]
    public void ExactGameIcon_ReplacesTheDefault_ButNotTheUsersChoice()
    {
        var byDefault = new DisplayRule { Name = "Map marker", Color = "#8CBFFF", Sprite = SpriteCatalog.MapMarker() };
        var ownIcon = new DisplayRule { Name = "Map marker", Color = "#8CBFFF", Sprite = SpriteIconRef.Cell(9, 9) };
        var ownColor = new DisplayRule { Name = "Map marker", Color = "#12AB34", Sprite = SpriteCatalog.MapMarker() };
        var ownRule = new DisplayRule { Name = "My rule", Color = "#FFFFFF", Sprite = SpriteCatalog.MapMarker() };

        var beacon = GameIcons.Get("PrecursorBeaconAcive");
        var drawn = RadarLook.GameIconFor("PrecursorBeaconAcive", byDefault);
        Assert.Equal((beacon.Col, beacon.Row, "#FFFFFF"), (drawn!.Value.Icon.Col, drawn.Value.Icon.Row, drawn.Value.Color));
        Assert.Null(RadarLook.GameIconFor("PrecursorBeaconAcive", ownIcon));
        Assert.Equal("#12AB34", RadarLook.GameIconFor("PrecursorBeaconAcive", ownColor)!.Value.Color);
        Assert.Null(RadarLook.GameIconFor("PrecursorBeaconAcive", ownRule));
        Assert.Null(RadarLook.GameIconFor(null, byDefault));
    }

    [Fact]
    public void Supplies_AreShownUntilOpened_WithAnExistingConfig()
    {
        var folder = Directory.CreateTempSubdirectory("supplies-rule").FullName;
        try
        {
            var defaults = File.ReadAllText(Path.Combine(RepoRoot(), "src", "POE2Radar.Overlay", "Config", "Defaults", "display_rules.json"));
            var file = Path.Combine(folder, "display_rules.json");
            File.WriteAllText(file, defaults);
            var store = new DisplayRules(file);
            var rules = store.All.Where(r => r.Name != "Supplies").ToList();
            Assert.True(EndgameMechanicCatalog.AddSuppliesRule(rules));
            Assert.False(EndgameMechanicCatalog.AddSuppliesRule(rules));
            store.Replace(rules);
            var engine = new DisplayRuleEngine(store, new ZoneEntityOverrides(Path.Combine(folder, "zones.json")), () => new RadarStyles());

            foreach (var importantOnly in new[] { false, true })
            {
                var rule = engine.Resolve(Chest(SuppliesFinder.ChestPath + "Campaign", opened: false), "G1_1", importantOnly);
                Assert.Equal(("Supplies", false, true), (rule!.Name, rule.Hide, rule.Navigable));
                Assert.True(engine.Resolve(Chest(SuppliesFinder.ChestPath + "Campaign", opened: true), "G1_1", importantOnly)!.Hide);
                Assert.True(engine.Resolve(Chest("Metadata/Chests/Conquerors/SmallChest", opened: false), "G1_1", importantOnly)!.Hide);
            }
            Assert.False(ChestDisplayPolicy.ShouldHideNonRarePlainChest(Chest(SuppliesFinder.ChestPath + "Campaign", false)));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static string RepoRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder!.FullName, "release.ps1"))) folder = folder.Parent;
        return folder.FullName;
    }

    private static Poe2Live.EntityDot Chest(string path, bool opened) => new(
        1, 0, new System.Numerics.Vector2(5, 5), new GameVector3(), 0, Poe2Live.EntityCategory.Chest, path, 0, 0, false, 0,
        Poe2Live.Rarity.Normal, opened);
}
