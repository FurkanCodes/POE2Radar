using POE2Radar.Core.Game;
using POE2Radar.Core.Game.Conquerors;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class ConquerorsPlannerTests
{
    private static Stack Troops(string name, int power, int count, params string[] traits)
        => new(new Troop(name, name, power, [.. traits]), count);

    private static Enemy Against(int required, FormationLayout layout, params Stack?[] slots)
        => new("Test", [.. slots, .. new Stack?[8 - slots.Length]], required) { Layout = layout };

    [Fact]
    public void MeleeGoesInFront_AndRangedBehind()
    {
        var sword = Troops("Sword", 10, 10, "Melee", "Human");
        var bow = Troops("Bow", 10, 10, "Ranged", "Human");
        var plan = FormationPlanner.Suggest([bow, sword], Against(0, new(4), Troops("Wolf", 10, 20, "Melee", "Beast")));
        Assert.InRange(Array.IndexOf(plan.Slots, sword), 0, 3);
        Assert.InRange(Array.IndexOf(plan.Slots, bow), 4, 7);
        Assert.Equal(200, plan.Power);
    }

    [Fact]
    public void TroopsThatCounterTheEnemyWin_ButNotBelowTheRequiredPower()
    {
        var hunter = Troops("Hunter", 10, 10, "Melee", "EffectiveBeasts");
        var guard = Troops("Guard", 10, 12, "Melee");
        var wolves = Troops("Wolf", 10, 20, "Melee", "Beast");
        var oneSlot = new FormationLayout(1, 1); // the back slot is taken by the siege card
        Assert.Same(hunter, FormationPlanner.Suggest([guard, hunter], Against(0, oneSlot, wolves)).Slots[0]);
        Assert.Same(guard, FormationPlanner.Suggest([guard, hunter], Against(120, oneSlot, wolves)).Slots[0]);
    }

    [Fact]
    public void SiegeSlotAndMissingColumnsStayEmpty()
    {
        var layout = FormationLayout.ForSiege(3, "Conquerors_Prison_Endgame");
        Assert.Equal(3, layout.SiegeColumn);
        Assert.Equal(2, FormationLayout.ForSiege(4, "Conquerors_Picts_Ritual_Endgame").SiegeColumn);
        var roster = Enumerable.Range(0, 12).Select(i => Troops("T" + i, 10 + i, 5, i % 2 == 0 ? "Melee" : "Ranged")).ToArray();
        var plan = FormationPlanner.Suggest(roster, Against(0, layout, Troops("Wolf", 10, 20, "Melee")));
        Assert.Equal([3, 6, 7], Enumerable.Range(0, 8).Where(i => plan.Slots[i] is null));
        Assert.Equal(roster.Length, plan.EffectivePower.Count);
    }

    [Fact]
    public void NoTroops_NoPlan() => Assert.Equal(0, FormationPlanner.Suggest([], Against(50, new(4), Troops("Wolf", 1, 1))).Power);

    [Fact]
    public void TheSameBattleIsRecognized()
    {
        var wolves = Troops("Wolf", 10, 20);
        Assert.True(Against(5, new(4), wolves).SameBattle(Against(5, new(4), wolves)));
        Assert.False(Against(5, new(4), wolves).SameBattle(Against(6, new(4), wolves)));
        Assert.False(Against(5, new(4), wolves).SameBattle(null));
    }
}
