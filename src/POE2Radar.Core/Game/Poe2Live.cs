using POE2Radar.Core.Pathfinding;

namespace POE2Radar.Core.Game;

/// <summary>
/// Live PoE2 game-state reader for the radar overlay. Resolves the top-level chain each tick
/// (GameState → InGameState → AreaInstance) and exposes the player position, the entity list,
/// the walkable terrain grid, and the large-map UI state — all via offsets validated live and
/// recorded in <see cref="Poe2"/> / resources/community-offsets.md.
///
/// <para>Construct once with the AOB-resolved GameState pointer slot (see Bootstrap). Call
/// <see cref="TryResolve"/> at the start of each tick; everything else takes the resolved
/// AreaInstance / InGameState.</para>
/// </summary>
public sealed partial class Poe2Live
{
    private readonly MemoryReader _reader;
    private readonly nint _gameStateSlot;

    // Per-entity frozen data, keyed by entity object address (stable within an area).
    private readonly Dictionary<nint, nint> _renderAddr = new();   // entity → Render component
    private readonly Dictionary<nint, nint> _lifeAddr = new();     // entity → Life component (0 = none)
    private readonly Dictionary<nint, nint> _posAddr = new();      // entity → Positioned component (0 = none)
    private readonly Dictionary<nint, nint> _ompAddr = new();      // entity → ObjectMagicProperties (0 = none)
    private readonly Dictionary<nint, nint> _chestAddr = new();    // entity → Chest component (0 = none)
    private readonly Dictionary<nint, EntityCategory> _category = new();
    private readonly Dictionary<nint, string> _meta = new();
    private readonly Dictionary<nint, nint> _iconAddr = new();     // entity → MinimapIcon component (0 = none); game POI
    private readonly Dictionary<nint, Rarity> _rarity = new();     // entity → rarity (static per spawn; cached)
    private readonly Dictionary<nint, (Rarity rarity, string? art, bool identified, string? name, string? metadata)> _itemIdent = new();
    private int _itemReadBudget;
    private const int ItemReadBudgetPerPass = 12;
    private readonly Dictionary<nint, uint> _idAt = new();         // entity address → last-seen std::map key id (recycle guard)
    private readonly HashSet<nint> _lastSleeping = new();          // entities seen in SleepingEntities last tick; evict render cache when they wake
    private nint _entCacheKey;   // AreaInstance address the entity caches were built for

    // Reused across Entities() calls (tick thread only) to avoid per-tick allocations. The std::map
    // walk reads each 48-byte node in ONE ReadProcessMemory (fields are contiguous), not 5 syscalls.
    private readonly Queue<nint> _entQueue = new();
    private readonly HashSet<nint> _entVisited = new();
    private readonly byte[] _nodeBuf = new byte[0x30];

    public Poe2Live(MemoryReader reader, nint gameStateSlot)
    {
        _reader = reader;
        _gameStateSlot = gameStateSlot;
    }

    public enum EntityCategory { Player, Monster, Npc, Chest, Transition, Object, Other, ServerIcon }

    /// <summary>Monster rarity from ObjectMagicProperties.Rarity. NonMonster = not applicable.</summary>
    public enum Rarity { Normal = 0, Magic = 1, Rare = 2, Unique = 3, NonMonster = -1 }

    public readonly record struct EntityDot(
        uint Id, nint Address, System.Numerics.Vector2 Grid, Vector3 World, float TerrainHeight, EntityCategory Category, string Metadata,
        int HpCur, int HpMax, bool Poi, byte Reaction, Rarity Rarity, bool Opened, bool IconComplete = false, bool IsSleeping = false,
        string? ItemArt = null, bool ItemIdentified = true, string? ItemName = null, string? ItemMetadata = null,
        string? GameIcon = null) // the game's own name for the map icon of this entity
    {
        /// <summary>Monsters are "alive" only with positive HP; non-life entities are always shown.</summary>
        public bool IsAlive => HpMax <= 0 || HpCur > 0;
        public bool HasLife => HpMax > 0;
        /// <summary>GameHelper2 rule: friendly when (Reaction &amp; 0x7F) == 1.</summary>
        public bool IsFriendly => (Reaction & 0x7F) == 1;
        public float HpFraction => HpMax > 0 ? Math.Clamp((float)HpCur / HpMax, 0f, 1f) : 1f;
    }

    public readonly record struct MapUi(
        bool IsVisible,
        float ShiftX,
        float ShiftY,
        float DefaultShiftX,
        float DefaultShiftY,
        float Zoom,
        nint Element,
        float CenterX,
        float CenterY,
        float Width,
        float Height,
        float PositionX,
        float PositionY,
        float LocalScaleMultiplier,
        byte ScaleIndex,
        // True only when Position/Width/Height are a fully resolved SCREEN rect (UiElement parent
        // chain + game UI scale). False means they are raw unscaled values and must not be used
        // to place the on-screen minimap frame.
        bool HasScreenRect = false);

    public readonly record struct MapViews(MapUi LargeMap, MapUi MiniMap);

    /// <summary>A static tile-based landmark: a notable terrain feature and its grid centroid.
    /// <paramref name="CuratedName"/> is an optional curated friendly label (null when none matches);
    /// <paramref name="Name"/> is the derived-from-path fallback.</summary>
    public readonly record struct Landmark(
        string Name,
        string Path,
        System.Numerics.Vector2 Center,
        int TileCount,
        string? CuratedName = null,
        PathCell[]? RouteAnchors = null)
    {
        /// <summary>Stable per-CLUSTER identity for nav selection. A tile path can now yield several
        /// landmarks (one per spatial cluster — e.g. each stair-up section of a multi-level dungeon),
        /// so the path alone is ambiguous; qualify it with the integer centroid, which is stable per
        /// area (tiles are static terrain).</summary>
        public string Key => $"{Path}@{(int)Center.X},{(int)Center.Y}";
    }

    /// <summary>Walkable grid (0/1 per cell) plus ground heights; <c>Heights</c> is null when they can't be read.</summary>
    public sealed record TerrainData(byte[] Walkable, int Width, int Height, TerrainHeights? Heights = null);

    /// <summary>A server-authoritative minimap icon (waypoints, entrances, party members, league mechanics).
    /// These are available immediately on zone entry, before the client spawns local entities.</summary>
    public readonly record struct ServerMinimapIcon(
        uint Id,
        System.Numerics.Vector2 Grid,
        Vector3 World,
        string Name)
    {
        /// <summary>Stable identity for de-duplication and nav selection.</summary>
        public string Key => $"s:{(int)Grid.X},{(int)Grid.Y}";
    }

    /// <summary>Resolve the in-game chain. Returns false during loading / character select.</summary>
    private int _offsetsVersion = OffsetOverrides.Version;

    /// <summary>The offsets changed: everything found with the old ones has to be looked up again.</summary>
    private void ForgetWhatWasFound()
    {
        _entCacheKey = -1;
        _serverIconsKey = -1;
        _serverIcons = null;
        _landmarksKey = _tilePathsKey = _areaCodeFor = _leagueFor = -1;
        _plPlayerFor = _plLifeFor = 0;
        _runecraftNameToKeys = new(StringComparer.Ordinal);
        InvalidateMapElementDiscovery();
        InvalidateRitualUiCache();
    }

    public bool TryResolve(out nint inGameState, out nint areaInstance, out nint localPlayer)
    {
        inGameState = areaInstance = localPlayer = 0;
        if (_offsetsVersion != OffsetOverrides.Version)
        {
            _offsetsVersion = OffsetOverrides.Version;
            ForgetWhatWasFound();
        }
        var gameState = Ptr(_gameStateSlot);
        if (gameState == 0) return false;

        // InGameState = first element of the CurrentStatePtr StdVector; fall back to States[].
        var candidates = new List<nint>(13);
        var vecFirst = Ptr(gameState + Poe2.GameState.CurrentStatePtr);
        if (vecFirst != 0) candidates.Add(Ptr(vecFirst));
        for (var i = 0; i < Poe2.GameState.StateSlotCount; i++)
            candidates.Add(Ptr(gameState + Poe2.GameState.States + (nint)(i * Poe2.GameState.StateSlotStride)));

        foreach (var igs in candidates)
        {
            if (igs == 0) continue;
            var ai = Ptr(igs + Poe2.InGameState.AreaInstanceData);
            if (ai == 0) continue;
            var lp = Ptr(ai + Poe2.AreaInstance.LocalPlayer);
            if (lp == 0) continue;
            if (!ReadMetadata(lp).StartsWith("Metadata/", StringComparison.Ordinal)) continue;
            inGameState = igs; areaInstance = ai; localPlayer = lp;
            return true;
        }
        return false;
    }

    /// <summary>Per-area instance hash. (Caches key on the AreaInstance address; this is for display/ID.)</summary>
    public uint AreaHash(nint areaInstance)
    {
        _reader.TryReadStruct<uint>(areaInstance + Poe2.AreaInstance.CurrentAreaHash, out var h);
        return h;
    }

    /// <summary>Monster/area level (validated live: 27, 32).</summary>
    public int AreaLevel(nint areaInstance)
    {
        _reader.TryReadStruct<int>(areaInstance + Poe2.AreaInstance.CurrentAreaLevel, out var l);
        return l;
    }

    private string _areaCode = ""; private nint _areaCodeFor = -1;

    /// <summary>Area code identifier (e.g. "G1_town"). Cached per area.</summary>
    public string AreaCode(nint areaInstance)
    {
        if (areaInstance == _areaCodeFor) return _areaCode;
        _areaCodeFor = areaInstance;
        var info = Ptr(areaInstance + Poe2.AreaInstance.AreaInfoPtr);
        var s = Ptr(info);
        _areaCode = s == 0 ? "" : _reader.ReadStringUtf16(s, 64);
        return _areaCode;
    }

    private nint _plPlayer, _plPlayerFor;
    private nint PlayerComp(nint localPlayer)
    {
        if (localPlayer != _plPlayerFor) { _plPlayerFor = localPlayer; _plPlayer = ResolveComponent(localPlayer, "Player"); }
        return _plPlayer;
    }

    /// <summary>Local character name (validated via StdWString @ Player+0x1B0).</summary>
    public string PlayerName(nint localPlayer)
    {
        var c = PlayerComp(localPlayer);
        return c == 0 ? "" : ReadStdWString(c + Poe2.PlayerComponent.Name);
    }

    /// <summary>Local character level (byte @ Player+0x204).</summary>
    public int PlayerLevel(nint localPlayer)
    {
        var c = PlayerComp(localPlayer);
        return c != 0 && _reader.TryReadStruct<byte>(c + Poe2.PlayerComponent.Level, out var b) ? b : 0;
    }

    /// <summary>Player grid position (from the Render component's world position ÷ grid ratio).</summary>
    public System.Numerics.Vector2? PlayerGrid(nint localPlayer) => EntityGrid(localPlayer);
    /// <summary>Live ground height below the player, or null when it cannot be read.</summary>
    public float? PlayerTerrainHeight(nint localPlayer) => EntityTerrainHeight(localPlayer);
    /// <summary>Ground height of a place on the map (0 when the area's heights are not known).</summary>
    public static float GroundHeight(TerrainData? terrain, System.Numerics.Vector2 grid) => terrain?.Heights?.At(grid) ?? 0f;
    public Vector3? PlayerWorld(nint localPlayer) => EntityWorld(localPlayer);

    public readonly record struct Vitals(int HpCur, int HpUnreserved, int ManaCur, int ManaUnreserved,
        int EsCur, int EsUnreserved)
    {
        public float HpPct   => HpUnreserved   > 0 ? 100f * HpCur   / HpUnreserved   : 100f;
        public float ManaPct => ManaUnreserved > 0 ? 100f * ManaCur / ManaUnreserved : 100f;
        // ES% is 100 when there is no ES pool (Max 0, or the offset couldn't be confirmed) so an
        // "ES" / "Either" flask trigger never fires on a build that has no shield to restore.
        public float EsPct   => EsUnreserved   > 0 ? 100f * EsCur   / EsUnreserved   : 100f;
        public bool  HasEs   => EsUnreserved > 0;
    }

    private nint _plLife, _plLifeFor;

