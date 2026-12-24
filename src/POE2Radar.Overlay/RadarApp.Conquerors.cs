using POE2Radar.Core.Game;
using POE2Radar.Core.Game.Conquerors;

namespace POE2Radar.Overlay;

/// <summary>What the battle planner shows. Target and Plan are null until a battle was selected.</summary>
public sealed record ConquerorsView(Battle Battle, Enemy? Target, Plan? Plan, bool Locked);

/// <summary>Suggests an army for the battle that is selected on the world map. Ported from GameHelper's Conquerors plugin; reads only.</summary>
public sealed partial class RadarApp
{
    private const int ConquerorsReadHz = 10;
    private readonly PerformanceCadence _conquerorsCadence = new();
    private volatile ConquerorsView? _conquerorsView;
    private volatile bool _conquerorsLocked;
    private volatile bool _armyOpen;
    private Enemy? _battleTarget;
    private Plan? _battlePlan;
    private Stack[] _battleRoster = [];

    /// <summary>World thread.</summary>
    private void RefreshConquerors(nint inGameState)
    {
        _armyOpen = _worldLive.IsArmyOpen(inGameState);
        try { UpdateConquerors(inGameState); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Battle planner: {ex.Message}");
            ClearConquerors();
        }
    }

    private void UpdateConquerors(nint inGameState)
    {
        if (!_settings.Conquerors.Enabled || _worldLive.OpenWorldMap(inGameState) == 0) { ClearConquerors(); return; }
        if (!_conquerorsCadence.IsDue(ConquerorsReadHz)) return;
        ResolveGameClientSize(out var width, out var height);
        var locked = _conquerorsLocked;
        var battle = width > 0 && height > 0 ? _worldLive.ReadBattle(inGameState, locked, width, height) : null;
        if (battle is null)
        {
            // While a card moves, the army cannot be read for a moment: keep what is shown.
            if (!_armyOpen) _conquerorsView = null;
            return;
        }

        if (!locked && battle.Enemy is { } enemy && !enemy.SameBattle(_battleTarget)) (_battleTarget, _battlePlan) = (enemy, null);
        if (_battleTarget is { } target)
        {
            var roster = SortedTroops(battle);
            if (_battlePlan is null || !_battleRoster.SequenceEqual(roster))
                (_battleRoster, _battlePlan) = (roster, FormationPlanner.Suggest(roster, target));
        }
        _conquerorsView = new ConquerorsView(battle, _battleTarget, _battlePlan, locked);
    }

    /// <summary>Always in the same order, so moving a card between army and reserve does not change the plan.</summary>
    internal static Stack[] SortedTroops(Battle battle)
        => battle.Army.Concat(battle.Reserves).Select(c => c.Stack).OfType<Stack>()
            .OrderBy(s => s.Type.Id, StringComparer.Ordinal).ThenByDescending(s => s.Count).ToArray();

    private void ClearConquerors()
    {
        if (_conquerorsView is null && _battleTarget is null && !_conquerorsLocked) return;
        _conquerorsView = null;
        _conquerorsLocked = false;
        (_battleTarget, _battlePlan, _battleRoster) = (null, null, []);
    }
}
