// Ported from the Conquerors plugin of MordWraith/Gamehelper (GPL-3.0). The notice ships as Radar/Radar.GameHelper.GPLv3.LICENSE.txt.

namespace POE2Radar.Core.Game.Conquerors;

public sealed record Troop(string Id, string Name, int Power, HashSet<string> Traits)
{
    public int Life { get; init; }
    public int Damage { get; init; }
    public int AttackTimeMs { get; init; } = 1500;

    public bool Has(string trait) => Traits.Contains(trait);
    public bool BackLine => Has("Ranged") || Has("ThrownWeapon");
}

public sealed record Stack(Troop Type, int Count)
{
    public int Power => Type.Power * Count;
}

/// <summary>A place for troops on screen; Bounds is null while it is not shown.</summary>
public sealed record Card(Poe2Live.UiRect? Bounds, Stack? Stack);

/// <summary>Both rows keep four slots, also on smaller battlefields: front is 0..3, back is 4..7.</summary>
public readonly record struct FormationLayout(int Columns, int? SiegeColumn = null)
{
    /// <summary>Columns count from one on the left. Both Picts Ritual battlefields mirror the catapult.</summary>
    public static FormationLayout ForSiege(int columns, string missionId)
    {
        var column = missionId is "Conquerors_G3Q3_PictsRitual" or "Conquerors_Picts_Ritual_Endgame" ? 2 : 3;
        return new FormationLayout(columns, column <= columns ? column : null);
    }

    public bool InGrid(int slot) => slot % 4 < Columns;
    public bool IsSiegeSlot(int slot) => SiegeColumn is int column && slot == 4 + (column - 1);
    public bool CanPlace(int slot) => InGrid(slot) && !IsSiegeSlot(slot);
}

public sealed record Enemy(string Name, Stack?[] Slots, int RequiredPower)
{
    public FormationLayout Layout { get; init; } = new(4);
    public int Power => Slots.Sum(s => s?.Power ?? 0);

    public bool SameBattle(Enemy? other) => other is not null && Name == other.Name && RequiredPower == other.RequiredPower
        && Layout == other.Layout && Slots.SequenceEqual(other.Slots);
}

/// <param name="Editing">The army window is open.</param>
/// <param name="RosterLoaded">The reserves are known; the game loads them when the army window is opened once.</param>
public sealed record Battle(Enemy? Enemy, Card[] Army, Card[] Reserves, Poe2Live.UiRect? ReserveClip, bool Editing, bool RosterLoaded);