    // Self-healing vital offsets. Components are resolved by NAME (robust across patches), but the
    // VitalStruct offsets WITHIN the Life component slide between patches (e.g. 2026-06-04: Health
    // 0x1A8→0x1B0, Mana 0x1F8→0x208, ES 0x230→0x248 — each by a different small amount). We check
    // each configured offset against a live Life component once; if no vital block starts there we
    // re-anchor it (see ResolveVitalOffset) so a minor layout shift degrades gracefully (auto-flask +
    // HP bars keep working) instead of silently reading 0. The same offsets back the monster HP reads
    // (identical component layout). Logged loudly so the table still gets updated.
    //
    // Health and ES BOTH self-heal; Mana is best-effort (kept for the mana flask but never gated on).
    // _esOffKnown gates the ES read: if ES can't be confirmed near its offset we suppress the read
    // entirely (→ ES% reads 100 → the ES/Either trigger never fires) rather than risk reading a decoy
    // and misfiring the flask.
    private int _healthOff = Poe2.Life.Health, _manaOff = Poe2.Life.Mana, _esOff = Poe2.Life.EnergyShield;
    private bool _esOffKnown = true;
    private bool _vitalOffsetsResolved;

    private int ResolveVitalOffset(nint lifeComp, int configured)
        => NearestVital(off => Ptr(lifeComp + off + Poe2.Vital.LifePtr) == lifeComp, configured);

    /// <summary>
    /// Offset of the vital block nearest to where it should be, or -1. Every block points back at its Life component,
    /// which is exact. Its numbers are not: life can overflow its maximum, and a build can have no mana at all.
    /// </summary>
    internal static int NearestVital(Func<int, bool> isVital, int configured)
    {
        for (var distance = 0; distance <= 0x30; distance += 4)
        {
            if (isVital(configured + distance)) return configured + distance;
            if (distance <= 0x18 && isVital(configured - distance)) return configured - distance;
        }
        return -1;
    }

    private void EnsureVitalOffsets(nint lifeComp)
    {
        if (_vitalOffsetsResolved || lifeComp == 0) return;

        var health = ResolveVitalOffset(lifeComp, Poe2.Life.Health);
        if (health < 0) return; // not in-game yet / unreadable — retry next call (don't latch)

        _vitalOffsetsResolved = true;
        _healthOff = health;
        if (_healthOff != Poe2.Life.Health)
            Console.WriteLine($"Poe2Live: Life Health offset appears to have drifted — auto-relocated " +
                $"0x{Poe2.Life.Health:X}->0x{_healthOff:X} (life flask + HP bars keep working). Update " +
                $"Poe2.Life + re-validate (Research --vitals).");

        // ES self-heals the same way; if it can't be confirmed we suppress the read (safe: ES% → 100).
        var es = ResolveVitalOffset(lifeComp, Poe2.Life.EnergyShield);
        _esOffKnown = es >= 0;
        if (es >= 0)
        {
            _esOff = es;
            if (_esOff != Poe2.Life.EnergyShield)
                Console.WriteLine($"Poe2Live: Life EnergyShield offset appears to have drifted — auto-relocated " +
                    $"0x{Poe2.Life.EnergyShield:X}->0x{_esOff:X} (ES flask keeps working). Update Poe2.Life + re-validate (Research --vitals).");
        }
        else
        {
            Console.WriteLine($"Poe2Live: Life EnergyShield offset (0x{Poe2.Life.EnergyShield:X}) couldn't be confirmed — " +
                "ES flask trigger suppressed (reads as full) until the table is updated (Research --vitals).");
        }

        // Mana: best-effort relocation only. The mana flask is never gated on a confident read — if it
        // drifts past the window it keeps the configured offset (reads 0 → mana% 100 → no misfire).
        var mana = ResolveVitalOffset(lifeComp, Poe2.Life.Mana);
        if (mana >= 0) _manaOff = mana;
    }

    /// <summary>
    /// Local player HP/mana as current vs. *unreserved* max (auras reserve part of the pool, so
    /// raw Max would understate the real % full). Drives the auto-flask thresholds. Returns null
    /// when the Life component / vitals can't be read plausibly (Max &lt;= 0) — the caller MUST treat
    /// that as "unknown" and NOT fire flasks, rather than assuming full/empty.
    /// </summary>
    public Vitals? PlayerVitals(nint localPlayer)
    {
        if (localPlayer != _plLifeFor) { _plLifeFor = localPlayer; _plLife = ResolveComponent(localPlayer, "Life"); }
        if (_plLife == 0) return null;
        EnsureVitalOffsets(_plLife);
        if (!_reader.TryReadStruct<VitalStruct>(_plLife + _healthOff, out var hp) || hp.Max <= 0) return null;
        _reader.TryReadStruct<VitalStruct>(_plLife + _manaOff, out var mana);
        VitalStruct es = default; // suppressed (stays 0 → ES% 100) when the offset isn't confirmed
        if (_esOffKnown) _reader.TryReadStruct<VitalStruct>(_plLife + _esOff, out es);
        return new Vitals(hp.Current, Unreserved(hp), mana.Current, Unreserved(mana), es.Current, Unreserved(es));
    }

    private static int Unreserved(VitalStruct v)
    {
        var reserved = (int)Math.Ceiling(v.ReservedFraction / 10000f * v.Max) + v.ReservedFlat;
        return Math.Max(0, v.Max - reserved);
    }

    /// <summary>
    /// Walk both the awake and sleeping entity std::maps and project each to a grid dot with a
    /// category. Visuals / decorations (id ≥ 0x40000000) are skipped. Render addresses + categories
    /// are cached per entity for the area's lifetime; the per-tick cost is then ~1 pointer read per
    /// entity. Sleeping entities are merged so far targets (bosses, gates, objectives) are visible
    /// before the player gets close enough to wake them.
    /// </summary>
    public (List<EntityDot> Dots, int AwakeCount, int SleepingCount) Entities(nint areaInstance, TerrainData? terrainData = null)
    {
        if (areaInstance != _entCacheKey)
        {
            _renderAddr.Clear(); _lifeAddr.Clear(); _posAddr.Clear(); _ompAddr.Clear(); _chestAddr.Clear();
            _category.Clear(); _meta.Clear(); _iconAddr.Clear(); _rarity.Clear(); _itemIdent.Clear();
            _idAt.Clear();
            _lastSleeping.Clear();
            _iconNames.Clear();
            _supplies = SuppliesFor(AreaHash(areaInstance));
            StartMapContent(areaInstance);
            _decorationsSeen.Clear();
            ResetAmanamuCaches();
            _entCacheKey = areaInstance;
        }

        var byId = new Dictionary<uint, EntityDot>(512);
        _supplies.BeginPass();
        _content.BeginPass();
        _decorationBudget = DecorationsPerPass;
        int awakeCount = WalkEntityMap(areaInstance + Poe2.AreaInstance.AwakeEntities, byId, isSleeping: false, terrainData?.Heights);
        int sleepingCount = WalkEntityMap(areaInstance + Poe2.AreaInstance.SleepingEntities, byId, isSleeping: true, terrainData?.Heights);
        // Wait until every decoration was read; a half-read room would only be searched for nothing.
        if (_decorationBudget > 0) _supplies.MatchRooms();
        UpdateMapContent(areaInstance, terrainData, everythingRead: _decorationBudget > 0);

        var dots = byId.Values.ToList();
        foreach (var place in _supplies.Places)
            if (!place.Opened && !place.ChestVisible) dots.Add(SuppliesDot(place));
        foreach (var place in _content.Places)
            if (!place.Done && !place.Visible) dots.Add(ContentDot(place, terrainData));
        return (dots, awakeCount, sleepingCount);
    }

    private int WalkEntityMap(nint mapBase, Dictionary<uint, EntityDot> byId, bool isSleeping, TerrainHeights? heights)
    {
        var head = Ptr(mapBase);
        _reader.TryReadStruct<int>(mapBase + 8, out var size);
        if (head == 0 || size <= 0 || size > 100000) return 0;

        int count = 0;
        var root = Ptr(head + Poe2.StdMapNode.Parent);
        _entQueue.Clear(); _entQueue.Enqueue(root);
        _entVisited.Clear();
        _itemReadBudget = ItemReadBudgetPerPass;
        while (_entQueue.Count > 0 && _entVisited.Count < 200000)
        {
            var node = _entQueue.Dequeue();
            if (node == 0 || node == head || !_entVisited.Add(node)) continue;

            // One read for the whole node — Left/Right/IsNil/KeyId/ValueEntityPtr are contiguous in
            // 48 bytes, so this replaces 5 separate ReadProcessMemory syscalls with one.
            if (_reader.TryReadBytes(node, _nodeBuf) < _nodeBuf.Length) continue;
            if (_nodeBuf[Poe2.StdMapNode.IsNil] != 0) continue; // sentinel/nil — don't traverse its children

            var id = BitConverter.ToUInt32(_nodeBuf, Poe2.StdMapNode.KeyId);
            var entity = (nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.ValueEntityPtr);
            _entQueue.Enqueue((nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.Left));
            _entQueue.Enqueue((nint)BitConverter.ToInt64(_nodeBuf, Poe2.StdMapNode.Right));

            if (entity == 0) continue;
            if (id >= Poe2.EntityList.VisualIdThreshold) { ReadDecoration(entity, id); continue; }

            // Awake map wins if the same id appears in both maps.
            if (byId.ContainsKey(id)) continue;

            // Recycle guard: entity object addresses are reused within an area as things die/spawn.
            // The std::map key id is the stable per-entity identity (monotonic, never reused in an
            // area), so if THIS address now carries a different id than we cached it under, the prior
            // occupant is gone — evict its frozen component addresses/category/rarity/icon so we don't
            // read a freed/reused Life or Render (stale HP bars over corpses, POIs flickering at stale
            // positions). Re-resolves fresh below.
            if (_idAt.TryGetValue(entity, out var prevId) && prevId != id) EvictEntity(entity);
            _idAt[entity] = id;

            if (isSleeping)
            {
                _lastSleeping.Add(entity);
            }
            else if (_lastSleeping.Remove(entity))
            {
                // This entity was sleeping last tick and is now awake. Its Render/Life/etc. components
                // may have become valid, so evict the frozen component addresses to force re-resolution.
                EvictEntity(entity);
            }

            var world = EntityWorld(entity);
            if (world is not { } wv)
            {
                // Sleeping entities may not have an active Render component. Scan the component list
                // for a plausible world-coordinate pair so we can still show/navigate to far targets.
                if (!isSleeping || !TryFindWorldCoordInComponents(entity, out wv)) continue;
            }
            var g = new System.Numerics.Vector2(wv.X / Poe2.WorldToGridRatio, wv.Y / Poe2.WorldToGridRatio);
            var cat = Categorize(entity);
            var terrainHeight = EntityTerrainHeight(entity) ?? heights?.At(g) ?? 0f;
            var meta = _meta.GetValueOrDefault(entity, "");
            int hpCur = 0, hpMax = 0;
            var rarity = Rarity.NonMonster;
            var opened = false;
            if (cat is EntityCategory.Monster or EntityCategory.Player) (hpCur, hpMax) = ReadHp(entity);
            if (cat is EntityCategory.Monster or EntityCategory.Chest
                || (IsChestMetadata(meta) && !IsBreakableProp(meta)))
                rarity = ReadRarity(entity);
            // Chest component open state applies to chests, POIs, shrines, quest objects, etc. — not combat monsters.
            if (cat is not (EntityCategory.Monster or EntityCategory.Player))
                opened = ReadChestOpened(entity);

            var (poi, iconComplete, gameIcon) = ReadIcon(entity);
            var dotId = id;
            if (cat == EntityCategory.Chest && SuppliesFinder.IsChest(meta))
                (dotId, gameIcon) = (_supplies.SeeChest(g, terrainHeight, opened).Id, SuppliesFinder.GameIcon);
            if (MapContentFinder.KindOf(meta) is { } kind)
                dotId = _content.See(kind, g, opened || iconComplete).Id;
            else if (meta.StartsWith(MapContentFinder.StrongholdWallPath, StringComparison.Ordinal))
                _content.AddStrongholdWall(g);
            _content.ObserveEntity(id, meta);
            string? itemArt = null, itemName = null, itemMetadata = null;
            var itemIdentified = true;
            if (cat == EntityCategory.Other && _meta.GetValueOrDefault(entity, "").Contains("WorldItem", StringComparison.Ordinal))
            {
                (rarity, itemArt, itemIdentified, itemName, itemMetadata) = ReadItemIdentity(entity);
            }
            byId[id] = new EntityDot(dotId, entity, g, wv, terrainHeight, cat, meta, hpCur, hpMax,
                poi, ReadReaction(entity), rarity, opened, iconComplete, isSleeping, itemArt, itemIdentified, itemName, itemMetadata, gameIcon);
            count++;
        }
        return count;
    }

