using POE2Radar.Core.Game;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>
/// Remembers where monsters were last seen. The server only sends monsters near the player, so one that is
/// left behind drops out of the game's memory although it still stands there.
/// </summary>
public sealed class MonsterMemory
{
    /// <summary>The game always lists living monsters this close (grid cells; it lists them up to about 140-150).</summary>
    public const float SureRange = 100f;

    /// <summary>How long a spot must be in range without its monster before it is forgotten, so one bad read does not count.</summary>
    public const double GoneAfter = 1.0;

    private sealed class Entry
    {
        public Poe2Live.EntityDot Dot;
        public double? MissingSince;
    }

    private readonly Dictionary<uint, Entry> _seen = new();
    private readonly HashSet<uint> _present = new();
    private readonly List<uint> _gone = new();
    private (nint Area, uint Hash) _area;

    /// <summary>Takes in what the game lists now and returns the living, hostile monsters it no longer lists.</summary>
    public List<Poe2Live.EntityDot> Update(
        nint area, uint areaHash, NumVec2 player, IReadOnlyList<Poe2Live.EntityDot> current, double seconds)
    {
        if (_area != (area, areaHash))
        {
            _seen.Clear();
            _area = (area, areaHash);
        }

        _present.Clear();
        foreach (var e in current)
        {
            if (e.Category != Poe2Live.EntityCategory.Monster) continue;
            _present.Add(e.Id);
            if (!e.IsAlive || e.IsFriendly) _seen.Remove(e.Id);
            else if (_seen.TryGetValue(e.Id, out var known)) (known.Dot, known.MissingSince) = (e, null);
            else _seen[e.Id] = new Entry { Dot = e };
        }

        var away = new List<Poe2Live.EntityDot>();
        _gone.Clear();
        foreach (var (id, entry) in _seen)
        {
            if (_present.Contains(id)) continue;
            if (NumVec2.Distance(entry.Dot.Grid, player) > SureRange)
            {
                entry.MissingSince = null;
                away.Add(entry.Dot);
            }
            else if (seconds - (entry.MissingSince ??= seconds) >= GoneAfter)
                _gone.Add(id);
        }
        foreach (var id in _gone) _seen.Remove(id);
        return away;
    }
}
