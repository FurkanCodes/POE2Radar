using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Web;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class PathContentTests
{
    private static readonly Dictionary<string, string> NoColors = new();

    private static List<DisplayRule> RitualRules() =>
    [
        new() { Name = "BloodPool", Label = "Ritual", Navigable = true },
        new() { Name = "Ritual", Navigable = true },
        new() { Name = "ServerIcon · Ritual", Navigable = true },
        new() { Name = "Strongbox · Arcane", Navigable = true },
        new() { Name = "Rare monsters" },
        new() { Name = "My thing", Navigable = true },
    ];

    [Fact]
    public void EveryRuleOfOneContent_SharesOneEntry()
    {
        var entries = PathContent.List(RitualRules(), NoColors);

        Assert.Equal(["Ritual", "Strongbox", "My thing"], entries.Select(e => e.Name));
    }

    [Fact]
    public void ShippedRules_IncludeSuppliesAndRitualWithPathsAndDifferentColors()
    {
        var rules = DisplayRules.BuildDefault(new RadarStyles(), true, []);
        DisplayRules.MigrateEndgameMechanics(rules);
        EndgameMechanicCatalog.AddSuppliesRule(rules);

        var entries = PathContent.List(rules, NoColors);

        Assert.True(entries.Single(e => e.Name == "Supplies").ShowPath);
        Assert.True(entries.Single(e => e.Name == "Ritual").ShowPath);
        Assert.NotEqual(PathContent.DefaultColor("Supplies"), PathContent.DefaultColor("Ritual"));
    }

    [Fact]
    public void Colors_DefaultChosenAndReset()
    {
        var chosen = PathContent.WithColor(NoColors, "Ritual", "#00ff00");

        Assert.Equal("#00FF00", PathContent.Color(chosen, "ritual"));
        Assert.True(PathContent.List(RitualRules(), chosen)[0].CustomColor);
        Assert.Empty(NoColors);
        Assert.Equal(PathContent.DefaultColor("Ritual"), PathContent.Color(PathContent.WithColor(chosen, "Ritual", null), "Ritual"));
        Assert.Equal(PathContent.DefaultColor("Ritual"),
            PathContent.Color(new Dictionary<string, string> { ["Ritual"] = "red" }, "Ritual"));
        Assert.True(PathContent.IsColor(PathContent.DefaultColor("Some landmark")));
    }

    [Fact]
    public void SetPath_ChangesEveryRuleOfThatContentOnly()
    {
        var file = Path.Combine(Path.GetTempPath(), $"rules-{Guid.NewGuid():N}.json");
        try
        {
            var rules = new DisplayRules(file);
            rules.Replace(RitualRules());

            PathContent.SetPath(rules, "Ritual", false);

            Assert.Equal(["Strongbox · Arcane", "My thing"], rules.All.Where(r => r.Navigable).Select(r => r.Name));
            Assert.False(PathContent.List(rules.All, NoColors).Single(e => e.Name == "Ritual").ShowPath);
        }
        finally { File.Delete(file); }
    }
}
