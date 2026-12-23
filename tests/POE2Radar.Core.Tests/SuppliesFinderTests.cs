using POE2Radar.Core.Game;
using Xunit;
using Vector2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Tests;

public sealed class SuppliesFinderTests
{
    private const string Model = "Metadata/Terrain/Doodads/Leagues/Conquerors/Supplies/Act4/Supplies_Karui_01.ao";

    [Fact]
    public void SuppliesModel_MarksThePlace_AndTheChestMovesItToTheExactSpot()
    {
        var finder = new SuppliesFinder();
        finder.AddDecoration(Model, new(500, 300), -90);

        var place = Assert.Single(finder.Places);
        Assert.Equal(new Vector2(500, 300), place.Grid);

        var seen = finder.SeeChest(new(515, 312), -80, opened: false);
        Assert.Same(place, seen);
        Assert.Single(finder.Places);
        Assert.Equal((new Vector2(515, 312), -80f, true), (place.Grid, place.Height, place.ChestVisible));

        finder.BeginPass();
        Assert.False(place.ChestVisible);
    }

    [Fact]
    public void OpenedChest_StaysOpened_WhenTheAreaIsLoadedAgain()
    {
        var finder = new SuppliesFinder();
        finder.SeeChest(new(100, 100), 0, opened: true);
        finder.Restart();
        finder.BeginPass();
        finder.AddDecoration(Model, new(110, 110), 0);

        Assert.True(Assert.Single(finder.Places).Opened);
    }

    [Theory]
    [InlineData("Metadata/Chests/Conquerors/SuppliesChestCampaign", true)]
    [InlineData("metadata/chests/conquerors/supplieschestcampaign", true)]
    [InlineData("Metadata/Chests/Conquerors/SmallChest", false)]
    [InlineData("Metadata/Chests/VaalChest", false)]
    public void IsChest_KnowsOnlyTheMainChest(string path, bool expected)
        => Assert.Equal(expected, SuppliesFinder.IsChest(path));

    public static IEnumerable<object[]> RoomsInAllTurns()
        => SuppliesFinder.Rooms.SelectMany(r => Enumerable.Range(0, 8).Select(t => new object[] { r.Name, t }));

    [Theory]
    [MemberData(nameof(RoomsInAllTurns))]
    public void RoomWithoutModel_IsFoundOnce_WhenAPropIsMissingAndOthersAreScattered(string name, int turn)
    {
        var room = SuppliesFinder.Rooms.Single(r => r.Name == name);
        var chest = new Vector2(1500.4f, 900.7f);
        var finder = new SuppliesFinder();
        foreach (var prop in room.Props.Skip(1))
            finder.AddDecoration(prop.Model, chest + SuppliesFinder.Turn(prop.FromChest, turn) + new Vector2(0.5f, -0.5f), -25);

        // The same props all over the rest of the area, as in a real zone.
        var random = new Random(turn);
        var models = SuppliesFinder.Rooms.SelectMany(r => r.Props).Select(p => p.Model).Distinct().ToArray();
        for (var i = 0; i < 1500; i++)
            finder.AddDecoration(models[random.Next(models.Length)],
                new(random.Next(0, 1300), random.Next(0, 2500)), 0);
        finder.MatchRooms();

        var place = Assert.Single(finder.Places);
        Assert.True(Vector2.Distance(chest, place.Grid) < 2f, $"{place.Grid} is not at {chest}");
        Assert.Equal(-25f, place.Height);
    }
}
