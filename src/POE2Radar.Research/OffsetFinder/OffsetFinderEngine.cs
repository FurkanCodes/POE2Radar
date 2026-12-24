using System.Text.RegularExpressions;
using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research.OffsetFinder;

internal enum FindState
{
    /// <summary>Exactly one place in memory matched the field's signature.</summary>
    Found,
    /// <summary>Several matched and a fixed rule picked one, or it moved along with a found neighbour.</summary>
    Likely,
    /// <summary>Only there while something is open or nearby; the evidence says what.</summary>
    NeedsScene,
    NotFound,
}

internal sealed record FoundOffset(string Name, int BuiltIn, int Value, FindState State, string Evidence)
{
    public bool Usable => State is FindState.Found or FindState.Likely;
    public bool Changed => Usable && Value != BuiltIn;
}

internal sealed record FindReport(string GameBuild, long SlotRva, IReadOnlyList<FoundOffset> Offsets, string? Error)
{
    /// <summary>Without these the overlay cannot attach or draw, so a result missing one is not saved.</summary>
    public static readonly string[] Required =
    [
        "InGameState.AreaInstanceData", "AreaInstance.LocalPlayer", "AreaInstance.AwakeEntities",
        "AreaInstance.TerrainMetadata", "Render.CurrentWorldPosition", "InGameState.KeyboardUiRootStructPtr",
        "UiElement.Flags", "ImportantUi.MapParentPtr", "MapUiElement.Zoom",
    ];

    public bool CanSave => Error is null && GameBuild.Length > 0 && SlotRva > 0
        && Required.All(n => Offsets.Any(o => o.Name == n && o.Usable));

    /// <summary>Rows of the stats table by name, for the ritual modifier list.</summary>
    public IReadOnlyDictionary<string, int> StatRows { get; init; } = new Dictionary<string, int>();

    /// <summary>
    /// Every offset, so the file is complete: the found ones, and the built-in value for the rest, which are listed as
    /// unchecked. On a game build this version was made for, only a certain hit may replace the built-in value.
    /// </summary>
    public OffsetOverrides.OffsetFile ToFile()
    {
        var madeForThisBuild = GameBuild == Poe2.ValidatedGameBuild;
        bool Trusted(FoundOffset o) => o.Usable && !(madeForThisBuild && o.Changed && o.State == FindState.Likely);
        return new(GameBuild, SlotRva, Offsets.ToDictionary(o => o.Name, o => Trusted(o) ? o.Value : o.BuiltIn))
        {
            Table = OffsetOverrides.TableId,
            Unchecked = [.. Offsets.Where(o => !Trusted(o)).Select(o => o.Name)],
            StatRows = new(StatRows),
        };
    }
}

/// <summary>
/// Finds the overridable <see cref="Poe2"/> offsets in the running game by what the data looks like, not by
/// where it used to be. Read-only. Works outward: GameState → area → player → UI → Atlas, and each
/// step uses the offsets found before it.
/// </summary>
internal sealed partial class OffsetFinderEngine(ProcessHandle process, MemoryReader reader, Action<string>? progress = null, bool skipPattern = false)
{
    private static readonly Regex AreaCode = new("^[A-Za-z][A-Za-z0-9_]{2,63}$", RegexOptions.Compiled);
    private const int AreaRowLevel = 0x26; // WorldAreas row: monster level

    private readonly Dictionary<string, FoundOffset> _found = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, int> _builtIn = new Dictionary<string, int>();
    private nint _slot, _inGameState, _area, _player;

    /// <summary>Scan with the live offset table; the table is put back afterwards.</summary>
    public FindReport Run(IReadOnlyDictionary<string, int> builtIn)
    {
        var before = OffsetOverrides.Snapshot();
        _builtIn = builtIn;
        _found.Clear();
        _statRows.Clear();
        string? error = null;
        try
        {
            progress?.Invoke("Finding the game state and your character…");
            if (!FindChain())
                error = "Could not find your character. Load into a zone or hideout (not login or character select) and scan again.";
            else
            {
                progress?.Invoke("Finding area, entities and terrain…");
                FindArea();
                progress?.Invoke("Finding player stats and position…");
                FindPlayer();
                FindCamera();
                progress?.Invoke("Finding the game UI and map…");
                var root = FindUi();
                progress?.Invoke("Finding items, stats and the helpers' data…");
                FindHelpers(root);
                progress?.Invoke("Checking the Atlas…");
                FindAtlas(root);
            }
        }
        finally
        {
            OffsetOverrides.Restore(before);
        }

        var all = OffsetOverrides.Names.Order(StringComparer.Ordinal)
            .Select(n => _found.TryGetValue(n, out var f) ? f : new FoundOffset(n, _builtIn[n], _builtIn[n], FindState.NotFound, "no match"))
            .ToList();
        return new(OffsetOverrides.ReadGameBuild(process, reader), _slot == 0 ? 0 : _slot - process.MainModuleBase, all, error) { StatRows = _statRows };
    }

