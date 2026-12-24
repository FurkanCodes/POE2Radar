using System.Reflection;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class SettingsLookTests
{
    [Theory]
    [InlineData(0.98f, 2, 1.5f)]   // the old size was too small
    [InlineData(2.5f, 2, 2.5f)]    // already larger: stays
    [InlineData(0.6f, 3, 0.6f)]    // made smaller after the update: stays
    public void RadarLook_MakesIconsLargerOnce(float before, int version, float after)
    {
        var settings = new RadarSettings { GlobalIconScale = before, RadarLookVersion = version };
        RadarLook.Apply(settings);
        Assert.Equal(after, settings.GlobalIconScale);
    }

    [Theory]
    [InlineData("HideoutLimestone", true)]
    [InlineData("G1_town", true)]
    [InlineData("MapHideoutFelled", false)]
    [InlineData("MapSunTemple", false)]
    [InlineData("G_Endgame_Town", true)]
    [InlineData("Delirium_Act1Town", false)]   // the Simulacrum
    [InlineData("G1_1", false)]
    [InlineData("", false)]
    public void Radar_IsHiddenInTownsAndHideouts(string area, bool hidden)
    {
        Assert.True(new RadarSettings().HideRadarInTown);
        Assert.Equal(hidden, POE2Radar.Core.Game.ZoneGuide.IsTownOrHideout(area));
    }

    [Fact]
    public void Radar_ShowsOnlyIconsByDefault() => Assert.False(new RadarSettings().ShowMapNames);

    [Theory]
    [InlineData(3440, 1440)]
    [InlineData(1920, 1080)]
    [InlineData(1280, 720)]
    [InlineData(800, 600)]
    public void SettingsWindow_IsLargeButFitsTheScreen(float width, float height)
    {
        var size = ImGuiRadarOverlay.SettingsWindowSize(width, height);
        Assert.InRange(size.X, width * 0.4f, width);
        Assert.InRange(size.Y, height * 0.5f, height);
    }

    /// <summary>A missing picture leaves an empty place without any error, which is how the Atlas icons went missing before.</summary>
    [Fact]
    public void EveryPictureTheSettingsUse_Exists()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var source = typeof(ImGuiRadarOverlay);
        var groupIcons = (Dictionary<string, string>)source.GetField("AtlasGroupIcons", flags)!.GetValue(null)!;
        Assert.All(groupIcons.Values, name => Assert.True(AtlasContentIcons.TryGetPath(name, out _), name));

        var pages = ((Array)source.GetField("SettingsPages", flags)!.GetValue(null)!).Cast<System.Runtime.CompilerServices.ITuple>()
            .SelectMany(group => ((Array)group[1]!).Cast<object>())
            .Select(page => (string)page.GetType().GetProperty("Icon")!.GetValue(page)!).ToArray();
        Assert.NotEmpty(pages);
        Assert.All(pages, icon => Assert.True(
            icon.StartsWith("atlas:") ? AtlasContentIcons.TryGetPath(icon["atlas:".Length..], out _) : GameIcons.Find(icon) is not null, icon));
    }

    [Fact]
    public void EveryAtlasContent_HasItsPicture()
        => Assert.All(
            AtlasCatalog.Shared.MapContents.Where(c => !string.IsNullOrWhiteSpace(c.IconBasename)),
            c => Assert.True(AtlasContentIcons.TryGetPath(c.IconBasename, out _), $"{c.Name}: {c.IconBasename}"));
}