    /// <summary>Drop every frozen per-entity cache entry for an address whose occupant has changed
    /// (the std::map key id no longer matches). Forces a fresh component re-resolve next read.</summary>
    private void EvictEntity(nint entity)
    {
        _renderAddr.Remove(entity); _lifeAddr.Remove(entity); _posAddr.Remove(entity);
        _ompAddr.Remove(entity); _chestAddr.Remove(entity); _category.Remove(entity);
        _meta.Remove(entity); _iconAddr.Remove(entity); _rarity.Remove(entity); _itemIdent.Remove(entity);
        EvictAmanamuEntity(entity);
    }

    /// <summary>
    /// The entity's POI state from its MinimapIcon component:
    /// <list type="bullet">
    /// <item><c>poi</c> — the game marks it as a map POI (component present).</item>
    /// <item><c>complete</c> — the game has FADED the icon because its encounter is finished
    ///   (CompletedState != 0). The component stays put once resolved, so we cache only its ADDRESS
    ///   and read the flag live every tick (it flips, e.g. on claiming an expedition reward).</item>
    /// <item><c>name</c> — the game's id of the icon it shows. It changes with the state (…Active, …Inactive),
    ///   so the row pointer is read live and only the text behind it is cached.</item>
    /// </list>
    /// </summary>
    private (bool poi, bool complete, string? name) ReadIcon(nint entity)
    {
        if (!_iconAddr.TryGetValue(entity, out var icon))
        {
            icon = ResolveComponent(entity, "MinimapIcon");
            _iconAddr[entity] = icon; // cache even if 0, to avoid re-walking non-POI entities
        }
        if (icon == 0) return (false, false, null);
        var complete = _reader.TryReadStruct<int>(icon + Poe2.MinimapIcon.CompletedState, out var s) && s != 0;
        var row = Ptr(icon + Poe2.MinimapIcon.IconRow);
        if (row == 0) return (true, complete, null);
        if (!_iconNames.TryGetValue(row, out var name))
        {
            name = _reader.ReadStringUtf16(Ptr(row), 128);
            if (name.Length > 0) _iconNames[row] = name;
        }
        return (true, complete, name.Length > 0 ? name : null);
    }

    private readonly Dictionary<nint, string> _iconNames = new(); // icon table row → icon id

    // Decorations never change, so each one is read once per area, a few per pass.
    private const int DecorationsPerPass = 250;
    private const int MaxDecorationTries = 3;
    private const int MaxRememberedAreas = 16;
    private int _decorationBudget;
    private readonly Dictionary<uint, int> _decorationsSeen = new(); // id → tries (MaxDecorationTries = done)
    private readonly Dictionary<uint, SuppliesFinder> _suppliesByArea = new();
    private SuppliesFinder _supplies = new();

    /// <summary>Supplies of an area instance. Kept after leaving, so an opened chest stays off the map on return.</summary>
    private SuppliesFinder SuppliesFor(uint areaHash)
    {
        if (areaHash == 0) return new SuppliesFinder();
        if (_suppliesByArea.TryGetValue(areaHash, out var known)) { known.Restart(); return known; }
        if (_suppliesByArea.Count >= MaxRememberedAreas) _suppliesByArea.Remove(_suppliesByArea.Keys.First());
        return _suppliesByArea[areaHash] = new SuppliesFinder();
    }

    private void ReadDecoration(nint entity, uint id)
    {
        if (_decorationBudget <= 0) return;
        _decorationsSeen.TryGetValue(id, out var tries);
        if (tries >= MaxDecorationTries) return;
        _decorationBudget--;
        _decorationsSeen[id] = MaxDecorationTries;
        var metadata = ReadMetadata(entity);
        if (metadata.StartsWith(MapContentFinder.StrongholdWallPath, StringComparison.Ordinal))
        {
            if (DecorationGrid(entity) is { } wall) _content.AddStrongholdWall(wall);
            else _decorationsSeen[id] = tries + 1;
            return;
        }
        if (!metadata.Contains("Doodad", StringComparison.Ordinal)) return;

        var animated = ResolveComponent(entity, "Animated");
        var render = ResolveComponent(entity, "Render");
        var file = animated == 0 ? 0 : Ptr(Ptr(animated + Poe2.Animated.Model) + Poe2.Animated.ModelFile);
        if (file == 0 || DecorationGrid(entity) is not { } grid
            || ReadStdWString(file + Poe2.Animated.FileName) is not { Length: > 0 } model)
        {
            _decorationsSeen[id] = tries + 1; // may still be loading
            return;
        }
        var height = 0f;
        if (render != 0) _reader.TryReadStruct(render + Poe2.Render.TerrainHeight, out height);
        var name = model.Split('@')[0];
        _supplies.AddDecoration(name, grid, float.IsFinite(height) ? height : 0f);
        _content.AddDecoration(name, grid);
    }

    /// <summary>Where a decoration stands. Until the game draws it, its Render position is 0,0 and only Positioned knows.</summary>
    private System.Numerics.Vector2? DecorationGrid(nint entity)
    {
        var positioned = ResolveComponent(entity, "Positioned");
        if (positioned != 0
            && _reader.TryReadStruct<int>(positioned + Poe2.Positioned.GridPosition, out var x)
            && _reader.TryReadStruct<int>(positioned + Poe2.Positioned.GridPosition + 4, out var y)
            && x is > 0 and < 100000 && y is > 0 and < 100000)
            return new(x, y);
        return EntityWorld(entity) is { X: > 0f, Y: > 0f } world
            ? new(world.X / Poe2.WorldToGridRatio, world.Y / Poe2.WorldToGridRatio) : null;
    }

    /// <summary>Supplies whose chest is not in memory, as an entity: rules, labels and paths then work as usual.</summary>
    private static EntityDot SuppliesDot(SuppliesFinder.Place place) => new(
        place.Id, 0, place.Grid,
        new Vector3 { X = place.Grid.X * Poe2.WorldToGridRatio, Y = place.Grid.Y * Poe2.WorldToGridRatio, Z = place.Height },
        place.Height, EntityCategory.Chest, SuppliesFinder.ChestPath + "Campaign", 0, 0, true, 0, Rarity.Normal,
        Opened: false, IsSleeping: true, GameIcon: SuppliesFinder.GameIcon);

    private Rarity ReadRarity(nint entity)
    {
        // Rarity is fixed at spawn — read it once per entity and cache the value (not just the addr).
        if (_rarity.TryGetValue(entity, out var cached)) return cached;
        if (!_ompAddr.TryGetValue(entity, out var omp))
        {
            omp = ResolveComponent(entity, "ObjectMagicProperties");
            _ompAddr[entity] = omp;
        }
        if (omp == 0) { _rarity[entity] = Rarity.Normal; return Rarity.Normal; }
        if (!_reader.TryReadStruct<int>(omp + Poe2.ObjectMagicProperties.Rarity, out var r))
            return Rarity.Normal; // transient read failure — don't poison the cache
        var rarity = r is >= 0 and <= 3 ? (Rarity)r : Rarity.Normal;
        _rarity[entity] = rarity;
        return rarity;
    }

    private byte ReadReaction(nint entity)
    {
        if (!_posAddr.TryGetValue(entity, out var pos))
        {
            pos = ResolveComponent(entity, "Positioned");
            _posAddr[entity] = pos;
        }
        if (pos == 0) return 0;
        return _reader.TryReadStruct<byte>(pos + Poe2.Positioned.Reaction, out var b) ? b : (byte)0;
    }

    private (int cur, int max) ReadHp(nint entity)
    {
        if (!_lifeAddr.TryGetValue(entity, out var life))
        {
            life = ResolveComponent(entity, "Life");
            _lifeAddr[entity] = life;
        }
        if (life == 0) return (0, 0);
        // Use the (possibly auto-relocated) Health offset so monster HP bars survive the same vital-
        // block drift the player vitals do. _healthOff == Poe2.Life.Health unless drift was detected.
        if (!_reader.TryReadStruct<VitalStruct>(life + _healthOff, out var v)) return (0, 0);
        return (v.Current, v.Max);
    }

    private List<Landmark>? _landmarks;
    private nint _landmarksKey = -1;

    private IReadOnlyList<ServerMinimapIcon>? _serverIcons;
    private nint _serverIconsKey = -1;
    private readonly List<int> _serverIconVecOffs = new(); // cached ServerData offsets for icon vectors

    /// <summary>Optional Overlay-supplied matcher: given a tile path, returns a friendly label (possibly
    /// empty) when the user wants that tile surfaced as a landmark, or null to ignore it. Lets users add
    /// their own landmark/tile patterns at runtime on top of the built-in keyword filter + curated list.
    /// Set by RadarApp; call <see cref="InvalidateLandmarks"/> after the pattern set changes so the
    /// per-area scan cache rebuilds.</summary>
    public Func<string, string?>? CustomLandmarkMatch { get; set; }

    /// <summary>Optional Overlay-supplied curated-label lookup: (areaCode, tilePath) → friendly label,
    /// or null. Lets a user-editable overlay sit on top of the baked-in <see cref="CustomLandmarkData"/>
    /// (the "Landmarks" tab). When unset, the baked data is used directly. Call <see cref="InvalidateLandmarks"/>
    /// after edits so the per-area scan rebuilds.</summary>
    public Func<string, string, string?>? CuratedLookup { get; set; }

    /// <summary>Resolve a tile's curated label: the injected user overlay if wired, else the baked list.</summary>
    private string? Curated(string areaCode, string tilePath)
        => CuratedLookup is { } f ? f(areaCode, tilePath) : CustomLandmarkData.TryMatch(areaCode, tilePath);

    /// <summary>Max gap (in TILES, Chebyshev) between cells still treated as one landmark cluster.
    /// Larger merges nearby copies of a reusable tile into fewer markers; smaller splits them. Set by
    /// the Overlay from <c>RadarSettings.LandmarkClusterGap</c>; call <see cref="InvalidateLandmarks"/>
    /// after changing it so the per-area scan rebuilds. Clamped to a sane range when used.</summary>
    public int LandmarkClusterGap { get; set; } = 2;

    /// <summary>Drop the cached per-area landmark scan so the next <see cref="Landmarks"/> call rebuilds
    /// it (e.g. after the user edits the custom landmark patterns from the dashboard).</summary>
    public void InvalidateLandmarks() => _landmarksKey = -1;

    private List<string>? _tilePaths;
    private nint _tilePathsKey = -1;

    /// <summary>
    /// All DISTINCT terrain-tile paths in the area (sorted), scanned once per area and cached. This is
    /// the full vocabulary of tile names — what the dashboard's add-rule picker browses so a tile rule
    /// can target any tile, not just the ones already surfaced as landmarks.
    /// </summary>
    public IReadOnlyList<string> TilePaths(nint areaInstance)
    {
        if (areaInstance == _tilePathsKey && _tilePaths is not null) return _tilePaths;
        _tilePathsKey = areaInstance;
        _tilePaths = ScanTilePaths(areaInstance);
        return _tilePaths;
    }

