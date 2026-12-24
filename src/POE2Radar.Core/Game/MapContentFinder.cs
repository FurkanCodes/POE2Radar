using System.Reflection;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

/// <summary>What a map holds, known before it is found. Counts are 0 when there is none.</summary>
public readonly record struct MapContentSummary(
    int Breaches, int Strongholds, bool Abyss, bool Ritual, bool Runestones, bool Essence, bool Spirit, int Supplies = 0,
    bool Delirium = false, bool Incursion = false, bool Corrupted = false, bool PowerfulBoss = false)
{
    /// <summary>Something the content bar has an icon for.</summary>
    public bool Any => Breaches > 0 || Abyss || Ritual || Runestones || Essence || Spirit || Supplies > 0;
}

/// <summary>
/// Works out what one map holds and where its Breach and Abyss pits are before the game sends them: from the
/// map's own stats, its tiles and its decorations. Ported from the Radar plugin of MordWraith/Gamehelper
/// (GPL-3.0, commit 45aa181: MapContent.cs, AbyssScatter.cs, BreachTiles.cs).
/// </summary>
public sealed class MapContentFinder
{
    public const string BreachPath = "Metadata/MiscellaneousObjects/Brequel/BrequelInitiator";
    public const string StrongholdPath = "Metadata/MiscellaneousObjects/Brequel/BrequelStabiliser";
    public const string StrongholdWallPath = "Metadata/MiscellaneousObjects/Brequel/BrequelBlocker";
    public const string PitPath = "Metadata/MiscellaneousObjects/Abyss/AbyssFinalNodeBase";
    private const string EssencePath = "Metadata/MiscellaneousObjects/Monolith";
    private const string RunestonePath = "Metadata/MiscellaneousObjects/Expedition2/Expedition2Encounter";
    private const string SpiritPath = "Metadata/Monsters/TormentedSpirits/";
    private const string ScatterFolder = "Metadata/Terrain/Doodads/Leagues/AbyssNew/Scatter/";
    private const string CampFolder = "Metadata/Terrain/Doodads/Leagues/Expedition/Encampment/";
    private const string HallsFolder = "Metadata/Terrain/Islands/Tiles/HallsOfTheDead/halls_";
    private const string SinterRiftFolder = "Metadata/Terrain/Maps/SinterRift/";
    private const string PlainBlank = "Metadata/Terrain/Blank.tdt";

    private const float Tile = Poe2.Terrain.TileGridCells;
    private const float SamePlace = 24f;
    private const float StandingOnIt = 20f;
    private const uint FirstId = 0x3FE00000; // below the supplies ids

    private static readonly HashSet<string> BlankTiles = LoadTiles();
    private static readonly HashSet<string> ScatterModels = Enumerable.Range(1, 12)
        .Select(i => $"{ScatterFolder}scatter{i:00}.ao").Append(ScatterFolder + "DecalScatter01.ao")
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public enum Kind { Breach, Stronghold, AbyssPit }

    public sealed class Place
    {
        public required uint Id { get; init; }
        public Kind Kind { get; internal set; }
        public NumVec2 Grid { get; internal set; }
        /// <summary>The object itself was read at least once; until then the place is an estimate.</summary>
        public bool Seen { get; internal set; }
        /// <summary>The object itself was read in this pass.</summary>
        public bool Visible { get; internal set; }
        /// <summary>Finished, or the player stood there and nothing was left.</summary>
        public bool Done { get; internal set; }
        public string Path => Kind switch { Kind.Breach => BreachPath, Kind.Stronghold => StrongholdPath, _ => PitPath };
        public string GameIcon => Kind == Kind.AbyssPit ? "AbyssPitActive" : "Breach";
    }

    private readonly List<Place> _places = [];
    private readonly HashSet<uint> _seenIds = [];
    private readonly HashSet<NumVec2> _scatter = [], _walls = [], _camp = [];
    private NumVec2[] _breachCenters = [], _strongholdCenters = [];
    private uint _nextId = FirstId;
    private bool _scatterChanged, _wallsChanged, _campChanged;
    private bool _breach, _stronghold, _abyss, _ritual, _runestones, _essence, _spirit;
    private bool _delirium, _incursion, _corrupted, _powerfulBoss;
    private int _additionalBreaches;

    public IReadOnlyList<Place> Places => _places;
    public bool TilesRead { get; private set; }

    public MapContentSummary Summary
    {
        get
        {
            var strongholds = Math.Max(_stronghold ? 1 : 0, _places.Count(p => p is { Kind: Kind.Stronghold, Seen: true }));
            var breaches = Math.Max((_breach ? 1 : 0) + _additionalBreaches,
                strongholds + _places.Count(p => p is { Kind: Kind.Breach, Seen: true }));
            return new(breaches, strongholds, _abyss, _ritual, _runestones, _essence, _spirit,
                Delirium: _delirium, Incursion: _incursion, Corrupted: _corrupted, PowerfulBoss: _powerfulBoss);
        }
    }

