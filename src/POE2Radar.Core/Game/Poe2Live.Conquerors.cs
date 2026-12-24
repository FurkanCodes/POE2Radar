using POE2Radar.Core.Game.Conquerors;

namespace POE2Radar.Core.Game;

/// <summary>
/// Battles of the Conquerors league on the world map: the enemy's formation, your army and your reserves.
/// Ported from the Conquerors plugin of MordWraith/Gamehelper (GPL-3.0). Reads only.
/// </summary>
public sealed partial class Poe2Live
{
    private const int MaxReserves = 256;
    private readonly Dictionary<nint, Troop> _troops = new();
    private int _troopsVersion = -1;

    /// <summary>The world map window with the act maps, the Atlas and the missions; 0 while it is closed.</summary>
    public nint OpenWorldMap(nint inGameState)
    {
        var ui = inGameState == 0 ? 0 : Ptr(inGameState + Poe2.InGameState.KeyboardUiRootStructPtr);
        var map = ui == 0 ? 0 : Ptr(ui + Poe2.UiRootStruct.WorldMapPanelPtr);
        return ShownElement(map) ? map : 0;
    }

    /// <summary>The window where troops are moved between your army and the reserves.</summary>
    public bool IsArmyOpen(nint inGameState)
    {
        var ui = inGameState == 0 ? 0 : Ptr(inGameState + Poe2.InGameState.KeyboardUiRootStructPtr);
        return ui != 0 && ShownElement(Ptr(ui + Poe2.UiRootStruct.ArmyPanelPtr));
    }

    /// <param name="keepArmy">Read the army although no battle is selected: the enemy is locked.</param>
    public Battle? ReadBattle(nint inGameState, bool keepArmy, float winW, float winH)
    {
        if (_troopsVersion != OffsetOverrides.Version) { _troops.Clear(); _troopsVersion = OffsetOverrides.Version; }
        var map = OpenWorldMap(inGameState);
        if (map == 0) { _troops.Clear(); return null; }
        var missions = FindMissions(map);
        if (missions == 0) return null;
        // Finished missions only have the tooltip. A selected one wins when the mouse crosses another icon.
        var enemy = ReadMission(ChildAt(missions, 0));
        if (enemy is null && ChildAt(map, Poe2.Conquerors.TooltipChild) is var tooltip && ShownElement(tooltip))
            enemy = ReadMission(ChildAt(tooltip, Poe2.Conquerors.TooltipMissionChild)) ?? ReadAtlasBattle(ChildAt(tooltip, Poe2.Conquerors.TooltipAtlasChild));

        var selector = Ptr(Ptr(inGameState + Poe2.InGameState.KeyboardUiRootStructPtr) + Poe2.UiRootStruct.ArmyPanelPtr);
        var editing = ShownElement(selector);
        if (!editing && enemy is null && !keepArmy) return null;
        var panel = UiPath(selector, 0, 0, 1, 0);
        var editGrid = UiPath(panel, 0, 0, 1, 1, 1);
        if (ReadFormation(editing ? editGrid : UiPath(missions, 3, 1), winW, winH) is not { } army) return null;

        // The window keeps the reserves after it was opened once, also while it is closed.
        var scroll = UiPath(panel, 1, 1);
        var reserves = ReadReserves(scroll, winW, winH);
        // While a card moves, the window is incomplete for a moment. Keep the plan from before.
        if (editing && reserves is null) return null;
        return new Battle(enemy, army, reserves ?? [], editing ? RectOf(scroll, winW, winH) : null, editing,
            reserves is not null && IsFormation(editGrid));
    }

    /// <summary>The mission layer moves among the map's children; the army bar in it is always there.</summary>
    private nint FindMissions(nint map)
        => ElementChildren(map, 128).FirstOrDefault(layer => ShownElement(layer) && IsFormation(UiPath(layer, 3, 1)));

    private Enemy? ReadMission(nint controller)
    {
        var panel = ChildAt(controller, 0);
        return ShownElement(controller) && ShownElement(panel) ? ReadEnemy(UiPath(panel, 0, 1, 0, 0), LabelText(UiPath(panel, 1, 2)), controller) : null;
    }

    /// <summary>A battle on the Atlas is part of the map's details, next to its name and content.</summary>
    private Enemy? ReadAtlasBattle(nint details)
    {
        if (!ShownElement(details)) return null;
        foreach (var part in ElementChildren(details, 64))
            if (ShownElement(part) && ElementChildren(part, 8).Any(s => ElementChildren(s, 8) is { Count: 1 } only && IsFormation(only[0])))
                return ReadEnemy(part, LabelText(ChildAt(details, 0)), 0);
        return null;
    }