    private List<string> ScanTilePaths(nint areaInstance)
    {
        var result = new List<string>();
        var terrain = areaInstance + Poe2.AreaInstance.TerrainMetadata;
        if (!_reader.TryReadStruct<long>(terrain + Poe2.Terrain.TotalTiles, out var tilesX) || tilesX <= 0) return result;
        var first = Ptr(terrain + Poe2.Terrain.TileDetailsPtr);
        if (!_reader.TryReadStruct<nint>(terrain + Poe2.Terrain.TileDetailsPtr + 8, out var last) || first == 0) return result;
        var count = ((long)last - (long)first) / Poe2.TileStructureSize;
        if (count is <= 0 or > 1_000_000) return result;

        // Distinct by TgtFilePtr (one read per tile type — dozens, not per tile), collect the paths.
        var seenPtr = new HashSet<nint>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        for (long i = 0; i < count; i++)
        {
            var tgt = Ptr(first + (nint)(i * Poe2.TileStructureSize) + Poe2.TileStructure.TgtFilePtr);
            if (tgt == 0 || !seenPtr.Add(tgt)) continue;
            var p = ReadStdWString(tgt + Poe2.TgtFileStruct.TgtPath);
            if (!string.IsNullOrEmpty(p)) paths.Add(p);
        }
        result.AddRange(paths);
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    /// <summary>
    /// Static tile-based landmarks for the area (boss arenas, treasure, waypoints, mechanics…).
    /// Scans the terrain tile grid once per area (cached): each tile's TgtPath, grouped by path
    /// for "interesting" features, with the grid centroid of each group. This is the pre-explored
    /// "X is over here" layer — terrain-feature granularity, not a per-monster spawn table.
    /// </summary>
    public IReadOnlyList<Landmark> Landmarks(nint areaInstance)
    {
        if (areaInstance == _landmarksKey && _landmarks is not null) return _landmarks;
        _landmarksKey = areaInstance;
        _landmarks = ScanLandmarks(areaInstance);
        return _landmarks;
    }

    private List<Landmark> ScanLandmarks(nint areaInstance)
    {
        var result = new List<Landmark>();
        var areaCode = AreaCode(areaInstance);
        var terrain = areaInstance + Poe2.AreaInstance.TerrainMetadata;
        if (!_reader.TryReadStruct<long>(terrain + Poe2.Terrain.TotalTiles, out var tilesX) || tilesX <= 0) return result;
        var first = Ptr(terrain + Poe2.Terrain.TileDetailsPtr);
        if (!_reader.TryReadStruct<nint>(terrain + Poe2.Terrain.TileDetailsPtr + 8, out var last) || first == 0) return result;
        var count = ((long)last - (long)first) / Poe2.TileStructureSize;
        if (count is <= 0 or > 1_000_000) return result;

        // Collect each kept path's tile cells (in tile-index space) so we can CLUSTER them spatially
        // rather than average every instance into one centroid. A reusable tile (e.g. a "stairs up"
        // wall piece) recurs in several disjoint spots — multi-level dungeons have multiple stair-up /
        // stair-down sections connecting layers — and averaging them lands a marker in the dead space
        // between, pointing at nothing. Clustering yields one landmark per actual spot. Cache path by
        // TgtFilePtr so we read each distinct tile type's StdWString once (dozens), not per tile.
        var pathCache = new Dictionary<nint, string?>();
        var cellsByPath = new Dictionary<string, List<(int tx, int ty)>>();

        for (long i = 0; i < count; i++)
        {
            var tile = first + (nint)(i * Poe2.TileStructureSize);
            var tgtFile = Ptr(tile + Poe2.TileStructure.TgtFilePtr);
            if (tgtFile == 0) continue;
            if (!pathCache.TryGetValue(tgtFile, out var path))
            {
                var p = ReadStdWString(tgtFile + Poe2.TgtFileStruct.TgtPath);
                // Surface a tile as a landmark ONLY if the curated community list names it for this area
                // OR a user "Tile" display rule matches it (CustomLandmarkMatch). The old generic keyword
                // sweep was removed — it surfaced decorative terrain (e.g. every "...Vault_Door..." tile)
                // as noise; users now opt into any tile via Tile rules + the dashboard picker.
                var keep = Curated(areaCode, p) != null
                           || BuiltInLandmarkLabel(p) != null
                           || CustomLandmarkMatch?.Invoke(p) != null;
                path = keep ? p : null;
                pathCache[tgtFile] = path;
            }
            if (path is null) continue;
            (cellsByPath.TryGetValue(path, out var cells) ? cells : cellsByPath[path] = new())
                .Add(((int)(i % tilesX), (int)(i / tilesX)));
        }

        var cell = Poe2.Terrain.TileGridCells;
        foreach (var (path, cells) in cellsByPath)
        {
            var name = LandmarkName(path);
            // Curated label wins; else a non-empty user label; else null (derived name shows). Same
            // for every cluster of this path (they're the same feature type in different spots).
            var curated = Curated(areaCode, path)
                          ?? NonEmpty(CustomLandmarkMatch?.Invoke(path))
                          ?? BuiltInLandmarkLabel(path);
            foreach (var cluster in ClusterTiles(cells, Math.Clamp(LandmarkClusterGap, 0, 64)))
            {
                double sx = 0, sy = 0;
                foreach (var (tx, ty) in cluster) { sx += tx; sy += ty; }
                var center = new System.Numerics.Vector2(
                    (float)(sx / cluster.Count * cell), (float)(sy / cluster.Count * cell));
                result.Add(new Landmark(name, path, center, cluster.Count, curated, BuildLandmarkAnchors(cluster, cell)));
            }
        }
        return result;
    }

    /// <summary>
    /// Server-authoritative minimap icons for the area (waypoints, entrances, party members,
    /// league mechanics). These are sent by the server and available immediately on zone entry,
    /// before the client spawns local entities. Scans ServerData for the icon vector dynamically
    /// so the offset can drift between patches.
    /// </summary>
    public IReadOnlyList<ServerMinimapIcon> ServerMinimapIcons(nint areaInstance)
    {
        if (areaInstance == _serverIconsKey && _serverIcons is not null) return _serverIcons;
        _serverIconsKey = areaInstance;
        _serverIconVecOffs.Clear(); // reset cached vector offsets on area change
        _serverIcons = ReadServerMinimapIcons(areaInstance);
        return _serverIcons;
    }

    private IReadOnlyList<ServerMinimapIcon> ReadServerMinimapIcons(nint areaInstance)
    {
        var result = new List<ServerMinimapIcon>();
        var serverData = Ptr(areaInstance + Poe2.AreaInstance.ServerDataPtr);
        if (serverData == 0) return result;

        var seenKeys = new HashSet<string>();

        // Fast path: we already found one or more vector offsets for this area.
        if (_serverIconVecOffs.Count > 0)
        {
            foreach (var off in _serverIconVecOffs)
            {
                var batch = new List<ServerMinimapIcon>();
                if (TryReadServerIconsAt(serverData, off, batch))
                {
                    foreach (var icon in batch)
                        if (seenKeys.Add(icon.Key))
                            result.Add(icon);
                }
            }
            if (result.Count > 0) return result;
            _serverIconVecOffs.Clear(); // cached offsets stale, rescan
        }

        // Discover all valid icon vectors inside ServerData and merge them.
        for (var off = 0; off <= Poe2.ServerIcon.ScanSpan; off += 8)
        {
            var batch = new List<ServerMinimapIcon>();
            if (!TryReadServerIconsAt(serverData, off, batch)) continue;
            _serverIconVecOffs.Add(off);
            foreach (var icon in batch)
                if (seenKeys.Add(icon.Key))
                    result.Add(icon);
        }

        return result;
    }

    private bool TryReadServerIconsAt(nint serverData, int off, List<ServerMinimapIcon> result)
    {
        result.Clear();
        var first = Ptr(serverData + off);
        var last = Ptr(serverData + off + 8);
        if (first == 0 || last <= first) return false;

        var span = (long)last - (long)first;
        if (span <= 0 || span > 0x80000 || span % Poe2.ServerIcon.Stride != 0) return false;
        var count = (int)(span / Poe2.ServerIcon.Stride);
        if (count is < 1 or > 4000) return false;

        var buf = new byte[span];
        if (_reader.TryReadBytes(first, buf) != span) return false;

        int? firstX = null;
        var varied = false;
        for (var i = 0; i < count; i++)
        {
            var b = buf.AsSpan(i * Poe2.ServerIcon.Stride, Poe2.ServerIcon.Stride);
            var gx = BitConverter.ToInt32(b.Slice(Poe2.ServerIcon.GridX, 4));
            var gy = BitConverter.ToInt32(b.Slice(Poe2.ServerIcon.GridY, 4));
            if (gx <= 0 || gx > Poe2.ServerIcon.GridLimit || gy <= 0 || gy > Poe2.ServerIcon.GridLimit)
                return false;

            if (firstX is null) firstX = gx;
            else if (gx != firstX) varied = true;

            var id = BitConverter.ToUInt32(b.Slice(Poe2.ServerIcon.ID, 4));
            var name = ReadServerIconName(BitConverter.ToUInt64(b.Slice(Poe2.ServerIcon.RowPtr, 8)));
            var world = new Vector3 { X = gx * Poe2.WorldToGridRatio, Y = gy * Poe2.WorldToGridRatio, Z = 0f };

            result.Add(new ServerMinimapIcon(id, new System.Numerics.Vector2(gx, gy), world, name));
        }

        // Require at least two icons with differing X coordinates to avoid false positives.
        return result.Count >= 2 && varied;
    }

    private string ReadServerIconName(ulong row)
    {
        if (row < 0x100000000 || row > 0x7FFFFFFFFFFF) return string.Empty;
        var strPtr = Ptr((nint)row);
        if (strPtr == 0) return string.Empty;
        var s = _reader.ReadStringUtf16(strPtr, 64);
        if (string.IsNullOrWhiteSpace(s) || s.Any(c => c < ' ' || c >= (char)0x7f))
            s = ReadStdWString(strPtr);
        return s;
    }

    private static PathCell[] BuildLandmarkAnchors(List<(int tx, int ty)> cluster, int tileGridCells)
    {
        if (cluster.Count == 0) return Array.Empty<PathCell>();

        var set = new HashSet<(int tx, int ty)>(cluster);
        var boundary = new List<(int tx, int ty)>();
        foreach (var c in cluster)
        {
            if (!set.Contains((c.tx + 1, c.ty))
                || !set.Contains((c.tx - 1, c.ty))
                || !set.Contains((c.tx, c.ty + 1))
                || !set.Contains((c.tx, c.ty - 1)))
            {
                boundary.Add(c);
            }
        }

        var source = boundary.Count > 0 ? boundary : cluster;
        const int maxAnchors = 256;
        var stride = Math.Max(1, (int)Math.Ceiling(source.Count / (double)maxAnchors));
        var anchors = new List<PathCell>(Math.Min(maxAnchors, source.Count));
        for (var i = 0; i < source.Count && anchors.Count < maxAnchors; i += stride)
        {
            var (tx, ty) = source[i];
            anchors.Add(new PathCell(tx * tileGridCells, ty * tileGridCells));
        }
        return anchors.ToArray();
    }

    /// <summary>
    /// Group same-path tile cells into spatially-disjoint clusters: two cells join when within a
    /// Chebyshev gap of <c>≤ gap</c> tiles (gap=2 bridges a one-tile hole inside a feature while
    /// keeping well-separated copies apart; larger merges more, 0 = only directly-touching cells).
    /// Plain BFS over a cell set — O(tiles) for the small kept-path counts, so a tile type that recurs
    /// across the map yields one cluster per location instead of a single meaningless average.
    /// </summary>
    private static List<List<(int tx, int ty)>> ClusterTiles(List<(int tx, int ty)> cells, int gap)
    {
        var set = new HashSet<(int, int)>(cells);
        var visited = new HashSet<(int, int)>();
        var clusters = new List<List<(int tx, int ty)>>();
        var queue = new Queue<(int, int)>();
        foreach (var start in cells)
        {
            if (!visited.Add(start)) continue;
            var cluster = new List<(int tx, int ty)>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                var (cx, cy) = queue.Dequeue();
                cluster.Add((cx, cy));
                for (var dx = -gap; dx <= gap; dx++)
                    for (var dy = -gap; dy <= gap; dy++)
                    {
                        var nb = (cx + dx, cy + dy);
                        if (set.Contains(nb) && visited.Add(nb)) queue.Enqueue(nb);
                    }
            }
            clusters.Add(cluster);
        }
        return clusters;
    }