    /// <summary>The area is loaded again: decorations are read anew, known and finished places stay.</summary>
    public void Restart()
    {
        _scatter.Clear(); _walls.Clear(); _camp.Clear(); _seenIds.Clear();
    }

    public void BeginPass()
    {
        foreach (var place in _places) place.Visible = false;
    }

    // ── what the map holds ──────────────────────────────────────────────────

    public void ObserveStats(IEnumerable<StatArrayStruct> stats)
    {
        bool essence = false, noEssence = false, spirit = false, noSpirit = false;
        foreach (var (id, value) in stats.Select(s => (s.Key, s.Value)))
        {
            if (value <= 0) continue;
            if (id == Poe2.GameStatIds.MapAdditionalBreaches) { if (value <= 100) _additionalBreaches = value; }
            else if (id == Poe2.GameStatIds.MapBreachStronghold) _stronghold = _breach = true;
            else if (id == Poe2.GameStatIds.MapContainsBreach || id == Poe2.GameStatIds.MapNodeHasBreach) _breach = true;
            else if (id == Poe2.GameStatIds.MapSpawnAbysses || id == Poe2.GameStatIds.MapExtraAbysses
                     || id == Poe2.GameStatIds.MapNodeHasAbyss) _abyss = true;
            else if (id == Poe2.GameStatIds.MapContainsRituals || id == Poe2.GameStatIds.MapNodeHasRitual) _ritual = true;
            else if (id == Poe2.GameStatIds.MapSpawnRunestones) _runestones = true;
            else if (id == Poe2.GameStatIds.MapExtraEssences) essence = true;
            else if (id == Poe2.GameStatIds.MapNoEssences) noEssence = true;
            else if (id == Poe2.GameStatIds.MapExtraSpirits || id == Poe2.GameStatIds.MapHiddenExtraSpirits) spirit = true;
            else if (id == Poe2.GameStatIds.MapNoSpirits) noSpirit = true;
            else if (id == Poe2.GameStatIds.MapNodeHasDelirium || id == Poe2.GameStatIds.MapHasGrandMirror) _delirium = true;
            else if (id == Poe2.GameStatIds.MapNodeHasIncursion) _incursion = true;
            else if (id == Poe2.GameStatIds.MapIsCorrupted) _corrupted = true;
            else if (id == Poe2.GameStatIds.MapHasPowerfulBoss) _powerfulBoss = true;
        }
        _essence |= essence && !noEssence;
        _spirit |= spirit && !noSpirit;
    }

    /// <summary>Notes what an entity says about the map. Each entity counts once.</summary>
    public void ObserveEntity(uint id, string metadata)
    {
        if (metadata.Length == 0 || !_seenIds.Add(id)) return;
        var path = metadata.Split('@')[0];
        if (path == EssencePath) _essence = true;
        else if (path.StartsWith(RunestonePath, StringComparison.Ordinal)) _runestones = true;
        else if (path.Contains("/Leagues/Ritual/", StringComparison.Ordinal)) _ritual = true;
        else if (path.StartsWith(SpiritPath, StringComparison.Ordinal)) _spirit = true;
        else if (path.StartsWith(PitPath, StringComparison.Ordinal)) _abyss = true;
    }

    public static Kind? KindOf(string metadata)
        => metadata.StartsWith(BreachPath, StringComparison.Ordinal) ? Kind.Breach
            : metadata.StartsWith(StrongholdPath, StringComparison.Ordinal) ? Kind.Stronghold
            : metadata.StartsWith(PitPath, StringComparison.Ordinal) ? Kind.AbyssPit : null;

    /// <summary>Record a Breach or pit that is in memory now. Returns the place it belongs to.</summary>
    public Place See(Kind kind, NumVec2 grid, bool done)
    {
        if (kind == Kind.AbyssPit) _abyss = true; else _breach = true;
        if (kind == Kind.Stronghold) _stronghold = true;
        var place = _places.FirstOrDefault(p => IsBreach(p.Kind) == IsBreach(kind)
            && NumVec2.DistanceSquared(p.Grid, grid) <= SamePlace * SamePlace) ?? Add(kind, grid);
        (place.Kind, place.Grid, place.Seen, place.Visible) = (kind, grid, true, true);
        place.Done = done;
        return place;
    }

    public void AddDecoration(string model, NumVec2 grid)
    {
        if (ScatterModels.Contains(model)) _scatterChanged |= _scatter.Add(grid);
        else if (model.StartsWith(CampFolder, StringComparison.OrdinalIgnoreCase)) _campChanged |= _camp.Add(grid);
    }

