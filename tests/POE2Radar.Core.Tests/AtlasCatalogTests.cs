using POE2Radar.Core.Game;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class AtlasCatalogTests
{
    [Fact]
    public void Shared_LoadsEmbeddedMapNames()
    {
        var name = AtlasCatalog.Shared.MapName("MapRavine");
        Assert.Equal("Ravine", name);
    }

    [Theory]
    [InlineData("Conquerors_Endgame_Recruit", "Recruitment Outpost")]
    [InlineData("Conquerors_Castle_Karui", "Morukoa Castle")]
    [InlineData("ChayulaLeague_Tower", "Hive Fortress")]
    [InlineData("G_Endgame_Town", "The Ziggurat Refuge")]
    [InlineData("RitualLeagueBoss", "Crux of Nothingness")]
    [InlineData("PlayerAtlasHideout", "Player Hideout")]
    public void NonMapAreaCodes_AreAcceptedAndNamed(string code, string expected)
    {
        Assert.True(Poe2Atlas.IsAtlasAreaCode(code));
        Assert.Equal(expected, AtlasCatalog.Shared.MapName(code));
        Assert.False(string.IsNullOrWhiteSpace(AtlasCatalog.Shared.LocalizedMapName(code, "french"))); // untranslated falls back
    }

    [Fact]
    public void EveryBiomeUpToMax_HasALabel()
    {
        for (byte id = 0; id <= Poe2.AtlasNode.MaxBiome; id++)
            Assert.NotEqual("Unknown", AtlasCatalog.Shared.Biome(id).Name);
    }

    [Fact]
    public void AddUnique_SkipsInternalPlaceholders()
    {
        var tags = new List<string>();
        Poe2Atlas.AddUnique(tags, "[DNT] Breach City - Not Shown to Players");
        Poe2Atlas.AddUnique(tags, "Powerful Map Boss");
        Assert.Equal(["Powerful Map Boss"], tags);
    }

    [Fact]
    public void Shared_ClassifiesCitadelAsArbiter()
    {
        var map = AtlasCatalog.Shared.Maps.FirstOrDefault(m => m.Name.Contains("Citadel"));
        Assert.Contains("arbiter", map.Tags);
    }

    [Fact]
    public void Shared_LoadsGameHelperMapMetadata()
    {
        var map = AtlasCatalog.Shared.Map("MapAzmerianRanges");

        Assert.NotNull(map);
        Assert.Equal("map", map?.Group);
        Assert.Contains("craft", map?.Tags ?? []);
    }

    [Fact]
    public void Shared_ExposesDefaultTargetRoutes()
    {
        Assert.Contains(AtlasCatalog.Shared.DefaultRouteTargets, t => t.Name.Contains("Patriarch Halls"));
        Assert.Contains(AtlasCatalog.Shared.DefaultRouteTargets, t => t.Match == "type:unique");
    }

    [Fact]
    public void ContentInfoFor_MatchesKnownMechanic()
    {
        var info = AtlasCatalog.Shared.ContentInfoFor("map_atlas_node_has_breach");
        Assert.NotNull(info);
        Assert.Equal("Br", info?.Abbrev);
    }

    [Fact]
    public void Shared_ExposesGameHelperMapContentCatalog()
    {
        var beast = AtlasCatalog.Shared.MapContents.FirstOrDefault(c => c.Name == "Great Beast");

        Assert.Equal("Great Beast", beast.Name);
        Assert.Contains("Hilda", beast.Description);
        Assert.NotNull(AtlasCatalog.Shared.MapContentInfoFor("Great Beast"));
    }

    [Fact]
    public void MapContentNameForBadgeId_ResolvesGreatBeast()
    {
        Assert.Equal("Great Beast", AtlasCatalog.Shared.MapContentNameForBadgeId(0x0002006F));
    }

    [Fact]
    public void ContentIsKnownByTheGamesOwnId()
    {
        Assert.Equal("Powerful Map Boss", AtlasCatalog.Shared.MapContentNameForId("PowerfulMapBoss"));
        Assert.Equal("Corruption", AtlasCatalog.Shared.MapContentNameForBadgeId(0x000203E8));
        Assert.Equal("Behemoth's Bounty", AtlasCatalog.Shared.MapContentNameForBadgeId(140));
        Assert.NotNull(AtlasCatalog.Shared.MapContentInfoFor("Corrupted Nexus"));
        Assert.NotNull(AtlasCatalog.Shared.MapContentInfoFor("Grand Mirror"));
    }

    [Theory]
    [InlineData("", "Powerful Map Boss", true)]
    [InlineData("deadlyboss", "Deadly Map Boss", true)]
    [InlineData("pinnacle", "Pinnacle Map Boss", true)]
    [InlineData("arbiter", "Powerful Map Boss", false)]
    public void CorruptedMapWithABossIsACorruptedNexus(string mapTag, string boss, bool nexus)
    {
        List<string> tags = ["Powerful Map Boss", "Corruption"];
        Poe2Atlas.AddDerivedContent(tags, [mapTag]);
        Assert.Contains(boss, tags);
        Assert.Equal(nexus, tags.Contains("Corrupted Nexus"));

        List<string> noBoss = ["Corruption"];
        Poe2Atlas.AddDerivedContent(noBoss, [mapTag]);
        Assert.Equal(["Corruption"], noBoss);
    }
}