    /// <param name="mission">Window that points to the mission's row; 0 on the Atlas, where there is none.</param>
    private Enemy? ReadEnemy(nint sections, string name, nint mission)
    {
        nint grid = 0;
        int required = 0, shown = 0;
        var siege = false;
        // Requirements are above or below the formation, so the sections are told by their shape.
        foreach (var section in ElementChildren(sections, 32))
        {
            var parts = ElementChildren(section, 32);
            if (parts.Count == 3)
            {
                // A mission has the number one step further out than the Atlas.
                required = LabelNumber(UiPath(parts[2], 1, 1));
                if (required == 0) required = LabelNumber(UiPath(parts[2], 0, 1));
                siege = ShownElement(parts[1]);
            }
            else if (parts.Count == 1)
            {
                if (IsFormation(parts[0])) grid = parts[0];
                else if (ElementChildren(ChildAt(parts[0], 0), 8) is { Count: 3 } power) shown = LabelNumber(power[2]);
            }
        }
        if (ReadCards(grid, 0, 0) is not { } cards) return null;

        var width = cards.Length / 2;
        // The Atlas only says that a siege weapon is needed, not where: the third column is right for most missions.
        var layout = mission != 0 ? ReadLayout(mission, name, required, width) : siege ? FormationLayout.ForSiege(width, "") : new(width);
        // The back row is above the front row.
        var slots = new Stack?[8];
        for (var column = 0; column < Math.Min(width, layout.Columns); column++)
        {
            slots[column] = cards[width + column].Stack;
            slots[4 + column] = cards[column].Stack;
        }
        var enemy = new Enemy(name, slots, required) { Layout = layout };
        return name.Length > 0 && enemy.Power > 0 && (shown == 0 || shown == enemy.Power) ? enemy : null;
    }

    private FormationLayout ReadLayout(nint mission, string name, int required, int gridWidth)
    {
        var row = Ptr(mission + Poe2.Conquerors.SelectedMission);
        if (row == 0) return new(gridWidth);
        var columns = ReadInt(row + Poe2.Conquerors.MissionColumns);
        var power = ReadInt(row + Poe2.Conquerors.MissionRequiredPower);
        _reader.TryReadStruct<byte>(row + Poe2.Conquerors.MissionRequiresSiege, out var siege);
        var title = ReadUtf16Z(Ptr(row + Poe2.Conquerors.MissionName), 96);
        if (ReadInt(row + Poe2.Conquerors.MissionRows) != 2 || columns is < 2 or > 4 || siege > 1
            || (power != 0 && required != 0 && power != required) || (title.Length > 0 && title != name)) return new(gridWidth);
        return siege == 1 ? FormationLayout.ForSiege(columns, ReadUtf16Z(Ptr(row), 96)) : new(columns);
    }

    /// <summary>The army as front 0..3 and back 4..7, whatever the size of the battlefield.</summary>
    private Card[]? ReadFormation(nint grid, float winW, float winH)
    {
        if (!IsFormation(grid) || ReadCards(grid, winW, winH) is not { } cards) return null;
        if (cards.Length == 8) return cards;
        var army = Enumerable.Repeat(new Card(null, null), 8).ToArray();
        var width = cards.Length / 2;
        Array.Copy(cards, 0, army, 0, width);
        Array.Copy(cards, width, army, 4, width);
        return army;
    }

    private Card[]? ReadCards(nint grid, float winW, float winH)
    {
        if (grid == 0) return null;
        var slots = ElementChildren(grid, MaxReserves);
        var cards = new Card[slots.Count];
        for (var i = 0; i < cards.Length; i++)
        {
            Stack? stack = null;
            // An empty slot only has its placeholder.
            if (ElementChildren(slots[i], 16) is { Count: >= 2 } parts)
            {
                var row = Ptr(parts[0] + Poe2.Conquerors.PortraitTroop);
                var count = ReadInt(parts[0] + Poe2.Conquerors.PortraitCount);
                if (row != 0 && count > 0)
                {
                    if (count > 100_000 || ReadTroop(row) is not { } type) return null;
                    stack = new Stack(type, count);
                }
            }
            cards[i] = new Card(winW > 0 ? RectOf(slots[i], winW, winH) : null, stack);
        }
        return cards;
    }