    public void AddStrongholdWall(NumVec2 grid) => _wallsChanged |= _walls.Add(grid);

    public void ReadTiles(IEnumerable<(string Path, NumVec2 Corner)> tiles)
    {
        var byPath = tiles.GroupBy(t => t.Path, t => t.Corner, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToHashSet(), StringComparer.OrdinalIgnoreCase);
        if (byPath.Count == 0) return;
        TilesRead = true;
        _breachCenters = FindBreachCenters(byPath);
        _campChanged = true;
    }

    /// <summary>Bring the estimates up to date. Call after a pass that read every decoration there is.</summary>
    public void UpdateEstimates(Poe2Live.TerrainData? terrain)
    {
        if (_wallsChanged) { _wallsChanged = false; _strongholdCenters = FindStronghold(_walls); }
        if (_campChanged)
        {
            _campChanged = false;
            // Expedition camps are built on the same kind of tiles as a Breach.
            if (_breachCenters.Length > 1)
                _breachCenters = _breachCenters.Where(c => _camp.All(p => NumVec2.DistanceSquared(c, p) >= Tile * Tile)).ToArray();
        }

        var centers = _stronghold ? _strongholdCenters : _breachCenters;
        var known = _places.Any(p => p.Seen && p.Kind == (_stronghold ? Kind.Stronghold : Kind.Breach));
        // Several candidates mean that nobody knows which one it is.
        KeepEstimates(p => IsBreach(p.Kind), _stronghold ? Kind.Stronghold : Kind.Breach,
            _breach && !known && centers.Length == 1 ? centers : []);

        if (!_scatterChanged || terrain is null) return;
        _scatterChanged = false;
        var pits = FindPits(_scatter, (x, y) =>
            x >= 0 && y >= 0 && x < terrain.Width && y < terrain.Height && terrain.Walkable[y * terrain.Width + x] != 0);
        _abyss |= pits.Count > 0;
        KeepEstimates(p => p.Kind == Kind.AbyssPit, Kind.AbyssPit, pits);
    }

    /// <summary>A place under the player's feet that has nothing to show was finished, or was never there.</summary>
    public void PlayerAt(NumVec2 player)
    {
        foreach (var place in _places)
            if (!place.Visible && NumVec2.DistanceSquared(place.Grid, player) <= StandingOnIt * StandingOnIt) place.Done = true;
    }

    private void KeepEstimates(Func<Place, bool> group, Kind kind, IReadOnlyCollection<NumVec2> found)
    {
        _places.RemoveAll(p => group(p) && !p.Seen && !p.Done && !found.Any(f => Near(p.Grid, f, 1f)));
        foreach (var grid in found)
            if (!_places.Any(p => group(p) && Near(p.Grid, grid, SamePlace))) Add(kind, grid);
    }

    private Place Add(Kind kind, NumVec2 grid)
    {
        var place = new Place { Id = _nextId++, Kind = kind, Grid = grid };
        _places.Add(place);
        return place;
    }

    private static bool IsBreach(Kind kind) => kind != Kind.AbyssPit;
    private static bool Near(NumVec2 a, NumVec2 b, float distance) => NumVec2.DistanceSquared(a, b) <= distance * distance;

    // ── where a Breach is: a free 3x3 block of tiles kept empty for it ───────

    internal static NumVec2[] FindBreachCenters(IReadOnlyDictionary<string, HashSet<NumVec2>> tiles)
    {
        var right = NumVec2.UnitX * Tile;
        var down = NumVec2.UnitY * Tile;
        var blocks = new HashSet<NumVec2>();
        var halls = false;
        var sinterRift = false;
        foreach (var (path, corners) in tiles)
        {
            sinterRift |= path.StartsWith(SinterRiftFolder, StringComparison.OrdinalIgnoreCase);
            if (!BlankTiles.Contains(path)) continue;
            halls |= path.Equals(HallsFolder + "forced_blank.tdt", StringComparison.OrdinalIgnoreCase);
            blocks.UnionWith(corners);
        }
        var hallBlanks = halls ? tiles.GetValueOrDefault(HallsFolder + "blank.tdt") : null;

        var found = blocks.Where(c => Block(blocks, c)
            && !Touches(c, right, down) && !Touches(c, down, right)
            && (!halls || Flanked(c, right, down) || Flanked(c, down, right))).ToArray();
        if (sinterRift && found.Length > 1 && tiles.TryGetValue(PlainBlank, out var fill))
        {
            var alone = found.Where(c => !Block(fill, c + 3 * right) && !Block(fill, c - 3 * right)
                && !Block(fill, c + 3 * down) && !Block(fill, c - 3 * down)).ToArray();
            if (alone.Length == 1) found = alone;
        }
        return found.Select(c => c + new NumVec2(Tile / 2f)).ToArray();

        bool Block(HashSet<NumVec2> set, NumVec2 c) => Line(set, c - down, right) && Line(set, c, right) && Line(set, c + down, right);
        static bool Line(HashSet<NumVec2> set, NumVec2 middle, NumVec2 axis)
            => set.Contains(middle) && set.Contains(middle - axis) && set.Contains(middle + axis);
        bool Flanked(NumVec2 c, NumVec2 axis, NumVec2 normal)
            => hallBlanks is not null && Line(hallBlanks, c - 2 * normal, axis) && Line(hallBlanks, c + 2 * normal, axis);
        bool Touches(NumVec2 c, NumVec2 axis, NumVec2 normal)
        {
            for (var i = -1; i <= 1; i++)
                if (blocks.Contains(c + i * axis - 2 * normal) || blocks.Contains(c + i * axis + 2 * normal)) return true;
            return false;
        }
    }