    // ── steps ───────────────────────────────────────────────────────────────

    private bool FindChain()
    {
        foreach (var slot in SlotCandidates())
        {
            var gameState = Ptr(slot);
            if (gameState == 0) continue;
            var states = new List<nint> { Ptr(Ptr(gameState + Poe2.GameState.CurrentStatePtr)) };
            for (var i = 0; i < Poe2.GameState.StateSlotCount; i++)
                states.Add(Ptr(gameState + Poe2.GameState.States + i * Poe2.GameState.StateSlotStride));

            foreach (var state in states.Where(s => s != 0).Distinct())
            {
                foreach (var (areaOffset, area) in Pointers(state, 0x100, 0x800))
                {
                    if (AreaInfoOffsets(area).Count == 0) continue;
                    var players = Pointers(area, 0x300, 0xC00)
                        .Where(p => Metadata(p.Value).StartsWith("Metadata/Characters/", StringComparison.Ordinal)
                            && Components(p.Value).ContainsKey("Player"))
                        .ToList();
                    // PlayerInfo is {ServerData*, …, LocalPlayer @ +0x20}; other copies of the pointer lack the first field.
                    var local = players.FirstOrDefault(p => FindLeague(Ptr(area + p.Offset - 0x20)).Count > 0);
                    if (local.Value == 0) continue;

                    (_slot, _inGameState, _area, _player) = (slot, state, area, local.Value);
                    Set("InGameState.AreaInstanceData", [areaOffset], "object holding the area info and your character");
                    Set("AreaInstance.LocalPlayer", [local.Offset], "your character entity, next to the server data");
                    Set("AreaInstance.ServerDataPtr", [local.Offset - 0x20], "start of the player info block");
                    Set("ServerData.League", FindLeague(Ptr(area + local.Offset - 0x20)), "league name text");
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>The known code pattern first, then any module global that looks like the GameState object.</summary>
    private IEnumerable<nint> SlotCandidates()
    {
        var seen = new HashSet<nint>();
        foreach (var pattern in skipPattern ? [] : AobPatterns.GameStateRefs)
            foreach (var slot in AobScanner.ScanForResolvedAddresses(process, reader, pattern))
                if (seen.Add(slot)) yield return slot;

        progress?.Invoke("The code pattern no longer matches; searching the game's globals…");
        foreach (var (address, bytes) in AobScanner.ReadDataSections(process, reader))
            for (var i = 0; i + 8 <= bytes.Length; i += 8)
            {
                var p = (nint)BitConverter.ToInt64(bytes, i);
                if (!IsHeap(p) || seen.Contains(address + i)) continue;
                if (LooksLikeGameState(p) && seen.Add(address + i)) yield return address + i;
            }
    }

    /// <summary>
    /// A game object holding its states as shared pointers: {object, control block}, where the object sits
    /// 0x10 after its control block.
    /// </summary>
    private bool LooksLikeGameState(nint p)
    {
        var vtable = Ptr(p);
        if (vtable < process.MainModuleBase || vtable >= process.MainModuleBase + process.MainModuleSize) return false;
        var start = Poe2.GameState.States;
        var block = Block(p + start, Poe2.GameState.StateSlotCount * Poe2.GameState.StateSlotStride + 8);
        var shared = 0;
        for (var i = 0; i + 16 <= block.Length; i += 8)
            if (IsHeap((nint)At<long>(block, i)) && At<long>(block, i) == At<long>(block, i + 8) + 0x10) shared++;
        return shared >= Poe2.GameState.StateSlotCount / 2;
    }

    private void FindArea()
    {
        var info = AreaInfoOffsets(_area);
        Set("AreaInstance.AreaInfoPtr", info, "row with the area code and name");

        var maps = Scan(0x300, 0x1400, 8, o => IsEntityMap(_area + o));
        Set("AreaInstance.AwakeEntities", maps.Take(1), $"entity list ({(maps.Count > 0 ? Int(_area + maps[0] + 8) : 0)} entities)");
        // The sleeping list is the next member and can be empty, so it is placed from the awake one.
        if (maps.Count > 0) Set("AreaInstance.SleepingEntities", [maps[0] + 0x10], "list right after the awake entities", maps.Contains(maps[0] + 0x10));

        var terrain = Scan(0x300, 0x1800, 8, o => IsTerrain(_area + o));
        Set("AreaInstance.TerrainMetadata", terrain, "walkable grid whose size matches the tile count");

        if (info.Count > 0)
        {
            var level = Int(Ptr(_area + info[0]) + AreaRowLevel);
            // A waystone raises the level of a map above the one in the table, so only other areas can be compared.
            if (level is >= 1 and <= 100 && !Text(Ptr(Ptr(_area + info[0]))).StartsWith("Map", StringComparison.Ordinal))
                Set("AreaInstance.CurrentAreaLevel", Scan(info[0], info[0] + 0x100, 4, o => Int(_area + o) == level), $"area level {level}");
            Needs("scan in your hideout or a town", "AreaInstance.CurrentAreaLevel");
            Derive("AreaInstance.CurrentAreaHash", "AreaInstance.AreaInfoPtr");
            Derive("AreaInstance.MapStats", "AreaInstance.AreaInfoPtr");
            Derive("AreaInstance.AreaStats", "AreaInstance.AreaInfoPtr");
        }
    }

    private void FindPlayer()
    {
        var components = Components(_player);
        if (components.TryGetValue("Life", out var life))
        {
            // Every VitalStruct holds a pointer back to its Life component at +0x08.
            var vitals = Scan(0x20, 0x600, 8, o => Ptr(life + o + 8) == life);
            if (vitals.Count >= 3 && Int(life + vitals[0] + Poe2.Vital.Max) > 0)
            {
                Set("Life.Health", [vitals[0]], $"1st vital block, max {Int(life + vitals[0] + Poe2.Vital.Max)}");
                Set("Life.Mana", [vitals[1]], $"2nd vital block, max {Int(life + vitals[1] + Poe2.Vital.Max)}");
                Set("Life.EnergyShield", [vitals[2]], $"3rd vital block, max {Int(life + vitals[2] + Poe2.Vital.Max)}");
            }
        }

        if (components.TryGetValue("Render", out var render) && new Poe2Live(reader, _slot).Terrain(_area) is { } terrain)
        {
            var position = Scan(0x40, 0x300, 4, o =>
            {
                var x = (int)(Float(render + o) / Poe2.WorldToGridRatio);
                var y = (int)(Float(render + o + 4) / Poe2.WorldToGridRatio);
                return x > 5 && y > 5 && x < terrain.Width && y < terrain.Height
                    && terrain.Walkable[y * terrain.Width + x] != 0 && float.IsFinite(Float(render + o + 8));
            });
            Set("Render.CurrentWorldPosition", position, "position that lands on walkable ground");
            if (position.Count > 0)
            {
                // Must equal the terrain's height below you. The height where you appeared can match too, so
                // the known distance wins, then the later one.
                var usual = position[0] + _builtIn["Render.TerrainHeight"] - _builtIn["Render.CurrentWorldPosition"];
                var at = new System.Numerics.Vector2(Float(render + position[0]), Float(render + position[0] + 4)) / Poe2.WorldToGridRatio;
                if (terrain.Heights?.At(at) is { } ground)
                    Set("Render.TerrainHeight", Scan(position[0] + 0x10, position[0] + 0xC0, 4, o => Math.Abs(Float(render + o) - ground) < 8f)
                            .OrderByDescending(o => o == usual).ThenByDescending(o => o),
                        "ground height below you", certain: Math.Abs(ground) > 8f);
            }
        }

        if (components.TryGetValue("Player", out var player))
        {
            var names = Scan(0x80, 0x400, 8, o => WideString(player + o) is { Length: >= 2 and <= 40 });
            Set("PlayerComponent.Name", names, "character name text");
            if (names.Count > 0)
                Set("PlayerComponent.Level", Scan(names[0] + 0x20, names[0] + 0xA0, 4, o =>
                    (uint)Int(player + o) is var v && (v & 0xFFFFFF00) == 0x01000000 && (v & 0xFF) is >= 1 and <= 100),
                    "level byte; compare with your character", certain: false);
        }
    }

    private void FindCamera()
    {
        if (!Components(_player).TryGetValue("Render", out var render) || !IsUsable("Render.CurrentWorldPosition")) return;
        var at = render + Poe2.Render.CurrentWorldPosition;
        var (x, y, z) = (Float(at), Float(at + 4), Float(at + 8));
        var hits = new List<(int Camera, int Matrix)>();
        foreach (var (offset, camera) in Pointers(_inGameState, 0x200, 0x800))
        {
            var block = Block(camera, 0x700);
            for (var m = 0; m + 64 <= block.Length; m += 4)
                if (IsCameraMatrix(block, m, x, y, z)) hits.Add((offset, m));
        }
        if (hits.Count == 0) return;
        Set("InGameState.Camera", hits.Select(h => h.Camera).Distinct(), "matrix that puts your character mid-screen");
        // A second copy of the matrix follows the first.
        Set("Camera.WorldToScreenMatrix", [hits.Where(h => h.Camera == hits[0].Camera).Min(h => h.Matrix)], "first matrix in the camera");
        Derive("Camera.Zoom", "Camera.WorldToScreenMatrix");
    }

    private nint FindUi()
    {
        foreach (var (offset, manager) in Pointers(_inGameState, 0x200, 0x800))
        {
            if (!IsElement(manager) || ChildCount(manager) < 8) continue;
            var parents = Pointers(manager, 0x300, 0x1000).Where(p => DefaultShiftOffsets(Ptr(p.Value + Poe2.MapParent.LargeMapPtr)).Count > 0
                && IsElement(Ptr(p.Value + Poe2.MapParent.MiniMapPtr))).ToList();
            if (parents.Count == 0) continue;

            Set("InGameState.KeyboardUiRootStructPtr", [offset], $"UI root with {ChildCount(manager)} panels and the map");
            if (IsElement(Ptr(_inGameState + offset + 8)))
                Set("InGameState.GamepadUiRootStructPtr", [offset + 8], "UI element right after the keyboard root", certain: false);
            Set("ImportantUi.MapParentPtr", parents.Select(p => p.Offset), "holder of the large map and minimap");

            var map = Ptr(parents[0].Value + Poe2.MapParent.LargeMapPtr);
            var shift = DefaultShiftOffsets(map);
            Set("MapUiElement.DefaultShift", shift, "map default shift (0, -20)");
            Set("MapUiElement.Shift", [shift[0] - 8], "pair right before the default shift", shift.Count == 1);
            // Two zooms, each stored twice in a row; the second one is what the game draws the map with.
            // The known distance wins when it fits.
            var usual = shift[0] + _builtIn["MapUiElement.Zoom"] - _builtIn["MapUiElement.DefaultShift"];
            Set("MapUiElement.Zoom", Scan(shift[0] + 0x20, shift[0] + 0x60, 4, o => Float(map + o) is >= 0.2f and <= 3f && Float(map + o) == Float(map + o + 4))
                .OrderByDescending(o => o == usual).ThenByDescending(o => o), "map zoom, stored twice in a row", certain: false);
            FindElementFields(manager);
            return manager;
        }
        return 0;
    }

    private void FindElementFields(nint root)
    {
        var sample = new List<(byte[] Bytes, nint Parent)>();
        var queue = new Queue<nint>([root]);
        var seen = new HashSet<nint>();
        while (queue.Count > 0 && sample.Count < 1500)
        {
            var parent = queue.Dequeue();
            if (!seen.Add(parent)) continue;
            foreach (var child in Children(parent, 150))
            {
                if (!IsElement(child) || Block(child, 0x300) is not { Length: > 0 } bytes) continue;
                sample.Add((bytes, parent));
                queue.Enqueue(child);
            }
        }
        if (sample.Count < 100) return;

        double Share(Func<byte[], bool> test) => sample.Count(s => test(s.Bytes)) / (double)sample.Count;

        Set("UiElement.Parent", Scan(0x20, 0x2F8, 8, o => sample.Count(s => At<long>(s.Bytes, o) == s.Parent) > sample.Count * 0.95), "points back to the parent");
        Set("UiElement.Flags", Scan(0x80, 0x2FC, 4, o => Share(b => (At<uint>(b, o) & 0xFFF00000) == 0x00500000) > 0.6), "UI flag bits");
        // The design canvas is always 1600 high, and full-screen panels repeat it.
        var size = Scan(0x80, 0x2F8, 4, o => Share(b => At<float>(b, o) >= 1600f && At<float>(b, o) < 8000f && At<float>(b, o + 4) == 1600f) > 0.01);
        Set("UiElement.SizeW", size, "full-screen panels are 1600 high");
        if (size.Count > 0) Set("UiElement.SizeH", [size[0] + 4], "right after the width", size.Count == 1);

        var scale = Scan(0x80, 0x2FC, 4, o => Share(b => At<float>(b, o) is > 0.05f and < 8f) > 0.98 && Share(b => At<float>(b, o) == 1f) > 0.4);
        Set("UiElement.LocalScaleMul", scale, "scale, 1.0 on most elements");

        var position = Scan(0x80, 0x2F8, 4, o => (size.Count == 0 || Math.Abs(o - size[0]) > 4)
            && Share(b => IsCoordinate(At<float>(b, o)) && IsCoordinate(At<float>(b, o + 4))) > 0.97
            && Share(b => Math.Abs(At<float>(b, o)) > 1 && Math.Abs(At<float>(b, o + 4)) > 1) > 0.15);
        Set("UiElement.RelativePos", position, "varied x/y pairs");
        if (position.Count > 0) Set("UiElement.ScrollOffset", [position[0] + 8], "pair right after the position", certain: false);
    }

    private void FindAtlas(nint root)
    {
        string[] fields = [.. OffsetOverrides.Names.Where(n => n.StartsWith("Atlas", StringComparison.Ordinal))];
        fields = [.. fields, "UiRootStruct.WorldMapPanelPtr", "UiRootStruct.WorldMapPagesChild", "UiRootStruct.WorldMapAtlasPage"];
        FindAtlasPage(root);
        FindConquerors(root);
        if (root == 0 || !AtlasPanelLocator.IsAtlasOpen(reader, _inGameState)
            || !AtlasPanelLocator.TryResolveNodeList(reader, _inGameState, out var canvas, out _))
        {
            Needs("open the Atlas map", fields);
            return;
        }

        // The page holds more pieces of fog than map nodes; only the nodes each have a cell of their own.
        List<nint> nodes = [];
        List<(nint Node, byte[] Bytes)> sample = [];
        List<int> grid = [];
        foreach (var kind in Children(canvas, 20000).Where(IsElement).GroupBy(Ptr).OrderByDescending(g => g.Count()))
        {
            if (kind.Count() < 50 || grid.Count > 0) break;
            nodes = kind.ToList();
            sample = nodes.Take(600).Select(n => (Node: n, Bytes: Block(n, 0x480))).Where(n => n.Bytes.Length > 0).ToList();
            grid = Scan(0x280, 0x470, 4, o =>
            {
                var cells = new HashSet<(int, int)>();
                var distinctX = new HashSet<int>();
                foreach (var n in sample)
                {
                    var (x, y) = (At<int>(n.Bytes, o), At<int>(n.Bytes, o + 4));
                    if (Math.Abs(x) > 1000 || Math.Abs(y) > 1000) return false;
                    cells.Add((x, y));
                    distinctX.Add(x);
                }
                return cells.Count > sample.Count * 0.98 && distinctX.Count > 10;
            });
        }
        if (nodes.Count == 0)
        {
            Needs("open the Atlas map", fields);
            return;
        }
        Set("AtlasNode.GridPos", grid, $"unique grid cell on each of {nodes.Count} nodes");
        if (grid.Count == 0) return;

        Set("AtlasNode.MapNodeId", Scan(0x280, 0x470, 8, o => sample.Count(n => MapCode((nint)At<long>(n.Bytes, o)).Length > 0) > sample.Count * 0.95).Take(1), "map code on each node");
        foreach (var f in new[] { "Content", "State", "Biome", "Flags", "Completion" })
            Derive($"AtlasNode.{f}", "AtlasNode.GridPos");
        if (sample.Any(n => n.Bytes[Poe2.AtlasNode.Biome] > 40)) _found.Remove("AtlasNode.Biome");

        // The node's data block is inside the node itself, so its fields sit a fixed distance back.
        var data = Ptr(Ptr(sample[0].Node + Poe2.AtlasNode.DataStorage) + Poe2.AtlasNode.DataModel);
        var inside = (long)data - sample[0].Node;
        if (inside is > 0 and < 0x200)
        {
            Set("AtlasNode.DataMapId", [Poe2.AtlasNode.MapNodeId - (int)inside], "map code inside the node data",
                sample.Count(n => MapCode(Ptr(n.Node + Poe2.AtlasNode.MapNodeId)).Length > 0) > 0);
            if (IsUsable("AtlasNode.Biome"))
            {
                Set("AtlasNode.DataBiome", [Poe2.AtlasNode.Biome - (int)inside], "biome inside the node data", certain: false);
                Set("AtlasNode.DataStatus", [Poe2.AtlasNode.Flags - (int)inside], "status inside the node data", certain: false);
            }
        }

        var cells = nodes.Select(n => (Int(n + Poe2.AtlasNode.GridPos), Int(n + Poe2.AtlasNode.GridPos + 4))).ToHashSet();
        Set("AtlasGraph.ConnectionsVec", Scan(0x300, 0x900, 8, o => IsEdgeList(canvas + o, cells)), "list of links between nodes");
        if (!IsUsable("AtlasGraph.ConnectionsVec")) return;
        foreach (var f in fields.Where(f => f.StartsWith("AtlasGraph.RitualPanel", StringComparison.Ordinal) || f.StartsWith("AtlasGraph.RitualCandTable", StringComparison.Ordinal)))
            Derive(f, "AtlasGraph.ConnectionsVec");

        // The atlas stats are in other objects, so their offsets move on their own.
        foreach (var (rootOffset, value) in Pointers(canvas, 0x280, 0x400))
        {
            var stats = Ptr(value + Poe2.AtlasGraph.RitualStatsRootNext);
            var holders = stats == 0 ? [] : Pointers(stats, 0x3000, 0x5000).Where(p => IsStatList(p.Value + Poe2.AtlasGraph.RitualStatsVec)).Select(p => p.Offset).ToList();
            if (holders.Count == 0) continue;
            Set("AtlasGraph.RitualStatsRoot", [rootOffset], "leads to the list of atlas stats");
            Set("AtlasGraph.RitualStatsHolder", holders, "list of atlas stats");
            Check(true, "list of atlas stats", "AtlasGraph.RitualStatsRootNext", "AtlasGraph.RitualStatsVec", "AtlasGraph.RitualStatsEntryStride",
                "AtlasGraph.RitualStatsId", "AtlasGraph.RitualStatsValue");
            break;
        }
        FindAtlasDetails(root, canvas, nodes);
    }

    // ── signatures ──────────────────────────────────────────────────────────

    private List<int> AreaInfoOffsets(nint area)
        => Scan(0x40, 0x200, 8, o =>
        {
            var row = Ptr(area + o);
            return row != 0 && AreaCode.IsMatch(Text(Ptr(row))) && Text(Ptr(row + 8)).Length >= 3
                && Int(row + AreaRowLevel) is >= 0 and <= 100;
        });

    private List<int> FindLeague(nint serverData)
        => serverData == 0 ? [] : Scan(0x1800, 0x3000, 8, o => WideString(serverData + o) is { Length: >= 4 and <= 60 } s && s.Any(char.IsLetter));

    private bool IsEntityMap(nint at)
    {
        var head = Ptr(at);
        if (head == 0 || Int(at + 8) is <= 0 or > 100000) return false;
        var root = Ptr(head + Poe2.StdMapNode.Parent);
        return root != 0 && reader.TryReadStruct<byte>(root + Poe2.StdMapNode.IsNil, out var nil) && nil == 0
            && Metadata(Ptr(root + Poe2.StdMapNode.ValueEntityPtr)).StartsWith("Metadata/", StringComparison.Ordinal);
    }

    private bool IsTerrain(nint at)
    {
        if (!reader.TryReadStruct<long>(at + Poe2.Terrain.TotalTiles, out var tilesX) || tilesX is < 1 or > 2000) return false;
        if (!reader.TryReadStruct<long>(at + Poe2.Terrain.TotalTiles + 8, out var tilesY) || tilesY is < 1 or > 2000) return false;
        var perRow = Int(at + Poe2.Terrain.BytesPerRow);
        var (first, last) = (Ptr(at + Poe2.Terrain.GridWalkableData), Ptr(at + Poe2.Terrain.GridWalkableData + 8));
        return first != 0 && last > first && perRow >= tilesX * Poe2.Terrain.TileGridCells / 2
            && last - first == perRow * tilesY * Poe2.Terrain.TileGridCells;
    }

    private static bool IsCameraMatrix(byte[] b, int m, float x, float y, float z)
    {
        (float X, float Y, float W) Project(float px, float py, float pz)
        {
            float G(int i) => At<float>(b, m + i * 4);
            var w = px * G(3) + py * G(7) + pz * G(11) + G(15);
            return ((px * G(0) + py * G(4) + pz * G(8) + G(12)) / w, (px * G(1) + py * G(5) + pz * G(9) + G(13)) / w, w);
        }

        var p = Project(x, y, z);
        if (!(p.W is > 10 and < 100000 && Math.Abs(p.X) < 0.7f && Math.Abs(p.Y) < 0.7f)) return false;
        // Real projection: moving along the ground spreads out on screen, moving up only changes height.
        var (east, north, up) = (Project(x + 500, y, z), Project(x, y + 500, z), Project(x, y, z - 200));
        var spread = Math.Abs((east.X - p.X) * (north.Y - p.Y) - (east.Y - p.Y) * (north.X - p.X));
        return spread is > 0.02f and < 10f && Math.Abs(up.X - p.X) < 0.2f && Math.Abs(up.Y - p.Y) > 0.02f;
    }

    private bool IsEdgeList(nint at, HashSet<(int, int)> cells)
    {
        var (first, last) = (Ptr(at), Ptr(at + 8));
        var bytes = last - first;
        if (first == 0 || bytes < 20 * 20 || bytes > 20 * 50000 || bytes % Poe2.AtlasGraph.EdgeStride != 0) return false;
        var block = Block(first, (int)Math.Min(bytes, 20 * 200));
        var good = 0;
        var count = block.Length / Poe2.AtlasGraph.EdgeStride;
        for (var i = 0; i < count; i++)
        {
            var e = i * Poe2.AtlasGraph.EdgeStride;
            if (cells.Contains((At<int>(block, e + 4), At<int>(block, e + 8))) && cells.Contains((At<int>(block, e + 12), At<int>(block, e + 16)))) good++;
        }
        return count > 0 && good >= count * 0.9;
    }

    /// <summary>A long list of stats with rising ids.</summary>
    private bool IsStatList(nint at)
    {
        var (first, last) = (Ptr(at), Ptr(at + 8));
        var stride = Poe2.AtlasGraph.RitualStatsEntryStride;
        if (first == 0 || last - first < 20 * stride || last - first > 8192 * stride || (last - first) % stride != 0) return false;
        var ids = Enumerable.Range(0, 20).Select(i => Int(first + i * stride + Poe2.AtlasGraph.RitualStatsId)).ToArray();
        return ids[0] > 0 && ids[^1] < 100000 && ids.Zip(ids.Skip(1)).All(p => p.First < p.Second);
    }

    private List<int> DefaultShiftOffsets(nint element)
        => IsElement(element) ? Scan(0x280, 0x480, 4, o => Float(element + o) == 0f && Float(element + o + 4) == -20f) : [];

    private string MapCode(nint row)
    {
        var p = Ptr(row);
        for (var i = 0; i < 2 && p != 0; i++, p = Ptr(p))
            if (Text(p) is var s && AreaCode.IsMatch(s)) return s;
        return "";
    }

    private static bool IsCoordinate(float v) => v == 0f || Math.Abs(v) is > 0.001f and < 20000f;

    // ── recording ───────────────────────────────────────────────────────────

    /// <summary>Record the lowest hit. One hit is Found; several, or <paramref name="certain"/> = false, is Likely.</summary>
    private void Set(string name, IEnumerable<int> hits, string evidence, bool certain = true)
    {
        var list = hits.ToList();
        if (list.Count == 0) return;
        if (list.Count > 1) evidence += $" (also at {string.Join(", ", list.Skip(1).Take(3).Select(o => $"0x{o:X}"))})";
        _found[name] = new(name, _builtIn[name], list[0], certain && list.Count == 1 ? FindState.Found : FindState.Likely, evidence);
        OffsetOverrides.Set(name, list[0]);
    }

    /// <summary>No signature of its own: assume it moved by the same amount as a found field in the same object.</summary>
    private void Derive(string name, string anchor)
    {
        if (!_found.TryGetValue(anchor, out var a)) return;
        var value = _builtIn[name] + a.Value - _builtIn[anchor];
        if (value is > 0 and < 0x10000) Set(name, [value], $"assumed to move with {anchor}", certain: false);
    }

    private bool IsUsable(string name) => _found.TryGetValue(name, out var f) && f.Usable;

    // ── memory ──────────────────────────────────────────────────────────────

    private static List<int> Scan(int from, int to, int step, Func<int, bool> test)
    {
        var hits = new List<int>();
        for (var o = from; o < to; o += step)
            if (test(o)) hits.Add(o);
        return hits;
    }

    private List<(int Offset, nint Value)> Pointers(nint at, int from, int to)
    {
        var block = Block(at + from, to - from);
        var result = new List<(int, nint)>();
        for (var i = 0; i + 8 <= block.Length; i += 8)
            if ((nint)At<long>(block, i) is var p && IsHeap(p)) result.Add((from + i, p));
        return result;
    }

    private byte[] Block(nint at, int length)
    {
        var bytes = new byte[length];
        return reader.TryReadBytes(at, bytes) == length ? bytes : [];
    }

    private static T At<T>(byte[] bytes, int offset) where T : unmanaged
        => System.Runtime.InteropServices.MemoryMarshal.Read<T>(bytes.AsSpan(offset));

    private static bool IsHeap(nint p) => (long)p is > 0x10000 and < 0x7FFFFFFFFFFF && ((long)p & 7) == 0;

    private nint Ptr(nint at) => at != 0 && reader.TryReadStruct<nint>(at, out var p) && (long)p is > 0x10000 and < 0x7FFFFFFFFFFF ? p : 0;
    private int Int(nint at) => reader.TryReadStruct<int>(at, out var v) ? v : int.MinValue;
    private float Float(nint at) => reader.TryReadStruct<float>(at, out var v) ? v : float.NaN;

    private string Text(nint at)
    {
        var s = at == 0 ? "" : reader.ReadStringUtf16(at, 96);
        return s.Length > 0 && s.All(c => c >= ' ' && c != 0x7f && c < 0xD800) ? s : "";
    }

    private string WideString(nint at)
    {
        var (length, capacity) = (Int(at + 0x10), Int(at + 0x18));
        if (length is < 1 or > 200 || capacity < length || capacity > 4096) return "";
        var s = Text(capacity > 7 ? Ptr(at) : at);
        return s.Length == length ? s : "";
    }

    private string Metadata(nint entity)
        => Ptr(entity + Poe2.Entity.EntityDetailsPtr) is var d && d != 0 ? WideString(d + Poe2.EntityDetails.Name) : "";

    private Dictionary<string, nint> Components(nint entity)
    {
        var result = new Dictionary<string, nint>(StringComparer.Ordinal);
        var lookup = Ptr(Ptr(entity + Poe2.Entity.EntityDetailsPtr) + Poe2.EntityDetails.ComponentLookUpPtr);
        var (list, end) = (Ptr(entity + Poe2.Entity.ComponentList), Ptr(entity + Poe2.Entity.ComponentList + 8));
        var (names, namesEnd) = (Ptr(lookup + Poe2.ComponentLookUp.NameAndIndexBucket), Ptr(lookup + Poe2.ComponentLookUp.NameAndIndexBucket + 8));
        if (lookup == 0 || list == 0 || names == 0) return result;
        for (var i = 0; i < Math.Clamp((namesEnd - names) / Poe2.ComponentLookUp.EntryStride, 0, 256); i++)
        {
            var entry = names + i * Poe2.ComponentLookUp.EntryStride;
            var (name, index) = (Ptr(entry), Int(entry + 8));
            if (name != 0 && index >= 0 && index < (end - list) / 8) result[reader.ReadStringUtf8(name, 32)] = Ptr(list + index * 8);
        }
        return result;
    }

    private bool IsElement(nint e) => e != 0 && Ptr(e + Poe2.UiElement.Self) == e;

    private int ChildCount(nint e)
    {
        var (first, last) = (Ptr(e + Poe2.UiElement.Children), Ptr(e + Poe2.UiElement.ChildrenEnd));
        return first == 0 || last < first || (last - first) / 8 > 20000 ? 0 : (int)((last - first) / 8);
    }

    private IEnumerable<nint> Children(nint e, int max)
    {
        var count = Math.Min(ChildCount(e), max);
        if (count == 0) return [];
        var block = Block(Ptr(e + Poe2.UiElement.Children), count * 8);
        return Enumerable.Range(0, block.Length / 8).Select(i => (nint)At<long>(block, i * 8)).Where(p => p != 0).ToList();
    }
}