    /// <summary>Null for null/empty, else the string — so an empty user label means "surface but use the
    /// path-derived name" rather than showing a blank curated label.</summary>
    private static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private static string LandmarkName(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = slash >= 0 ? path[(slash + 1)..] : path;
        return name.EndsWith(".tdt", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    internal static string? BuiltInLandmarkLabel(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.Contains("bossroom", StringComparison.OrdinalIgnoreCase)
            || path.Contains("boss_room", StringComparison.OrdinalIgnoreCase)
            || path.Contains("bossarena", StringComparison.OrdinalIgnoreCase)
            || path.Contains("boss_arena", StringComparison.OrdinalIgnoreCase))
            return "Boss";
        return null;
    }

    /// <summary>Read the packed walkable grid (one nibble per cell, 2 cells/byte) into a flat 0/1 array.</summary>
    public TerrainData? Terrain(nint areaInstance)
    {
        var terrain = areaInstance + Poe2.AreaInstance.TerrainMetadata;
        var first = Ptr(terrain + Poe2.Terrain.GridWalkableData);
        if (!_reader.TryReadStruct<nint>(terrain + Poe2.Terrain.GridWalkableData + 8, out var last) || last == 0) return null;
        if (!_reader.TryReadStruct<int>(terrain + Poe2.Terrain.BytesPerRow, out var bytesPerRow) || bytesPerRow <= 0 || bytesPerRow > 65536) return null;
        var totalBytes = (long)last - (long)first;
        if (first == 0 || totalBytes <= 0 || totalBytes > 64 * 1024 * 1024) return null;

        var rows = (int)(totalBytes / bytesPerRow);
        var width = bytesPerRow * 2;
        if (rows <= 0 || rows > 65536) return null;

        var raw = new byte[totalBytes];
        if (_reader.TryReadBytes(first, raw) != raw.Length) return null;

        var walk = new byte[width * rows];
        for (var y = 0; y < rows; y++)
        {
            var rowBase = (long)y * bytesPerRow;
            for (var x = 0; x < width; x++)
            {
                var b = raw[rowBase + (x >> 1)];
                var nibble = (x & 1) == 0 ? (b & 0x0F) : (b >> 4);
                walk[y * width + x] = (byte)(nibble != 0 ? 1 : 0);
            }
        }
        return new TerrainData(walk, width, rows, ReadTerrainHeights(terrain, width, rows));
    }

    private TerrainHeights? ReadTerrainHeights(nint terrain, int width, int rows)
    {
        const int maxTiles = 1_000_000;
        if (!_reader.TryReadStruct<long>(terrain + Poe2.Terrain.TotalTiles, out var tilesX)
            || !_reader.TryReadStruct<long>(terrain + Poe2.Terrain.TotalTiles + 8, out var tilesY)
            || !_reader.TryReadStruct<short>(terrain + Poe2.Terrain.TileHeightMultiplier, out var multiplier)
            || tilesX <= 0 || tilesY <= 0 || tilesX > maxTiles || tilesY > maxTiles || tilesX * tilesY > maxTiles
            || Math.Abs(tilesX * Poe2.Terrain.TileGridCells - width) > Poe2.Terrain.TileGridCells
            || Math.Abs(tilesY * Poe2.Terrain.TileGridCells - rows) > Poe2.Terrain.TileGridCells)
            return null;

        var details = Ptr(terrain + Poe2.Terrain.TileDetailsPtr);
        var raw = new byte[tilesX * tilesY * Poe2.TileStructureSize];
        if (details == 0 || _reader.TryReadBytes(details, raw) != raw.Length) return null;

        // Tiles share patches, so an area needs about a thousand small reads instead of one per tile.
        var patches = new Dictionary<nint, sbyte[]?>();
        var tiles = new TerrainHeights.TileRef[tilesX * tilesY];
        for (var i = 0; i < tiles.Length; i++)
        {
            var tile = raw.AsSpan(i * Poe2.TileStructureSize, Poe2.TileStructureSize);
            var address = (nint)BitConverter.ToInt64(tile[Poe2.TileStructure.SubTileDetailsPtr..]);
            if (!patches.TryGetValue(address, out var patch))
                patches[address] = patch = ReadHeightPatch(address);
            tiles[i] = new TerrainHeights.TileRef(
                BitConverter.ToInt16(tile[Poe2.TileStructure.TileHeight..]) * multiplier,
                tile[Poe2.TileStructure.RotationSelector],
                patch);
        }
        return new TerrainHeights((int)tilesX, (int)tilesY, tiles);
    }

    private sbyte[]? ReadHeightPatch(nint address)
    {
        if (address == 0
            || !_reader.TryReadStruct<nint>(address, out var first)
            || !_reader.TryReadStruct<nint>(address + 8, out var last)
            || first == 0) return null;
        var size = (long)last - (long)first;
        if (size is <= 0 or > 4096) return null;
        var data = new byte[size];
        return _reader.TryReadBytes(first, data) == data.Length ? TerrainHeights.DecodePatch(data) : null;
    }

    private readonly List<nint> _mapEls = new();
    private readonly HashSet<nint> _everHidden = new();  // elements observed with visible-bit clear
    private readonly HashSet<nint> _everVisible = new(); // elements observed with visible-bit set
    private nint _mapCacheKey = -1;
    private nint _classifiedLargeEl;
    private nint _classifiedMiniEl;
    private nint _preferredUiAnchor;
    private nint _preferredUiAnchorIgs;
    private nint _directMapContentEl;
    private nint _directMapFrameEl;
    private Poe2UiAnchors.BranchKind _mapProbeHint;
    private Poe2UiAnchors.BranchKind _lootProbeHint;
    private const int PreferredMapScoreThreshold = 4;

    public Poe2UiAnchors.BranchKind MapProbeHint => _mapProbeHint;
    public Poe2UiAnchors.BranchKind LootProbeHint => _lootProbeHint;

    /// <summary>
    /// Map UI state. The MapUiElements (DefaultShift=(0,-20), Zoom=0.5) are discovered once per area
    /// and cached — per frame we only read their flags/shift/zoom (cheap). The game exposes several:
    /// some are always-on, some always-off, and one is the minimap viewport whose visible bit Tab
    /// toggles. We gate "map open" on a *genuine toggler* — an element observed BOTH visible and
    /// hidden — so a permanently-hidden element can't masquerade as the toggle signal (the bug that
    /// pinned this to "closed" once the UI began exposing 4 elements instead of 2). Projection
    /// params (shift/zoom) come from a currently-visible toggler. Until the first toggle is observed
    /// this area, fall back to "more than the always-on baseline visible" (&gt;=2).
    /// </summary>
    public MapUi ReadMap(nint inGameState, nint areaInstance)
        => ReadMaps(inGameState, areaInstance, 0, 0).LargeMap;

    public MapViews ReadMaps(nint inGameState, nint areaInstance, int windowWidth, int windowHeight)
    {
        InvalidateDetachedMapAnchor(inGameState);
        // Viewport path: Tab-open uses corner toggler Shift/Zoom (v1.3.0 / ReadMapState parity).
        var viewport = ReadMapsViewport(inGameState, areaInstance, windowWidth, windowHeight);
        // Direct path: scores GameUi branches for accurate minimap screen rects + element pointers.
        if (TryReadDirectMaps(inGameState, windowWidth, windowHeight, out var direct))
        {
            var directElementsChanged =
                _directMapContentEl != 0
                && (_directMapContentEl != direct.LargeMap.Element
                    || _directMapFrameEl != direct.MiniMap.Element);
            _directMapContentEl = direct.LargeMap.Element;
            _directMapFrameEl = direct.MiniMap.Element;
            if (directElementsChanged)
            {
                InvalidateMapElementDiscovery();
                viewport = ReadMapsViewport(
                    inGameState,
                    areaInstance,
                    windowWidth,
                    windowHeight);
            }
            return MapViewsMerger.Merge(viewport, direct);
        }
        return viewport;
    }

    private nint GetUiRoot(nint inGameState) => UiRootResolver.Resolve(_reader, inGameState);

    private readonly nint[] _uiBranchBuf = new nint[6];

    /// <summary>Parallel UI trees — panel readers must probe every branch (KBM vs controller).</summary>
    public ReadOnlySpan<nint> GetUiBranches(nint inGameState)
        => GetUiBranches(inGameState, Poe2UiAnchors.BranchKind.None);

    public ReadOnlySpan<nint> GetUiBranches(nint inGameState, Poe2UiAnchors.BranchKind probeHint, nint lastSuccessRoot = 0)
    {
        var uiRoot = GetUiRoot(inGameState);
        DiscoverGameUiAnchors(inGameState, out var gameUi, out var controllerGameUi);
        var fixedRoot = Ptr(inGameState + Poe2.InGameState.UiRoot);
        var n = UiBranchCandidates.Fill(
            _uiBranchBuf, gameUi, controllerGameUi, uiRoot, fixedRoot, probeHint, lastSuccessRoot);
        return _uiBranchBuf.AsSpan(0, n);
    }

    /// <summary>Live UiRoot for dev tools; auto-scans InGameState when the hardcoded offset reads 0.</summary>
    public nint ResolveUiRoot()
    {
        if (!TryResolve(out var igs, out _, out _)) return 0;
        return UiRootResolver.Resolve(_reader, igs);
    }

    /// <summary>InGameState offset used for the last successful <see cref="ResolveUiRoot"/> (fixed or discovered).</summary>
    public int UiRootFieldOffset => UiRootResolver.CachedOffset;

    private bool HasMapParentChain(nint importantUi)
    {
        if (importantUi == 0) return false;
        var mapParent = Ptr(importantUi + Poe2.ImportantUi.MapParentPtr);
        if (mapParent == 0) return false;
        var large = Ptr(mapParent + Poe2.MapParent.LargeMapPtr);
        var mini = Ptr(mapParent + Poe2.MapParent.MiniMapPtr);
        return large != 0 && mini != 0 && large != mini;
    }

    private void SyncPreferredUiAnchor(nint inGameState)
    {
        if (_preferredUiAnchorIgs != inGameState)
        {
            _preferredUiAnchor = 0;
            _preferredUiAnchorIgs = 0;
        }
    }

    private void InvalidateDetachedMapAnchor(nint inGameState)
    {
        SyncPreferredUiAnchor(inGameState);
        if (_preferredUiAnchor == 0)
            return;

        DiscoverGameUiAnchors(inGameState, out var gameUi, out var controllerGameUi);
        var uiRoot = GetUiRoot(inGameState);
        var fixedRoot = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (_preferredUiAnchor == inGameState
            || UiBranchCandidates.IsCurrentRoot(
                _preferredUiAnchor,
                gameUi,
                controllerGameUi,
                uiRoot,
                fixedRoot))
        {
            return;
        }

        _preferredUiAnchor = 0;
        _preferredUiAnchorIgs = 0;
        _mapProbeHint = Poe2UiAnchors.BranchKind.None;
        InvalidateMapElementDiscovery();
    }

    private void InvalidateMapElementDiscovery()
    {
        _mapCacheKey = -1;
        _mapEls.Clear();
        _everHidden.Clear();
        _everVisible.Clear();
        _classifiedLargeEl = 0;
        _classifiedMiniEl = 0;
    }

    private void RememberPreferredUiAnchor(nint inGameState, nint anchor, int score)
    {
        if (anchor == 0 || score < PreferredMapScoreThreshold) return;
        _preferredUiAnchor = anchor;
        _preferredUiAnchorIgs = inGameState;
        DiscoverGameUiAnchors(inGameState, out var gameUi, out var controllerGameUi);
        var kind = UiBranchCandidates.BranchForRoot(anchor, gameUi, controllerGameUi);
        if (kind != Poe2UiAnchors.BranchKind.None)
            _mapProbeHint = kind;
    }

    /// <summary>Active GameUi / GameUiController branch — much smaller than the full InGameState UiRoot on KBM.</summary>
    internal nint PreferredUiScanRoot(nint inGameState)
    {
        SyncPreferredUiAnchor(inGameState);
        if (_preferredUiAnchor != 0) return _preferredUiAnchor;
        foreach (var root in GetUiBranches(inGameState, _mapProbeHint))
        {
            if (root != 0) return root;
        }
        return 0;
    }

    private static bool TryAddUniqueAnchor(Span<nint> anchors, ref int count, nint anchor)
    {
        if (anchor == 0) return false;
        for (var j = 0; j < count; j++)
        {
            if (anchors[j] == anchor) return false;
        }
        anchors[count++] = anchor;
        return true;
    }

    /// <summary>Locate GameUi / GameUiController UiRootStruct managers (atlas/map HUD anchors).</summary>
    private void DiscoverGameUiAnchors(nint inGameState, out nint gameUi, out nint controllerGameUi)
    {
        gameUi = Ptr(inGameState + Poe2.InGameState.KeyboardUiRootStructPtr);
        controllerGameUi = Ptr(inGameState + Poe2.InGameState.GamepadUiRootStructPtr);
        if (LooksLikeUiManager(gameUi) || LooksLikeUiManager(controllerGameUi))
            return;

        gameUi = controllerGameUi = 0;
        var uiRootStruct = Ptr(inGameState + Poe2.InGameState.KeyboardUiRootStructPtr);
        if (uiRootStruct != 0)
        {
            gameUi = Ptr(uiRootStruct + Poe2.UiRootStruct.GameUiPtr);
            controllerGameUi = Ptr(uiRootStruct + Poe2.UiRootStruct.GameUiControllerPtr);
            if (HasMapParentChain(gameUi) || HasMapParentChain(controllerGameUi)) return;
        }

        for (var o = 0; o < 0x2000; o += 8)
        {
            var s = Ptr(inGameState + o);
            if (s == 0) continue;
            var g = Ptr(s + Poe2.UiRootStruct.GameUiPtr);
            var c = Ptr(s + Poe2.UiRootStruct.GameUiControllerPtr);
            if (gameUi == 0 && (HasMapParentChain(g) || LooksLikeUiManager(g))) gameUi = g != 0 ? g : s;
            if (controllerGameUi == 0 && (HasMapParentChain(c) || LooksLikeUiManager(c))) controllerGameUi = c != 0 ? c : s;
            if (gameUi != 0 && controllerGameUi != 0) return;
        }

        for (var o = 0; o < 0x3000; o += 8)
        {
            var p = Ptr(inGameState + o);
            if (!HasMapParentChain(p) && !LooksLikeUiManager(p)) continue;
            if (gameUi == 0) gameUi = p;
            else if (controllerGameUi == 0 && p != gameUi) controllerGameUi = p;
            if (gameUi != 0 && controllerGameUi != 0) break;
        }
    }

    private bool LooksLikeUiManager(nint el)
    {
        if (el == 0) return false;
        var first = Ptr(el + Poe2.UiElement.Children);
        if (first == 0) return false;
        if (!_reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last)) return false;
        var n = ((long)last - (long)first) / 8;
        return n is > 0 and <= 5000;
    }