    private Card[]? ReadReserves(nint scroll, float winW, float winH)
    {
        // The list and the scroll bar can trade places; only the list has troops in it.
        var empty = false;
        _reader.TryReadStruct<float>(scroll + Poe2.UiElement.SizeW, out var width);
        foreach (var child in ElementChildren(scroll, 16))
        {
            var slots = ElementChildren(child, MaxReserves);
            if (slots.Count == 0)
            {
                _reader.TryReadStruct<float>(child + Poe2.UiElement.SizeW, out var own);
                empty |= own > width / 2;
                continue;
            }
            if (ElementChildren(slots[0], 16).Count >= 2 && ReadCards(child, winW, winH) is { } cards && cards.All(c => c.Stack is not null)) return cards;
        }
        return empty ? [] : null;
    }

    private Troop? ReadTroop(nint row)
    {
        if (_troops.TryGetValue(row, out var known)) return known;
        var power = ReadInt(row + Poe2.Conquerors.TroopPower);
        var (id, name) = (ReadUtf16Z(Ptr(row), 96), ReadUtf16Z(Ptr(row + Poe2.Conquerors.TroopName), 96));
        var traits = new HashSet<string>(StringComparer.Ordinal);
        if (power is <= 0 or > 10_000 || id.Length == 0 || name.Length == 0 || !AddTraits(row + Poe2.Conquerors.TroopTags, traits)
            || !AddTraits(row + Poe2.Conquerors.TroopProperties, traits) || !AddTraits(row + Poe2.Conquerors.TroopResistances, traits)) return null;

        var troop = new Troop(id, name, power, traits);
        // The rating works without these, so a wrong unit must not hide the troop.
        var unit = Ptr(row + Poe2.Conquerors.TroopUnit);
        if (unit != 0 && ReadInt(unit + Poe2.Conquerors.UnitPower) == power
            && ReadInt(unit + Poe2.Conquerors.UnitLife) is > 0 and <= 100_000 and var life
            && ReadInt(unit + Poe2.Conquerors.UnitDamage) is > 0 and <= 10_000 and var damage)
        {
            troop = troop with { Life = life, Damage = damage };
            var monster = Ptr(unit + Poe2.Conquerors.UnitMonster);
            if (monster != 0 && ReadInt(monster + Poe2.Conquerors.MonsterAttackDuration) is >= 250 and <= 5000 and var ms)
                troop = troop with { AttackTimeMs = ms };
        }
        return _troops[row] = troop;
    }

    /// <summary>A list in a game table: its length, then a pointer to 16 bytes per linked row. A row starts with its name.</summary>
    private bool AddTraits(nint list, HashSet<string> traits)
    {
        if (!_reader.TryReadStruct<long>(list, out var count) || count is < 0 or > 32) return false;
        var first = Ptr(list + 8);
        if (count > 0 && first == 0) return false;
        for (var i = 0; i < count; i++)
        {
            var name = ReadUtf16Z(Ptr(Ptr(first + i * 16)), 96);
            if (name.Length == 0) return false;
            traits.Add(name);
        }
        return true;
    }

    private bool IsFormation(nint grid) => grid != 0 && ElementChildren(grid, 9).Count is 4 or 6 or 8;

    private bool ShownElement(nint element)
        => element != 0 && _reader.TryReadStruct<uint>(element + Poe2.UiElement.Flags, out var flags) && (flags & (1u << Poe2.UiElement.FlagVisibleBit)) != 0;

    private UiRect? RectOf(nint element, float winW, float winH)
        => TryUiElementRect(element, winW, winH, out var x, out var y, out var w, out var h) ? new UiRect(x, y, w, h) : null;

    private nint UiPath(nint element, params ReadOnlySpan<int> path)
    {
        foreach (var index in path) element = element == 0 ? 0 : ChildAt(element, index);
        return element;
    }

    private List<nint> ElementChildren(nint element, int max)
    {
        var result = new List<nint>();
        if (element == 0 || !_reader.TryReadStruct<StdVector>(element + Poe2.UiElement.Children, out var vec) || vec.First == 0) return result;
        var count = ((long)vec.Last - (long)vec.First) / 8;
        if (count <= 0 || count > max) return result;
        var raw = new byte[count * 8];
        if (_reader.TryReadBytes(vec.First, raw) != raw.Length) return result;
        for (var i = 0; i < count; i++) result.Add((nint)BitConverter.ToInt64(raw, i * 8));
        return result;
    }

    private int ReadInt(nint address) => _reader.TryReadStruct<int>(address, out var value) ? value : 0;

    /// <summary>Some labels only have the second copy of their text.</summary>
    private string LabelText(nint label)
        => label == 0 ? "" : UiElementText(label) is { Length: > 0 } text ? text : ReadStdWString(label + Poe2.Sekhema.ResourceText);

    private int LabelNumber(nint label)
        => int.TryParse(new string(LabelText(label).Where(char.IsAsciiDigit).ToArray()), out var n) ? n : 0;
}
