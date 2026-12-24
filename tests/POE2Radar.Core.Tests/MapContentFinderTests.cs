using POE2Radar.Core.Game;
using Xunit;
using Vector2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Tests;

public sealed class MapContentFinderTests
{
    private const string Blank = "Metadata/Terrain/forced_blank.tdt";
    private const string Rubble = "Metadata/Terrain/Doodads/Leagues/AbyssNew/Scatter/scatter03.ao";
    private const string Camp = "Metadata/Terrain/Doodads/Leagues/Expedition/Encampment/tent.ao";
    private static readonly Poe2Live.TerrainData Open = new(Enumerable.Repeat((byte)1, 1000 * 1000).ToArray(), 1000, 1000);

    private static StatArrayStruct Stat(int id, int value = 1) => new() { Key = id, Value = value };

    private static IEnumerable<(string, Vector2)> Block(int x, int y, int width = 3)
        => from dx in Enumerable.Range(0, width) from dy in Enumerable.Range(0, 3) select (Blank, new Vector2(x + dx, y + dy) * 23);

    private static void AddPit(MapContentFinder finder, Vector2 center, params int[] degrees)
    {
        foreach (var d in degrees)
            finder.AddDecoration(Rubble, center + 38 * new Vector2(MathF.Cos(d * MathF.PI / 180), MathF.Sin(d * MathF.PI / 180)));
    }

    [Fact]
    public void Stats_SayWhatTheMapHolds()
    {
        var finder = new MapContentFinder();
        Assert.False(finder.Summary.Any);
        finder.ObserveStats([Stat(Poe2.GameStatIds.MapNodeHasBreach), Stat(Poe2.GameStatIds.MapAdditionalBreaches, 2),
            Stat(Poe2.GameStatIds.MapContainsRituals), Stat(Poe2.GameStatIds.MapSpawnAbysses, 0),
            Stat(Poe2.GameStatIds.MapExtraEssences), Stat(Poe2.GameStatIds.MapNoEssences)]);
        Assert.Equal(new MapContentSummary(3, 0, false, true, false, false, false), finder.Summary);
    }

    [Fact]
    public void Breach_IsTheMiddleOfItsFreeBlock_OnlyWhenTheMapHasOne()
    {
        var finder = new MapContentFinder();
        finder.ReadTiles(Block(10, 10));
        finder.UpdateEstimates(Open);
        Assert.Empty(finder.Places);

        finder.ObserveStats([Stat(Poe2.GameStatIds.MapContainsBreach)]);
        finder.UpdateEstimates(Open);
        Assert.Equal(new Vector2(11.5f * 23), Assert.Single(finder.Places).Grid);
    }

    [Fact]
    public void TwoPossibleBreaches_AreNotShown_UntilACampRulesOneOut()
    {
        var finder = new MapContentFinder();
        finder.ObserveStats([Stat(Poe2.GameStatIds.MapContainsBreach)]);
        finder.ReadTiles(Block(10, 10).Concat(Block(20, 20)));
        finder.UpdateEstimates(Open);
        Assert.Empty(finder.Places);

        finder.AddDecoration(Camp, new Vector2(21.5f * 23) + new Vector2(5));
        finder.UpdateEstimates(Open);
        Assert.Equal(new Vector2(11.5f * 23), Assert.Single(finder.Places).Grid);
    }

    [Fact]
    public void LargerBlock_IsNoBreach()
    {
        var finder = new MapContentFinder();
        finder.ObserveStats([Stat(Poe2.GameStatIds.MapContainsBreach)]);
        finder.ReadTiles(Block(10, 10, width: 5));
        finder.UpdateEstimates(Open);
        Assert.Empty(finder.Places);
    }

    [Fact]
    public void Pit_IsTheMiddleOfARing()
    {
        var finder = new MapContentFinder();
        AddPit(finder, new(230, 230), 0, 90, 180, 270);
        finder.UpdateEstimates(Open);
        Assert.Equal(new Vector2(230, 230), Assert.Single(finder.Places).Grid);
        Assert.True(finder.Summary.Abyss);
    }

    [Fact]
    public void RubbleOnOneSide_IsNoPit()
    {
        var finder = new MapContentFinder();
        AddPit(finder, new(230, 230), 0, 10, 20, 30);
        finder.UpdateEstimates(Open);
        Assert.Empty(finder.Places);
    }

    [Fact]
    public void RealPit_ReplacesTheEstimate_AndStaysAwayOnceDone()
    {
        var finder = new MapContentFinder();
        AddPit(finder, new(230, 230), 0, 90, 180, 270);
        finder.UpdateEstimates(Open);
        var estimate = Assert.Single(finder.Places);

        var seen = finder.See(MapContentFinder.Kind.AbyssPit, new(236, 228), done: false);
        Assert.Equal((estimate.Id, new Vector2(236, 228)), (seen.Id, seen.Grid));
        finder.PlayerAt(new(236, 228));
        Assert.False(seen.Done);

        finder.BeginPass();
        finder.PlayerAt(new(236, 228));
        Assert.True(seen.Done);

        finder.Restart();
        AddPit(finder, new(230, 230), 0, 90, 180, 270);
        finder.UpdateEstimates(Open);
        Assert.True(Assert.Single(finder.Places).Done);
    }

    [Fact]
    public void WallsAllAround_MarkAStronghold()
    {
        var center = new Vector2(11.5f * 23);
        var walls = Enumerable.Range(0, 24).Select(i => center + 40 * new Vector2(MathF.Cos(i * MathF.PI / 12 + 0.05f), MathF.Sin(i * MathF.PI / 12 + 0.05f)));
        Assert.Equal(center, Assert.Single(MapContentFinder.FindStronghold(walls)));
        Assert.Empty(MapContentFinder.FindStronghold(walls.Take(12)));
    }
}