    private bool TryReadDirectMaps(nint inGameState, int windowWidth, int windowHeight, out MapViews maps)
    {
        maps = default;
        SyncPreferredUiAnchor(inGameState);

        if (_preferredUiAnchor != 0
            && TryReadMapsFromImportantUi(_preferredUiAnchor, windowWidth, windowHeight, out var cached)
            && ScoreMapViews(cached) >= PreferredMapScoreThreshold)
        {
            maps = cached;
            return true;
        }

        DiscoverGameUiAnchors(inGameState, out var gameUi, out var controllerGameUi);
        var uiRoot = GetUiRoot(inGameState);
        var fixedRoot = Ptr(inGameState + Poe2.InGameState.UiRoot);

        Span<nint> bases = stackalloc nint[6];
        var baseCount = UiBranchCandidates.Fill(
            bases, gameUi, controllerGameUi, uiRoot, fixedRoot, _mapProbeHint,
            _preferredUiAnchorIgs == inGameState ? _preferredUiAnchor : 0);
        TryAddUniqueAnchor(bases, ref baseCount, inGameState);

        MapViews best = default;
        var bestScore = -1;
        nint bestAnchor = 0;
        for (var i = 0; i < baseCount; i++)
        {
            var baseAddr = bases[i];
            if (!TryReadMapsFromImportantUi(baseAddr, windowWidth, windowHeight, out var candidate))
                continue;

            var score = ScoreMapViews(candidate);
            if (score <= bestScore) continue;
            best = candidate;
            bestScore = score;
            bestAnchor = baseAddr;
        }

        if (bestScore < 0) return false;
        RememberPreferredUiAnchor(inGameState, bestAnchor, bestScore);
        maps = best;
        return true;
    }

    /// <summary>Rank a direct-read map pair so we pick the UI tree that actually shows the minimap / overlay map.</summary>
    private static int ScoreMapViews(MapViews views)
    {
        var score = 0;
        if (views.LargeMap.Element != 0)
        {
            if (views.LargeMap.IsVisible) score += 8;
            if (views.LargeMap.HasScreenRect) score += 2;
        }
        if (views.MiniMap.Element != 0)
        {
            if (views.MiniMap.IsVisible) score += 4;
            if (views.MiniMap.HasScreenRect) score += 1;
        }
        return score;
    }

    private bool TryReadMapsFromImportantUi(nint importantUi, int windowWidth, int windowHeight, out MapViews maps)
    {
        maps = default;
        var mapParent = Ptr(importantUi + Poe2.ImportantUi.MapParentPtr);
        if (mapParent == 0) return false;

        var mapContent = Ptr(mapParent + Poe2.MapParent.LargeMapPtr);
        var minimapFrame = Ptr(mapParent + Poe2.MapParent.MiniMapPtr);
        if (mapContent == 0 || minimapFrame == 0 || mapContent == minimapFrame) return false;

        // Standalone live layout: +0x28 is the shared MapUiElement carrying Shift/Zoom and its live
        // screen anchor; +0x30 is an ordinary 402x402 UiElement that frames the corner minimap.
        // Tab-open shows the content and hides the frame, while Tab-closed does the inverse.
        if (!TryReadMapElementUi(mapContent, windowWidth, windowHeight, out var content)) return false;
        if (!TryReadPlainUiElement(minimapFrame, windowWidth, windowHeight, out var frame)) return false;
        var visibility = MapViewportLogic.ResolveSharedMapVisibility(content.IsVisible, frame.IsVisible);
        var large = content with { IsVisible = visibility.LargeVisible };
        var mini = content with
        {
            IsVisible = visibility.MiniVisible,
            Element = minimapFrame,
            CenterX = frame.CenterX,
            CenterY = frame.CenterY,
            Width = frame.Width,
            Height = frame.Height,
            PositionX = frame.PositionX,
            PositionY = frame.PositionY,
            LocalScaleMultiplier = frame.LocalScaleMultiplier,
            ScaleIndex = frame.ScaleIndex,
            HasScreenRect = frame.HasScreenRect,
        };
        maps = new MapViews(large, mini);
        return true;
    }

    /// <summary>Human-readable dump of every candidate UI branch's map read — for diagnosing why the
    /// map overlay doesn't draw (e.g. controller GameUiController vs keyboard GameUi).</summary>
    public string MapDiagnostics(nint inGameState, int windowWidth, int windowHeight)
    {
        var sb = new System.Text.StringBuilder();
        var uiRoot = GetUiRoot(inGameState);
        var uiRootFixed = Ptr(inGameState + Poe2.InGameState.UiRoot);
        var uiRootStruct = Ptr(inGameState + Poe2.InGameState.UiRootStructPtr);
        DiscoverGameUiAnchors(inGameState, out var gameUi, out var controllerGameUi);

        sb.Append($"igs=0x{inGameState:X} uiRoot=0x{uiRoot:X}(+0x{UiRootResolver.CachedOffset:X},fixed=0x{uiRootFixed:X}) "
                + $"uiRootStruct=0x{uiRootStruct:X} gameUi=0x{gameUi:X} ctrlUi=0x{controllerGameUi:X} "
                + $"mapProbeHint={_mapProbeHint}; ");

        var probeRoots = GetUiBranches(inGameState, _mapProbeHint,
            _preferredUiAnchorIgs == inGameState ? _preferredUiAnchor : 0);
        for (var i = 0; i < probeRoots.Length; i++)
        {
            var b = probeRoots[i];
            var name = b == controllerGameUi ? "ctrl"
                : b == gameUi ? "kbm"
                : b == uiRoot ? "root"
                : b == uiRootFixed ? "fixed"
                : b == inGameState ? "igs"
                : $"b{i}";
            if (b == 0) { sb.Append($"[{name}:null] "); continue; }
            var mapParent = Ptr(b + Poe2.ImportantUi.MapParentPtr);
            if (mapParent == 0) { sb.Append($"[{name}:noMapParent] "); continue; }
            var contentPtr = Ptr(mapParent + Poe2.MapParent.LargeMapPtr);
            var framePtr = Ptr(mapParent + Poe2.MapParent.MiniMapPtr);
            MapUi content = default, frame = default;
            var contentOk = contentPtr != 0 && TryReadMapElementUi(contentPtr, windowWidth, windowHeight, out content);
            var frameOk = framePtr != 0 && TryReadPlainUiElement(framePtr, windowWidth, windowHeight, out frame);
            sb.Append($"[{name}: C{(contentOk ? $"(vis={content.IsVisible},anchor={content.CenterX:F0},{content.CenterY:F0})" : "x")} "
                    + $"F{(frameOk ? $"(vis={frame.IsVisible},rect={frame.HasScreenRect},{frame.Width:F0}x{frame.Height:F0})" : "x")}] ");
        }
        sb.Append($"preferred=0x{_preferredUiAnchor:X} discoveredEls={_mapEls.Count} largeEl=0x{_classifiedLargeEl:X} miniEl=0x{_classifiedMiniEl:X}");
        return sb.ToString();
    }

    private void ObserveMapVisibility(MapUi ui)
    {
        if (ui.Element == 0) return;
        if (ui.IsVisible) _everVisible.Add(ui.Element);
        else _everHidden.Add(ui.Element);
    }

    private static float MapArea(MapUi ui)
    {
        var width = float.IsFinite(ui.Width) && ui.Width > 0f ? ui.Width : 1f;
        var height = float.IsFinite(ui.Height) && ui.Height > 0f ? ui.Height : 1f;
        return width * height;
    }

