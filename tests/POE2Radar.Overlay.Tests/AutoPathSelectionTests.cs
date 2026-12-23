using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class AutoPathSelectionTests
{
    [Fact]
    public void StopAutomaticTargetDiscovery_PreservesExistingRoutes()
    {
        var selected = new List<string> { "e:30", "t:exit" };
        var automatic = new HashSet<string> { "e:30", "t:exit" };

        RadarApp.StopAutomaticTargetDiscovery(automatic);

        Assert.Equal(["e:30", "t:exit"], selected);
        Assert.Empty(automatic);
    }

    private static NavTarget Target(string id, float x, bool autoPath = true, bool done = false, int radius = 24)
        => new(id, id, new System.Numerics.Vector2(x, 0), id, id.StartsWith("e:"), autoPath, GoalSearchRadius: radius, Done: done);

    [Fact]
    public void AutomaticTargets_AreTheNearestOnes_AndMarkedRulesGoFirst()
    {
        NavTarget[] targets =
        [
            Target("t:near landmark", 60, autoPath: false), Target("e:far", 500), Target("e:near", 100),
            Target("e:finished ritual", 80, done: true), Target("e:removed", 90), Target("e:here", 5),
        ];

        Assert.Equal(["e:near", "e:far", "t:near landmark"],
            RadarApp.ChooseAutomaticTargets(targets, default, id => id == "e:removed", 3));
        Assert.Equal(["e:near"], RadarApp.ChooseAutomaticTargets(targets, default, id => id == "e:removed", 1));
        var supplies = Target("e:supplies", 2000) with { MatchKey = "Metadata/Chests/Conquerors/SuppliesChestCampaign" };
        // Supplies come on top of the two.
        Assert.Equal(["e:supplies", "e:removed", "e:near"], RadarApp.ChooseAutomaticTargets([.. targets, supplies], default, _ => false, 2));
        Assert.Empty(RadarApp.ChooseAutomaticTargets(targets, default, _ => false, -1));
    }

    [Fact]
    public void HasReached_UsesAWiderRangeForLandmarks()
    {
        Assert.False(RadarApp.HasReached(Target("e:chest", 30), default));
        Assert.True(RadarApp.HasReached(Target("e:chest", 10), default));
        Assert.True(RadarApp.HasReached(Target("t:arena", 38, radius: 96), default));
        Assert.False(RadarApp.HasReached(Target("t:arena", 60, radius: 96), default));
    }

    [Fact]
    public void Ritual_KeepsItsPathUntilItIsFinished()
    {
        var ritual = Target("e:ritual", 5) with { MatchKey = "Metadata/Terrain/Leagues/Ritual/RitualRuneObject" };

        Assert.Equal(["e:ritual"], RadarApp.ChooseAutomaticTargets([ritual], default, _ => false, 1));
        Assert.Empty(RadarApp.ChooseAutomaticTargets([ritual with { Done = true }], default, _ => false, 1));
    }

    [Fact]
    public void Supplies_KeepTheirPathNextToTheClosedChest()
    {
        var supplies = Target("e:supplies", 3) with { MatchKey = "Metadata/Chests/Conquerors/SuppliesChestCampaign" };

        Assert.False(RadarApp.HasReached(supplies, default));
        Assert.Equal(["e:supplies"], RadarApp.ChooseAutomaticTargets([supplies], default, _ => false, 1));
    }
}
