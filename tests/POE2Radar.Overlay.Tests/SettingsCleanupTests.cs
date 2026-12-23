using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Web;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class SettingsCleanupTests
{
    [Fact]
    public void ShippedSettings_OnlyContainSettingsThatExist()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };
        Assert.NotNull(JsonSerializer.Deserialize<RadarSettings>(File.ReadAllText(ShippedSettingsPath()), options));
    }

    [Fact]
    public void SettingsFromBeforeTheCleanup_StillLoad()
    {
        const string old = """
            { "fpsCap": 90, "liveRefreshHz": 41, "atlasSearchRange": 3, "atlasMapGroups": [ { "name": "x" } ],
              "lootTracker": { "compactWidth": 700 }, "waystoneAlchemy": { "tabletAlchemyUnlocked": true } }
            """;
        var settings = JsonSerializer.Deserialize<RadarSettings>(old,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Assert.Equal(90, settings.FpsCap);
        Assert.Equal(41, settings.LiveRefreshHz);
    }

    [Fact]
    public void Dashboard_HasNoUnfilledTooltips()
        => Assert.DoesNotMatch(new Regex(@"\{\{H\.\w+\}\}"), DashboardHtml.Page);

    private static string ShippedSettingsPath([CallerFilePath] string here = "")
        => Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "POE2Radar.Overlay", "Config", "Defaults", "radar_settings.json");
}