    private bool TryReadMapElementUi(nint el, int windowWidth, int windowHeight, out MapUi ui)
    {
        ui = default;
        if (!_reader.TryReadStruct<float>(el + Poe2.MapUiElement.DefaultShift, out var dsx)) return false;
        if (!_reader.TryReadStruct<float>(el + Poe2.MapUiElement.DefaultShift + 4, out var dsy)) return false;
        if (MathF.Abs(dsx) > 0.001f || MathF.Abs(dsy + 20f) > 0.001f) return false;
        _reader.TryReadStruct<float>(el + Poe2.MapUiElement.Shift, out var shiftX);
        _reader.TryReadStruct<float>(el + Poe2.MapUiElement.Shift + 4, out var shiftY);
        _reader.TryReadStruct<float>(el + Poe2.MapUiElement.Zoom, out var zoom);
        if (!float.IsFinite(zoom) || zoom is <= 0.05f or >= 8f) return false;
        _reader.TryReadStruct<float>(el + Poe2.UiElement.SizeW, out var width);
        _reader.TryReadStruct<float>(el + Poe2.UiElement.SizeH, out var height);
        _reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos, out var relX);
        _reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos + 4, out var relY);
        _reader.TryReadStruct<float>(el + Poe2.UiElement.LocalScaleMultiplier, out var localScaleMultiplier);
        _reader.TryReadStruct<byte>(el + Poe2.UiElement.ScaleIndex, out var scaleIndex);
        if (!float.IsFinite(localScaleMultiplier) || localScaleMultiplier <= 0f) localScaleMultiplier = 1f;

        var positionX = relX;
        var positionY = relY;
        var screenWidth = width;
        var screenHeight = height;
        var hasScreenRect = false;
        if (windowWidth > 0 && windowHeight > 0 &&
            TryResolveMapUiScreenRect(el, windowHeight, out var sx, out var sy, out var sw, out var sh))
        {
            positionX = sx;
            positionY = sy;
            screenWidth = sw;
            screenHeight = sh;
            hasScreenRect = true;
        }

        ui = new MapUi(
            IsVisible(el),
            shiftX,
            shiftY,
            dsx,
            dsy,
            zoom,
            el,
            positionX + screenWidth * 0.5f,
            positionY + screenHeight * 0.5f,
            screenWidth,
            screenHeight,
            positionX,
            positionY,
            localScaleMultiplier,
            scaleIndex,
            hasScreenRect);
        return true;
    }

    private bool TryReadPlainUiElement(nint el, int windowWidth, int windowHeight, out MapUi ui)
    {
        ui = default;
        if (el == 0) return false;
        if (!_reader.TryReadStruct<float>(el + Poe2.UiElement.SizeW, out var width)) return false;
        if (!_reader.TryReadStruct<float>(el + Poe2.UiElement.SizeH, out var height)) return false;
        _reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos, out var relX);
        _reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos + 4, out var relY);
        _reader.TryReadStruct<float>(el + Poe2.UiElement.LocalScaleMultiplier, out var localScaleMultiplier);
        _reader.TryReadStruct<byte>(el + Poe2.UiElement.ScaleIndex, out var scaleIndex);
        if (!float.IsFinite(localScaleMultiplier) || localScaleMultiplier <= 0f) localScaleMultiplier = 1f;

        var positionX = relX;
        var positionY = relY;
        var screenWidth = width;
        var screenHeight = height;
        var hasScreenRect = false;
        if (windowWidth > 0 && windowHeight > 0 &&
            TryResolveMapUiScreenRect(el, windowHeight, out var sx, out var sy, out var sw, out var sh))
        {
            positionX = sx;
            positionY = sy;
            screenWidth = sw;
            screenHeight = sh;
            hasScreenRect = true;
        }

        ui = new MapUi(
            IsVisible(el),
            0f,
            0f,
            0f,
            0f,
            1f,
            el,
            positionX + screenWidth * 0.5f,
            positionY + screenHeight * 0.5f,
            screenWidth,
            screenHeight,
            positionX,
            positionY,
            localScaleMultiplier,
            scaleIndex,
            hasScreenRect);
        return true;
    }

    /// <summary>
    /// Resolve map HUD geometry with the live PoE2 rule: sum RelativePos through the parent chain,
    /// then apply the global height-based UI scale. The generic mixed ScaleIndex resolver applies an
    /// extra ultrawide cull to this tree and moves the 3440x1440 Tab anchor hundreds of pixels right.
    /// </summary>
    private bool TryResolveMapUiScreenRect(
        nint el,
        int windowHeight,
        out float x,
        out float y,
        out float width,
        out float height)
    {
        x = y = width = height = 0f;
        if (el == 0 || windowHeight <= 0) return false;

        var current = el;
        var visited = new HashSet<nint>();
        while (current != 0 && visited.Count < 32 && visited.Add(current))
        {
            if (!_reader.TryReadStruct<float>(current + Poe2.UiElement.RelativePos, out var relativeX))
                return false;
            if (!_reader.TryReadStruct<float>(current + Poe2.UiElement.RelativePos + 4, out var relativeY))
                return false;
            x += relativeX;
            y += relativeY;

            var parent = Ptr(current + Poe2.UiElement.Parent);
            if (parent == 0 || parent == current) break;
            current = parent;
        }

        if (!_reader.TryReadStruct<float>(el + Poe2.UiElement.SizeW, out width)) return false;
        if (!_reader.TryReadStruct<float>(el + Poe2.UiElement.SizeH, out height)) return false;
        var uiScale = windowHeight / 1600f;
        x *= uiScale;
        y *= uiScale;
        width *= uiScale;
        height *= uiScale;
        return float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(width) && float.IsFinite(height);
    }

    private readonly record struct UiElementSnapshot(
        float RelX,
        float RelY,
        float PosModX,
        float PosModY,
        float Width,
        float Height,
        float LocalScaleMultiplier,
        byte ScaleIndex,
        uint Flags,
        nint Parent);

    private bool TryReadUiElementSnapshot(nint el, out UiElementSnapshot snap)
    {
        snap = default;
        if (!_reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos, out var relX)) return false;
        if (!_reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos + 4, out var relY)) return false;
        _reader.TryReadStruct<float>(el + Poe2.UiElement.PositionModifier, out var posModX);
        _reader.TryReadStruct<float>(el + Poe2.UiElement.PositionModifier + 4, out var posModY);
        _reader.TryReadStruct<float>(el + Poe2.UiElement.SizeW, out var width);
        _reader.TryReadStruct<float>(el + Poe2.UiElement.SizeH, out var height);
        _reader.TryReadStruct<float>(el + Poe2.UiElement.LocalScaleMultiplier, out var localScaleMultiplier);
        _reader.TryReadStruct<byte>(el + Poe2.UiElement.ScaleIndex, out var scaleIndex);
        _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags);
        var parent = Ptr(el + Poe2.UiElement.Parent);
        if (!float.IsFinite(localScaleMultiplier) || localScaleMultiplier <= 0f) localScaleMultiplier = 1f;
        snap = new UiElementSnapshot(relX, relY, posModX, posModY, width, height, localScaleMultiplier, scaleIndex, flags, parent);
        return true;
    }

    private bool TryResolveUiScreenRect(
        nint el,
        int windowWidth,
        int windowHeight,
        out float x,
        out float y,
        out float width,
        out float height,
        out float localScaleMultiplier,
        out byte scaleIndex)
    {
        x = y = width = height = 0f;
        localScaleMultiplier = 1f;
        scaleIndex = 0;

        var visited = new HashSet<nint>();
        if (!TryResolveUiUnscaledPosition(el, windowWidth, windowHeight, visited, 0, out var ux, out var uy, out var snap))
            return false;

        var (scaleX, scaleY) = UiScale(snap.ScaleIndex, snap.LocalScaleMultiplier, windowWidth, windowHeight);
        var cull = GameCull(windowWidth, windowHeight);
        x = ux * scaleX + cull;
        y = uy * scaleY;
        width = snap.Width * scaleX;
        height = snap.Height * scaleY;
        localScaleMultiplier = snap.LocalScaleMultiplier;
        scaleIndex = snap.ScaleIndex;
        return float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(width) && float.IsFinite(height);
    }

    private bool TryResolveUiUnscaledPosition(
        nint el,
        int windowWidth,
        int windowHeight,
        HashSet<nint> visited,
        int depth,
        out float x,
        out float y,
        out UiElementSnapshot snap)
    {
        x = y = 0f;
        snap = default;
        if (el == 0 || depth > 32 || !visited.Add(el)) return false;
        if (!TryReadUiElementSnapshot(el, out snap)) return false;

        var parent = snap.Parent;
        if (parent == 0 || parent == el)
        {
            x = snap.RelX;
            y = snap.RelY;
            return true;
        }

        if (!TryResolveUiUnscaledPosition(parent, windowWidth, windowHeight, visited, depth + 1, out var parentX, out var parentY, out var parentSnap))
        {
            x = snap.RelX;
            y = snap.RelY;
            return true;
        }

        if ((snap.Flags & (1u << Poe2.UiElement.FlagModifyPositionBit)) != 0)
        {
            parentX += parentSnap.PosModX;
            parentY += parentSnap.PosModY;
        }

        if (parentSnap.ScaleIndex == snap.ScaleIndex &&
            MathF.Abs(parentSnap.LocalScaleMultiplier - snap.LocalScaleMultiplier) < 0.0001f)
        {
            x = parentX + snap.RelX;
            y = parentY + snap.RelY;
            return true;
        }

        var (parentScaleX, parentScaleY) = UiScale(parentSnap.ScaleIndex, parentSnap.LocalScaleMultiplier, windowWidth, windowHeight);
        var (myScaleX, myScaleY) = UiScale(snap.ScaleIndex, snap.LocalScaleMultiplier, windowWidth, windowHeight);
        if (myScaleX <= 0f || myScaleY <= 0f) return false;
        x = parentX * parentScaleX / myScaleX + snap.RelX;
        y = parentY * parentScaleY / myScaleY + snap.RelY;
        return true;
    }

    private static (float X, float Y) UiScale(byte scaleIndex, float multiplier, int windowWidth, int windowHeight)
    {
        multiplier = float.IsFinite(multiplier) && multiplier > 0f ? multiplier : 1f;
        var cull = GameCull(windowWidth, windowHeight);
        var widthScale = MathF.Max(1f, windowWidth - cull - cull) / 2560f;
        var heightScale = MathF.Max(1f, windowHeight) / 1600f;
        return scaleIndex switch
        {
            1 => (widthScale * multiplier, widthScale * multiplier),
            2 => (heightScale * multiplier, heightScale * multiplier),
            3 => (widthScale * multiplier, heightScale * multiplier),
            _ => (multiplier, multiplier),
        };
    }

    private static float GameCull(int windowWidth, int windowHeight)
        => MathF.Max(0f, (windowWidth - windowHeight * (2560f / 1600f)) * 0.5f);

    /// <summary>Element visibility through its parent chain (0x0B of Flags on every UiElement).</summary>
    public bool IsVisible(nint element)
    {
        var el = element;
        var visited = 0;
        while (el != 0 && visited++ < 64)
        {
            if (!_reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var flags)) return false;
            if ((flags & (1u << Poe2.UiElement.FlagVisibleBit)) == 0) return false;
            if (!_reader.TryReadStruct<nint>(el + Poe2.UiElement.Parent, out var parent)) break;
            if (parent == el) break;
            el = parent;
        }
        return true;
    }

    // ── internals ───────────────────────────────────────────────────────────

    /// <summary>RENDER-RATE live read of one already-known monster's world position + HP, reusing the
    /// component addresses cached by the last <see cref="Entities"/> walk (no component re-resolve, no map
    /// re-enumeration). This is what lets HP bars track a moving monster smoothly at the full frame rate
    /// while the expensive entity enumeration stays at world rate. Two tiny reads (12-byte position, 8-byte
    /// vital). Returns false if the entity isn't in the current area's cache or the position read fails.</summary>
    public bool TryLiveBar(nint entity, out Vector3 world, out int hpCur, out int hpMax, out int esCur, out int esMax)
    {
        world = default; hpCur = 0; hpMax = 0; esCur = 0; esMax = 0;
        var render = OwnComponent(_renderAddr, entity, "Render", Poe2.Render.Owner);
        if (render == 0) return false;
        if (!_reader.TryReadStruct<Vector3>(render + Poe2.Render.CurrentWorldPosition, out world)) return false;
        var life = OwnComponent(_lifeAddr, entity, "Life", Poe2.Life.Owner);
        if (life != 0 && _reader.TryReadStruct<VitalStruct>(life + _healthOff, out var v))
        {
            hpCur = v.Current;
            hpMax = v.Max;
        }
        if (_esOffKnown && life != 0
            && _reader.TryReadStruct<VitalStruct>(life + _esOff, out var es) && es.LooksValid())
        {
            esCur = es.Current;
            esMax = es.Max;
        }
        return true;
    }

    /// <summary>
    /// A cached component, looked up again once it belongs to something else. The game reuses the memory of monsters that
    /// are gone, and this reader does not walk the entity list, so nothing else would tell it.
    /// </summary>
    private nint OwnComponent(Dictionary<nint, nint> cache, nint entity, string name, int owner)
    {
        if (cache.TryGetValue(entity, out var component) && component != 0 && Ptr(component + owner) == entity) return component;
        return cache[entity] = ResolveComponent(entity, name);
    }

    /// <summary>Health and energy shield of one monster now.</summary>
    public readonly record struct LiveHealth(int Health, int MaxHealth, int Shield, int MaxShield);

    /// <summary>Life component of an entity, for <see cref="ReadHealth"/>.</summary>
    public nint LifeOf(nint entity) => entity == 0 ? 0 : OwnComponent(_lifeAddr, entity, "Life", Poe2.Life.Owner);

    /// <summary>
    /// Reads a monster's health with a single read and no shared state, so a drawing thread can call it every frame with its
    /// own reader. Null when the component is not this entity's any more.
    /// </summary>
    public LiveHealth? ReadHealth(MemoryReader reader, nint entity, nint life)
    {
        if (entity == 0 || life == 0) return null;
        var (health, shield) = (_healthOff, _esOffKnown ? _esOff : _healthOff);
        var length = Math.Max(health, shield) + Math.Max(Poe2.Vital.Max, Poe2.Vital.Current) + 4;
        if (length > 4096) return null;
        Span<byte> bytes = stackalloc byte[length];
        if (reader.TryReadBytes(life, bytes) != length || (nint)BitConverter.ToInt64(bytes[Poe2.Life.Owner..]) != entity) return null;
        var (cur, max) = (BitConverter.ToInt32(bytes[(health + Poe2.Vital.Current)..]), BitConverter.ToInt32(bytes[(health + Poe2.Vital.Max)..]));
        if (max is <= 0 or > 2_000_000_000) return null;
        if (!_esOffKnown) return new(cur, max, 0, 0);
        return new(cur, max, Math.Max(0, BitConverter.ToInt32(bytes[(shield + Poe2.Vital.Current)..])), Math.Max(0, BitConverter.ToInt32(bytes[(shield + Poe2.Vital.Max)..])));
    }

    private Vector3? EntityWorld(nint entity)
    {
        if (!_renderAddr.TryGetValue(entity, out var render))
        {
            render = ResolveComponent(entity, "Render");
            _renderAddr[entity] = render; // cache even if 0, to avoid re-walking
        }
        if (render == 0) return null;
        if (!_reader.TryReadStruct<Vector3>(render + Poe2.Render.CurrentWorldPosition, out var w)) return null;
        return w;
    }

    /// <summary>Camera and player as they are at one moment.</summary>
    public readonly record struct LiveView(float[] Camera, Vector3 World, float TerrainHeight)
    {
        public System.Numerics.Vector2 Grid => new(World.X / Poe2.WorldToGridRatio, World.Y / Poe2.WorldToGridRatio);
    }

    /// <summary>One entity as it is at one moment.</summary>
    /// <param name="Head">World height of the top of the model.</param>
    public readonly record struct LivePosition(Vector3 World, float TerrainHeight, float Head)
    {
        public System.Numerics.Vector2 Grid => new(World.X / Poe2.WorldToGridRatio, World.Y / Poe2.WorldToGridRatio);
    }

    /// <summary>Render component of an entity, for <see cref="ReadView"/>. 0 when there is none.</summary>
    public nint RenderOf(nint entity)
    {
        if (entity == 0) return 0;
        EntityWorld(entity); // fills the cache
        return _renderAddr.GetValueOrDefault(entity);
    }

    /// <summary>Few reads and no shared state, so a drawing thread can call it every frame with its own reader.</summary>
    public static LiveView? ReadView(MemoryReader reader, nint inGameState, nint playerRender)
    {
        if (playerRender == 0 || ReadCamera(reader, inGameState) is not { } camera
            || !reader.TryReadStruct<Vector3>(playerRender + Poe2.Render.CurrentWorldPosition, out var world)
            || !reader.TryReadStruct<float>(playerRender + Poe2.Render.TerrainHeight, out var height)) return null;
        return float.IsFinite(world.X + world.Y + world.Z) && MathF.Abs(height) < 100000f
            ? new LiveView(camera, world, height) : null;
    }

    /// <summary>
    /// Where an entity is right now, with a single read. Like <see cref="ReadView"/> it has no shared state. Null when the
    /// component is not this entity's any more (it died or left and the game reused the memory).
    /// </summary>
    public static LivePosition? ReadPosition(MemoryReader reader, nint entity, nint render)
    {
        if (entity == 0 || render == 0) return null;
        var length = Math.Max(Math.Max(Poe2.Render.TerrainHeight + 4, Poe2.Render.CurrentWorldPosition + 12), Poe2.Render.ModelBounds + 12);
        if (length > 4096) return null;
        Span<byte> bytes = stackalloc byte[length];
        if (reader.TryReadBytes(render, bytes) != length
            || (nint)BitConverter.ToInt64(bytes[Poe2.Render.Owner..]) != entity) return null;
        var x = BitConverter.ToSingle(bytes[Poe2.Render.CurrentWorldPosition..]);
        var y = BitConverter.ToSingle(bytes[(Poe2.Render.CurrentWorldPosition + 4)..]);
        var z = BitConverter.ToSingle(bytes[(Poe2.Render.CurrentWorldPosition + 8)..]);
        var height = BitConverter.ToSingle(bytes[Poe2.Render.TerrainHeight..]);
        var half = BitConverter.ToSingle(bytes[(Poe2.Render.ModelBounds + 8)..]);
        return float.IsFinite(x + y + z) && MathF.Abs(height) < 100000f
            ? new LivePosition(new Vector3 { X = x, Y = y, Z = z }, height, half is > 0f and < 2000f ? z - half : z) : null;
    }

    private float? EntityTerrainHeight(nint entity)
    {
        if (!_renderAddr.TryGetValue(entity, out var render))
        {
            render = ResolveComponent(entity, "Render");
            _renderAddr[entity] = render;
        }
        if (render == 0) return null;
        if (!_reader.TryReadStruct<float>(render + Poe2.Render.TerrainHeight, out var h)) return null;
        return float.IsFinite(h) && MathF.Abs(h) < 100000f ? h : null;
    }


    public bool TryLiveGrid(nint entity, out System.Numerics.Vector2 grid)
    {
        grid = default;
        var world = EntityWorld(entity);
        if (world is not { } w) return false;
        grid = new System.Numerics.Vector2(w.X / Poe2.WorldToGridRatio, w.Y / Poe2.WorldToGridRatio);
        return true;
    }

    private System.Numerics.Vector2? EntityGrid(nint entity)
        => EntityWorld(entity) is { } w ? new System.Numerics.Vector2(w.X / Poe2.WorldToGridRatio, w.Y / Poe2.WorldToGridRatio) : null;

    /// <summary>
    /// Fallback world-position discovery for entities whose Render component is missing or invalid
    /// (common for sleeping/far entities). Scans each component pointer in the entity's component
    /// list for a pair of floats that look like plausible world X/Y coordinates. This mirrors the
    /// recovery strategy used by other PoE2 readers and lets us show/navigate to targets before the
    /// client wakes them up.
    /// </summary>
    private bool TryFindWorldCoordInComponents(nint entity, out Vector3 world)
    {
        world = default;
        if (!_reader.TryReadStruct<StdVector>(entity + Poe2.Entity.ComponentList, out var compList)) return false;
        var compCount = ((long)compList.Last - (long)compList.First) / 8;
        if (compCount is <= 0 or > 256) return false;

        const int scanBytes = 0x600;
        Span<byte> buf = stackalloc byte[scanBytes];
        for (long i = 0; i < compCount; i++)
        {
            var comp = Ptr(compList.First + (nint)(i * 8));
            if (comp == 0) continue;
            if (_reader.TryReadBytes(comp, buf) < scanBytes) continue;

            for (var off = 0; off + 12 <= scanBytes; off += 4)
            {
                var x = BitConverter.ToSingle(buf.Slice(off, 4));
                var y = BitConverter.ToSingle(buf.Slice(off + 4, 4));
                var z = BitConverter.ToSingle(buf.Slice(off + 8, 4));
                if (!IsPlausibleWorldCoord(x) || !IsPlausibleWorldCoord(y)) continue;
                if (!float.IsFinite(z) || MathF.Abs(z) > 500f) continue;
                world = new Vector3 { X = x, Y = y, Z = z };
                return true;
            }
        }
        return false;
    }

    private static bool IsPlausibleWorldCoord(float f)
        => float.IsFinite(f) && MathF.Abs(f) is >= 50f and <= 100000f;

    /// <summary>Chest opened state. The 2026-06-06 patch INVERTED this flag: Chest +0x168 is now 0
    /// while closed/openable and non-zero once opened/used (was the reverse). Validated live by diffing
    /// one rare chest closed-vs-opened — only +0x168 flipped (0→1; loot/interaction pointers nulled).
    /// A read failure returns not-opened (i.e. shows the chest): for chests, over-showing is far safer
    /// than silently hiding a real one — which is exactly the bug this flip caused.</summary>
    private bool ReadChestOpened(nint entity)
    {
        if (!_chestAddr.TryGetValue(entity, out var c)) { c = ResolveComponent(entity, "Chest"); _chestAddr[entity] = c; }
        if (c == 0) return false;
        return _reader.TryReadStruct<byte>(c + Poe2.ChestComponent.OpenState, out var b) && b != 0;
    }

    /// <summary>WorldToScreen matrix (16 floats, row-major) from Camera@InGameState+0x368. Null if unavailable.</summary>
    public float[]? CameraMatrix(nint inGameState) => ReadCamera(_reader, inGameState);

    /// <summary>The camera as it is right now, for drawing threads with their own reader.</summary>
    public static float[]? ReadCamera(MemoryReader reader, nint inGameState)
    {
        if (inGameState == 0 || !reader.TryReadStruct<nint>(inGameState + Poe2.InGameState.Camera, out var camera) || camera == 0)
            return null;
        var matrix = new float[16];
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(matrix.AsSpan());
        return reader.TryReadBytes(camera + Poe2.Camera.WorldToScreenMatrix, bytes) == bytes.Length ? matrix : null;
    }

    private EntityCategory Categorize(nint entity)
    {
        if (_category.TryGetValue(entity, out var c)) return c;
        var meta = ReadMetadata(entity);
        _meta[entity] = meta;
        c = meta switch
        {
            // NPCs FIRST: friendly NPCs (Alva, vendors…) live under "Metadata/Monsters/NPC/…", so the
            // "/NPC/" check must precede "/Monsters/" or they'd be miscategorized as combat monsters
            // (and a Unique-rarity NPC would draw the enemy unique star). "/NPC/" is the NPC marker.
            _ when meta.Contains("/NPC/", StringComparison.Ordinal)         => EntityCategory.Npc,
            // Real combat monsters only — exclude on-death/aura effect carriers (MonsterMods),
            // player/ally summons, and invisible effect daemons. Those clutter the map and aren't
            // fight targets. (Friendly/hostile is applied at draw time via Positioned.Reaction.)
            _ when meta.Contains("/Monsters/", StringComparison.Ordinal) && IsNonCombat(meta) => EntityCategory.Other,
            _ when meta.Contains("/Monsters/", StringComparison.Ordinal)   => EntityCategory.Monster,
            _ when meta.Contains("/Characters/", StringComparison.Ordinal)  => EntityCategory.Player,
            // Real chests only — exclude breakable props (urns/vases/pots/etc.) under /Chests/.
            // Live metadata is lowercase (Metadata/chests/…); case-sensitive matching mislabels them as
            // Other, which ImportantOnly then treats as trash and hides from the map.
            _ when IsChestMetadata(meta) && IsBreakableProp(meta) => EntityCategory.Other,
            _ when IsChestMetadata(meta)                               => EntityCategory.Chest,
            _ when meta.Contains("Transition", StringComparison.Ordinal)    => EntityCategory.Transition,
            _ when meta.Contains("/Terrain/", StringComparison.Ordinal)     => EntityCategory.Object,
            _                                                              => EntityCategory.Other,
        };
        _category[entity] = c;
        return c;
    }

    private static bool IsChestMetadata(string meta)
        => meta.Contains("/chests/", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for "/Chests/" entities that are destructible scenery (urns, vases, pots…) not loot chests.</summary>
    private static bool IsBreakableProp(string meta) =>
        meta.Contains("Urn", StringComparison.Ordinal) ||
        meta.Contains("Vase", StringComparison.Ordinal) ||
        meta.Contains("Pot", StringComparison.Ordinal) ||
        meta.Contains("Jar", StringComparison.Ordinal) ||
        meta.Contains("Sack", StringComparison.Ordinal) ||
        meta.Contains("Barrel", StringComparison.Ordinal) ||
        meta.Contains("Crate", StringComparison.Ordinal) ||
        meta.Contains("Debris", StringComparison.Ordinal) ||
        meta.Contains("Rubble", StringComparison.Ordinal) ||
        meta.Contains("Basket", StringComparison.Ordinal) ||
        meta.Contains("Coffin", StringComparison.Ordinal);

    /// <summary>True for "/Monsters/" entities that aren't real fight targets (effects / summons).</summary>
    private static bool IsNonCombat(string meta) =>
        meta.Contains("MonsterMods", StringComparison.Ordinal) ||
        meta.Contains("Summoned", StringComparison.Ordinal) ||
        meta.Contains("/Daemon/", StringComparison.Ordinal) ||
        meta.Contains("Invisible", StringComparison.Ordinal);

    /// <summary>Resolve a component address by name via EntityDetails → ComponentLookUp (StdBucket) → ComponentList.</summary>
    private nint ResolveComponent(nint entity, string name)
    {
        var details = Ptr(entity + Poe2.Entity.EntityDetailsPtr);
        if (details == 0) return 0;
        var lookup = Ptr(details + Poe2.EntityDetails.ComponentLookUpPtr);
        if (lookup == 0) return 0;
        if (!_reader.TryReadStruct<StdVector>(entity + Poe2.Entity.ComponentList, out var compList)) return 0;
        var compCount = ((long)compList.Last - (long)compList.First) / 8;
        if (compCount is <= 0 or > 256) return 0;

        var bFirst = Ptr(lookup + Poe2.ComponentLookUp.NameAndIndexBucket);
        if (!_reader.TryReadStruct<nint>(lookup + Poe2.ComponentLookUp.NameAndIndexBucket + 8, out var bLast)) return 0;
        var entries = ((long)bLast - (long)bFirst) / Poe2.ComponentLookUp.EntryStride;
        if (bFirst == 0 || entries is <= 0 or > 256) return 0;

        for (long i = 0; i < entries; i++)
        {
            var e = bFirst + (nint)(i * Poe2.ComponentLookUp.EntryStride);
            var namePtr = Ptr(e);
            if (!_reader.TryReadStruct<int>(e + 8, out var index)) continue;
            if (index < 0 || index >= compCount) continue;
            if (_reader.ReadStringUtf8(namePtr, 32) != name) continue;
            return Ptr(compList.First + (nint)(index * 8));
        }
        return 0;
    }

    /// <summary>Read an entity's metadata path: EntityDetails(+0x08) → name StdWString(+0x08).</summary>
    private string ReadMetadata(nint entity)
    {
        var details = Ptr(entity + Poe2.Entity.EntityDetailsPtr);
        if (details == 0) return string.Empty;
        return ReadStdWString(details + Poe2.EntityDetails.Name);
    }

    private string ReadStdWString(nint addr)
    {
        if (!_reader.TryReadStruct<int>(addr + 0x10, out var len) || len <= 0 || len > 1024) return string.Empty;
        if (len < 8) return _reader.ReadStringUtf16(addr, len);
        var ptr = Ptr(addr);
        return ptr == 0 ? string.Empty : _reader.ReadStringUtf16(ptr, len);
    }

    /// <summary>Safe pointer read: 0 on failure or implausible (non-user-mode) value.</summary>
    private nint Ptr(nint addr)
    {
        if (!_reader.TryReadStruct<nint>(addr, out var p)) return 0;
        var u = (ulong)p;
        return (u < 0x10000 || u > 0x7FFFFFFFFFFF) ? 0 : p;
    }
}
