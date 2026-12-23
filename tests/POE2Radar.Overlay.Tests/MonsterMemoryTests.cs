using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using Xunit;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay.Tests;

public sealed class MonsterMemoryTests
{
    private static readonly NumVec2 Near = new(0, 0), Far = new(400, 0);

    private static Poe2Live.EntityDot Monster(uint id, float x = 0, int hp = 100, byte reaction = 0,
        Poe2Live.Rarity rarity = Poe2Live.Rarity.Normal, int hpMax = 100)
        => new(id, 0x1000, new NumVec2(x, 0), default, 0f, Poe2Live.EntityCategory.Monster, "Metadata/Monsters/Test",
            hp, hpMax, false, reaction, rarity, false);

    private static List<Poe2Live.EntityDot> Step(MonsterMemory m, NumVec2 player, double t, params Poe2Live.EntityDot[] now)
        => m.Update(1, 7, player, now, t);

    [Fact]
    public void LeftBehind_StaysAtItsLastSpot()
    {
        var m = new MonsterMemory();
        Assert.Empty(Step(m, Near, 0, Monster(1, 10)));
        Assert.Empty(Step(m, Near, 1, Monster(1, 20)));
        Assert.Equal(20f, Assert.Single(Step(m, Far, 2)).Grid.X);
        Assert.Single(Step(m, Far, 500));
        Assert.Empty(Step(m, Near, 501, Monster(1, 5)));
    }

    [Fact]
    public void DeadOrFriendly_IsNotRemembered()
    {
        var m = new MonsterMemory();
        Step(m, Near, 0, Monster(1), Monster(2));
        Step(m, Near, 1, Monster(1, hp: 0), Monster(2, reaction: 1));
        Assert.Empty(Step(m, Far, 2));
    }

    [Fact]
    public void GoneOnReturn_IsForgottenOnlyAfterAMoment()
    {
        var m = new MonsterMemory();
        Step(m, Near, 0, Monster(1), Monster(2));
        Assert.Equal(2, Step(m, Far, 1).Count);
        Assert.Empty(Step(m, Near, 2));
        Assert.Equal(2, Step(m, Far, 2.5).Count);   // one short miss up close does not count
        Step(m, Near, 3);
        Step(m, Near, 4.1);
        Assert.Empty(Step(m, Far, 5));
    }

    [Fact]
    public void NewArea_StartsEmpty()
    {
        var m = new MonsterMemory();
        Step(m, Near, 0, Monster(1));
        Assert.Empty(m.Update(1, 8, Far, [], 1));
        Assert.Empty(Step(m, Far, 2));
    }

    [Theory]
    [InlineData(Poe2Live.Rarity.Normal, false, true)]
    [InlineData(Poe2Live.Rarity.Magic, true, false)]
    public void Switches_WorkPerRarity(Poe2Live.Rarity rarity, bool withoutNormal, bool withoutMagic)
    {
        var e = Monster(1, rarity: rarity);
        var tier = EntityImportanceHelper.Classify(e, new RadarStyles());
        Assert.True(EntityImportanceHelper.MonsterShown(tier, e, new RadarSettings()));
        Assert.Equal(withoutNormal, EntityImportanceHelper.MonsterShown(tier, e, new RadarSettings { ShowNormalMonsters = false }));
        Assert.Equal(withoutMagic, EntityImportanceHelper.MonsterShown(tier, e, new RadarSettings { ShowMagicMonsters = false }));
    }

    [Fact]
    public void EffectWithoutLife_IsNotShownAsAMonster()
    {
        var e = Monster(1, hp: 0, hpMax: 0);
        Assert.False(EntityImportanceHelper.MonsterShown(EntityImportance.NormalMonster, e, new RadarSettings()));
    }
}