    /// <summary>A Breach stronghold is the tile center with walls all around it, 40 cells away.</summary>
    internal static NumVec2[] FindStronghold(IEnumerable<NumVec2> walls)
    {
        var votes = new Dictionary<NumVec2, (int Count, int Sectors)>();
        foreach (var wall in walls)
        {
            if (wall.X <= 0 || wall.Y <= 0) continue;
            var origin = new NumVec2(MathF.Floor(wall.X / Tile) + 0.5f, MathF.Floor(wall.Y / Tile) + 0.5f);
            for (var y = -2; y <= 2; y++)
                for (var x = -2; x <= 2; x++)
                {
                    var center = (origin + new NumVec2(x, y)) * Tile;
                    var delta = wall - center;
                    if (delta.LengthSquared() is < 38 * 38 or > 42 * 42) continue;
                    var sector = (int)MathF.Floor(MathF.Atan2(delta.Y, delta.X) * 4 / MathF.PI) & 7;
                    var vote = votes.GetValueOrDefault(center);
                    votes[center] = (vote.Count + 1, vote.Sectors | (1 << sector));
                }
        }
        var found = votes.Where(v => v.Value is { Count: >= 12, Sectors: 0xFF }).Select(v => v.Key).ToArray();
        return found.Length == 1 ? found : [];
    }

    // ── where Abyss pits are: a ring of rubble around an empty middle ────────

    internal static List<NumVec2> FindPits(IEnumerable<NumVec2> scatter, Func<int, int, bool> walkable)
    {
        const float step = Tile / 2f; // pits lie on half tiles
        const float inner = 33f, outer = 43f;
        var rings = new Dictionary<NumVec2, List<NumVec2>>();
        var blocked = new HashSet<NumVec2>();
        foreach (var point in scatter)
        {
            var origin = NumVec2.Round(point / step);
            for (var y = -4; y <= 4; y++)
                for (var x = -4; x <= 4; x++)
                {
                    var center = (origin + new NumVec2(x, y)) * step;
                    var distance = NumVec2.DistanceSquared(point, center);
                    if (distance < inner * inner) blocked.Add(center);
                    else if (distance <= outer * outer)
                        (rings.TryGetValue(center, out var ring) ? ring : rings[center] = []).Add(NumVec2.Normalize(point - center));
                }
        }

        var found = new List<NumVec2>();
        foreach (var (center, ring) in rings.OrderByDescending(r => r.Value.Count).ThenBy(r => r.Key.X).ThenBy(r => r.Key.Y))
            if (ring.Count >= 4 && center is { X: > 0, Y: > 0 } && !blocked.Contains(center)
                && walkable((int)center.X, (int)center.Y) && !found.Any(f => Near(f, center, inner)) && Surrounds(ring))
                found.Add(center);
        return found;
    }

    /// <summary>Three pieces at least 45° apart. Rubble along a crack, or on one side only, is no ring.</summary>
    private static bool Surrounds(List<NumVec2> directions)
    {
        const float maxDot = 0.707107f;
        for (var i = 0; i < directions.Count; i++)
            for (var j = 0; j < i; j++)
            {
                if (NumVec2.Dot(directions[i], directions[j]) > maxDot) continue;
                for (var k = 0; k < j; k++)
                    if (NumVec2.Dot(directions[i], directions[k]) <= maxDot && NumVec2.Dot(directions[j], directions[k]) <= maxDot)
                        return true;
            }
        return false;
    }

    private static HashSet<string> LoadTiles()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("POE2Radar.BreachTiles.txt")
            ?? throw new InvalidOperationException("BreachTiles.txt is missing from the build.");
        using var reader = new StreamReader(stream);
        var tiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
            if (line.Length > 0 && line[0] != '#') tiles.Add(line);
        return tiles;
    }
}
