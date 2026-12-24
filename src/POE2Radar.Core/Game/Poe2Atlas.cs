namespace POE2Radar.Core.Game;

/// <summary>
/// Read-only reader for the PoE2 Atlas. Exposes (a) the map-archetype CATALOG + current-region map set
/// (for the dashboard's Atlas tab), and (b) the LIVE NODE GRAPH — atlas nodes are UiElements (one
/// vtable subclass) carrying per-node id/biome/content/flags/completion + a live screen-space position
/// (see <see cref="ReadNodes"/>). Node offsets validated live 2026-06-07 (resources/additional offsets.txt
/// + atlas-research-notes.md).
///
/// <para><b>Catalog</b> — an array of 0x18-byte entries <c>{int32 id; IntPtr parsedObj (stride 0x300);
/// IntPtr idStr → UTF-16 "MapXxx"}</c>. The display name follows the code inline in the dat row.
/// 139 entries seen live (all biomes, towers, uniques, Citadel/uber-boss maps).</para>
///
/// <para><b>Region set</b> — a 0x18-byte array <c>{IntPtr record; IntPtr archetype (a catalog parsedObj);
/// IntPtr sharedConst}</c>: one entry per map type present in the current atlas view.</para>
///
/// <para>Addresses are session-specific, so both structures are LOCATED by signature scan over the
/// game-data arena and cached (re-validated cheaply on each read; re-scanned only if the cache goes
/// stale). The catalog signature — a run of entries whose idStr reads "Map…" — is unambiguous.</para>
/// </summary>
public enum AtlasNodeReadMode
{
    /// <summary>Walk the full canvas child list (~1100 nodes).</summary>
    Full,
    /// <summary>Return the last full snapshot without re-walking the canvas.</summary>
    Light,
    /// <summary>Re-read live relPos/scale/visibility on the cached snapshot only (no tag resolve).</summary>
    Positions,
}

public sealed class Poe2Atlas
{
    private readonly MemoryReader _reader;
    private readonly object _lock = new();

    private volatile int _catalogBaseLo, _catalogBaseHi; // first catalog entry split into two ints for volatile access (0 = not located)
    private int _catalogCount;
    private volatile bool _scanning;     // a background locate is in flight
    private nint _scanLo, _scanHi;       // game-heap slab to scan (derived from the live chain anchor)

    private nint CatalogBase
    {
        get => (nint)(((long)(uint)_catalogBaseHi << 32) | (uint)_catalogBaseLo);
        set { _catalogBaseLo = (int)(long)value; _catalogBaseHi = (int)((long)value >> 32); }
    }

    private const int Stride = 0x18;
    private static readonly byte[] MapPrefix = { 0x4D, 0x00, 0x61, 0x00, 0x70, 0x00 }; // "Map" UTF-16LE

    public Poe2Atlas(MemoryReader reader) => _reader = reader;

    /// <summary>One map archetype: its internal code ("MapSteppe"), display name ("Steppe"), an id
    /// (tracks roughly with tier/level), and the address of its parsed runtime object.</summary>
    public readonly record struct MapType(int Id, string Code, string Name, string Kind, long ParsedObj, long IdStr);

    /// <summary>Archetype class derived from the code — drives "valuable map" filtering. (Per-node rolled
    /// content like a boss modifier isn't reachable; this is the map TYPE's inherent class.)</summary>
    public static string Classify(string code)
    {
        if (code.Contains("UberBoss", StringComparison.Ordinal) || code.Contains("Citadel", StringComparison.Ordinal)) return "Boss";
        if (code.Contains("HildaCampsite", StringComparison.Ordinal) || code.Contains("Wildwood", StringComparison.Ordinal)) return "Unique";
        if (code.Contains("Merchant", StringComparison.Ordinal)) return "Merchant";
        if (code.Contains("Unique", StringComparison.Ordinal)) return "Unique";
        if (code.Contains("Tower", StringComparison.Ordinal)) return "Tower";
        return "Normal";
    }

    /// <summary>One map type present in the current atlas region (resolved to its archetype code/name).</summary>
    public readonly record struct RegionMap(string Code, string Name, string Kind, long Record);

    /// <summary>The full read result. <see cref="Located"/> is false when the catalog can't be found
    /// (not in/near the atlas, or the layout drifted) — the dashboard shows that state rather than guessing.</summary>
    public sealed record AtlasData(
        bool Located, long CatalogAddr, int CatalogCount,
        IReadOnlyList<MapType> Catalog, IReadOnlyList<RegionMap> Region, string Note);

    /// <summary>Locate (cached) + read the catalog and current-region map set. Thread-safe; safe to call
    /// from the API thread concurrently with the tick loop (independent reads on the same handle).
    /// <para><paramref name="anchor"/> is any live in-arena address (e.g. the current AreaInstance): the
    /// catalog lives in the same heap slab, so we scan the 1 TB-aligned slab containing the anchor —
    /// robust to ASLR across sessions. Pass 0 only as a last resort (scans every readable region).</para></summary>
    public AtlasData Read(nint anchor = 0)
    {
        var baseAddr = CatalogBase;
        // Cache hit: re-validate cheaply, then walk (fast). No scan.
        if (baseAddr != 0 && IsCatalogEntry(baseAddr) && IsCatalogEntry(baseAddr + Stride))
        {
            var catalog = WalkCatalog(baseAddr, _catalogCount);
            if (catalog.Count == 0) { CatalogBase = 0; return NotLocated("Catalog cache stale; refresh to re-scan."); }
            var byParsed = new Dictionary<nint, MapType>(catalog.Count);
            foreach (var m in catalog) byParsed[(nint)m.ParsedObj] = m;
            var region = ReadRegion(byParsed, baseAddr);
            var note = region.Count == 0 ? "Current-region map set not located (catalog still valid)." : "";
            return new AtlasData(true, (long)baseAddr, catalog.Count, catalog, region, note);
        }

        // Not located yet — kick off (or report) a one-time BACKGROUND scan. The slab scan is seconds-
        // long, so it must not block the API thread; the dashboard polls/refreshes until it's ready.
        if (_scanning) return NotLocated("Scanning game memory for the atlas catalog… (one-time, ~1–2 min) — refresh shortly.");
        if (anchor == 0) return NotLocated("Not in game / no anchor yet — open the Atlas, then refresh.");

        var lo = (nint)((long)anchor & ~0xFF_FFFF_FFFFL);          // 1 TB-aligned slab containing the anchor
        var hi = (nint)((long)lo + 0x100_0000_0000L);
        lock (_lock)
        {
            if (_scanning || CatalogBase != 0) return Read(anchor); // another thread won the race
            _scanning = true;
        }
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                _scanLo = lo; _scanHi = hi;
                // The catalog (loaded at startup) is typically BELOW the live AreaInstance — scan there
                // first (roughly halves the work), then above only if needed.
                if (!ScanForCatalog(lo, anchor)) ScanForCatalog(anchor, hi);
            }
            finally { _scanning = false; }
        });
        return NotLocated("Scanning game memory for the atlas catalog… (one-time, ~1–2 min) — refresh shortly.");
    }

    private static AtlasData NotLocated(string note)
        => new(false, 0, 0, Array.Empty<MapType>(), Array.Empty<RegionMap>(), note);

    /// <summary>An address is a catalog entry iff +0x08 and +0x10 are canonical heap pointers and the
    /// +0x10 target begins "Map" in UTF-16.</summary>
    private bool IsCatalogEntry(nint e)
    {
        var obj = Ptr(e + 0x08);
        var idStr = Ptr(e + 0x10);
        if (obj == 0 || idStr == 0) return false;
        Span<byte> b = stackalloc byte[6];
        return _reader.TryReadBytes(idStr, b) == 6 && b.SequenceEqual(MapPrefix);
    }

    /// <summary>Scan [lo,hi) for a run of ≥8 consecutive catalog entries; on a hit, walk to the run's
    /// bounds and cache base + count. Cheap-prunes candidates on the in-buffer pointer shape before
    /// the (syscall) idStr deref.</summary>
    private bool ScanForCatalog(nint lo, nint hi)
    {
        var chunk = new byte[1 << 20];
        var overlap = Stride * 9;
        foreach (var (regionBase, regionSize) in _reader.Process.EnumerateReadableRegions(privateOnly: false))
        {
            if ((long)regionBase + regionSize <= (long)lo || (long)regionBase >= (long)hi) continue;
            long off = 0;
            while (off < regionSize)
            {
                var toRead = (int)Math.Min(chunk.Length, regionSize - off);
                var read = _reader.TryReadBytes(regionBase + (nint)off, chunk.AsSpan(0, toRead));
                if (read <= 0) break;
                for (var i = 0; i + Stride * 8 <= read; i += 8)
                {
                    // Cheap prune (no syscall — all from the buffer): a catalog entry starts with a small
                    // int32 id, then two canonical heap pointers. Random data rarely matches all three.
                    var id = BitConverter.ToInt32(chunk, i);
                    if (id is < 0 or > 4096) continue;
                    if (!IsCanon((nint)BitConverter.ToInt64(chunk, i + 0x08))) continue;
                    if (!IsCanon((nint)BitConverter.ToInt64(chunk, i + 0x10))) continue;
                    var baseAddr = regionBase + (nint)(off + i);
                    if (!IsCatalogEntry(baseAddr)) continue;
                    // Confirm a run (≥6 more) before committing.
                    var ok = true;
                    for (var k = 1; k <= 6 && ok; k++) ok = IsCatalogEntry(baseAddr + (nint)(k * Stride));
                    if (!ok) continue;
                    // Walk to the true start + count.
                    var start = baseAddr;
                    while (IsCatalogEntry(start - Stride)) start -= Stride;
                    var count = 0;
                    for (var e = start; count < 20000 && IsCatalogEntry(e); e += Stride) count++;
                    _catalogCount = count; CatalogBase = start;
                    return true;
                }
                if (read != toRead) break;
                if (toRead < chunk.Length) break;
                off += chunk.Length - overlap;
            }
        }
        return false;
    }

    private List<MapType> WalkCatalog(nint start, int count)
    {
        var list = new List<MapType>(count);
        for (var i = 0; i < count; i++)
        {
            var e = start + (nint)(i * Stride);
            if (!IsCatalogEntry(e)) break;
            _reader.TryReadStruct<int>(e, out var id);
            var obj = Ptr(e + 0x08);
            var idStr = Ptr(e + 0x10);
            var code = _reader.ReadStringUtf16(idStr, 64);
            list.Add(new MapType(id, code, Prettify(code), Classify(code), (long)obj, (long)idStr));
        }
        return list;
    }

    // ── current region ────────────────────────────────────────────────────────

    /// <summary>Read the current-region map array: a 0x18-stride run of {record, archetype∈catalog,
    /// sharedConst}. Returns the longest such run. Bounded to a window around the catalog (the array +
    /// records live near it), so this stays fast enough to run on every read.</summary>
    private List<RegionMap> ReadRegion(Dictionary<nint, MapType> byParsed, nint catalogBase)
    {
        var winLo = (long)catalogBase - 0x1000_0000L; // ±256 MB around the catalog
        var winHi = (long)catalogBase + 0x1000_0000L;
        var best = new List<RegionMap>();
        var chunk = new byte[1 << 20];
        var overlap = Stride * 32;
        foreach (var (regionBase, regionSize) in _reader.Process.EnumerateReadableRegions(privateOnly: false))
        {
            if ((long)regionBase + regionSize <= winLo || (long)regionBase >= winHi) continue;
            long off = 0;
            while (off < regionSize)
            {
                var toRead = (int)Math.Min(chunk.Length, regionSize - off);
                var read = _reader.TryReadBytes(regionBase + (nint)off, chunk.AsSpan(0, toRead));
                if (read <= 0) break;
                for (var i = 0; i + Stride <= read; i += 8)
                {
                    var rec = (nint)BitConverter.ToInt64(chunk, i);
                    var arch = (nint)BitConverter.ToInt64(chunk, i + 0x08);
                    var shared = (nint)BitConverter.ToInt64(chunk, i + 0x10);
                    if (!IsCanon(rec) || !IsCanon(shared) || !byParsed.ContainsKey(arch)) continue;
                    // Found a candidate entry — measure the run from here (entries share `shared`).
                    var run = new List<RegionMap>();
                    for (var e = regionBase + (nint)(off + i); run.Count < 20000; e += Stride)
                    {
                        var r = Ptr(e); var a = Ptr(e + 0x08); var s = Ptr(e + 0x10);
                        if (!IsCanon(r) || s != shared || !byParsed.TryGetValue(a, out var mt)) break;
                        run.Add(new RegionMap(mt.Code, mt.Name, mt.Kind, (long)r));
                    }
                    if (run.Count > best.Count) best = run;
                    // Skip past this run to avoid re-measuring its interior.
                    if (run.Count > 1) i += (run.Count - 1) * Stride;
                }
                if (read != toRead) break;
                if (toRead < chunk.Length) break;
                off += chunk.Length - overlap;
            }
        }
        return best.Count >= 8 ? best : new List<RegionMap>(); // require a real run, not a coincidence
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    /// <summary>Derive a readable display name from the internal code: strip the "Map" prefix and common
    /// qualifiers, then space out CamelCase / underscores. "MapRustbowl"→"Rustbowl";
    /// "MapUberBoss_StoneCitadel"→"Stone Citadel"; "MapUniqueMerchant01_Oasis"→"Merchant Oasis". This is
    /// clearly DERIVED (the real localized display name isn't reliably adjacent in memory across builds).</summary>
    public static string Prettify(string code)
    {
        if (string.IsNullOrEmpty(code)) return "";
        var s = code;
        if (s.StartsWith("Map", StringComparison.Ordinal)) s = s[3..];
        s = s.Replace("UberBoss_", "").Replace("PrecursorTower", "Tower ").Replace("Unique", "");
        // Drop a leading "MerchantNN_" style numeric qualifier inside merchant codes.
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(?<=\D)\d{1,2}(?=_|$)", "");
        s = s.Replace("_", " ");
        // Space out CamelCase boundaries.
        var sb = new System.Text.StringBuilder(s.Length + 8);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (i > 0 && char.IsUpper(c) && (char.IsLower(s[i - 1]) || (i + 1 < s.Length && char.IsLower(s[i + 1]))) && sb.Length > 0 && sb[^1] != ' ')
                sb.Append(' ');
            sb.Append(c);
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static bool IsCanon(nint p) => (ulong)p >= 0x10000 && (ulong)p <= 0x7FFFFFFFFFFF;

    private nint Ptr(nint addr)
    {
        if (!_reader.TryReadStruct<nint>(addr, out var p)) return 0;
        return IsCanon(p) ? p : 0;
    }

    // ── Live node graph (atlas nodes are UiElements) ─────────────────────────────────────────────

    /// <summary>One live atlas node. <see cref="X"/>/<see cref="Y"/> are the element's RelativePos
    /// (canvas/screen-space units that the game updates live as you pan; project ×scale + origin to draw).</summary>
    public readonly record struct AtlasNodeLive(
        nint Element, uint Id, uint Content, byte State, byte Biome, byte Flags, byte Completion,
        float X, float Y, float W, float H, float Scale, bool Visible, int IconType,
        float ScreenX, float ScreenY, float ScreenW, float ScreenH,
        int GridX, int GridY, string MapName, IReadOnlyList<string> Tags,
        string MapCode = "", IReadOnlyList<string>? Badges = null, int ContentCount = 0)
    {
        /// <summary>The node's atlas grid coordinate (<see cref="Poe2Offsets.AtlasNode.GridPos"/>) — the
        /// key into the connection graph for routing (unique per node; stable while the atlas is open).</summary>
        public (int X, int Y) Grid => (GridX, GridY);
        public bool Unlocked => (Flags & 0x01) != 0;
        public bool Visited => (Flags & 0x02) != 0;
        public bool HasContent => Content != 0;   // atlas-row ptr non-null ⇒ has rolled content
        public bool Completed => (Flags & AtlasNodeState.CompletedBit) != 0;
        public bool AccessibleNow => (Flags & AtlasNodeState.AccessibleBit) != 0 && !Completed;
        public Vector2 ScreenCenter => new() { X = ScreenX + ScreenW * 0.5f, Y = ScreenY + ScreenH * 0.5f };
    }

    /// <summary>GameHelper-derived atlas node status byte semantics.</summary>
    public static class AtlasNodeState
    {
        public const byte AccessibleBit = 0x01;
        public const byte CompletedBit = 0x02;

        public static byte FlagsFromStatus(byte status)
        {
            byte flags = 0;
            if ((status & AccessibleBit) != 0) flags |= 0x01;
            if ((status & CompletedBit) != 0) flags |= 0x02;
            return flags;
        }
    }

    private readonly record struct AtlasNodeData(bool Resolved, string MapCode, byte Biome, byte Status);

    private readonly object _nodeLock = new(); // ReadNodes is called from both the tick + API threads
    private nint _nodeVtable;    // cached atlas-node element class vtable
    private nint _nodeCanvas;    // cached parent container holding the node elements
    private int _nodeRetry;      // throttle counter (legacy; detect runs every tick while uncached)
    /// <summary>Last DetectNodeClass failure reason (for overlay diagnostics).</summary>
    public string? LastDetectFailure { get; private set; }
    // Map and content of each node (ResolveTags), read a bounded number per call; RefreshChangedTags keeps them current.
    private readonly Dictionary<nint, (string mapCode, string map, string[] content, string[] badges, int contentCount)> _tagCache = new();
    private readonly Dictionary<nint, int> _iconTypeCache = new();
    private List<AtlasNodeLive> _nodeSnapshot = new();
    private readonly Dictionary<nint, int> _elementIndex = new();
    private static readonly string[] NoTags = Array.Empty<string>();

    // Atlas CONNECTION GRAPH (grid coord → neighbour grid coords), read from the canvas's edge vector
    // (Poe2.AtlasGraph.ConnectionsVec). Static while the atlas is open, so it's read once per canvas and
    // cached (rebuilt on Invalidate / canvas change). This is what enables node-to-node routing.
    private readonly Dictionary<(int, int), List<(int, int)>> _graph = new();
    private nint _graphCanvas;   // canvas the cached _graph was built from (0 = not built)
    // The current-location ("player icon") marker: the lone non-node element whose +0x300 → a node. Located
    // during DetectNodeClass (vtable-independent — see Poe2.AtlasGraph.CurrentMarkerNodePtr). *(marker+0x300)
    // is the node the player is currently in (the route's true start).
    private nint _currentMarker;
    private readonly List<nint> _currentMarkerCandidates = new();
    private nint _cachedUiManager;
    private nint _ritualCandidateBegin;
    private nint _ritualCandidateEnd;
    private Dictionary<(int X, int Y), List<(int X, int Y)>> _ritualCandidateCache = new();

    /// <summary>Cheap "is the Atlas screen open?" — fingerprint-resolved node list + hierarchical visible bit.</summary>
    public bool IsAtlasOpen(nint inGameState)
    {
        if (inGameState == 0) return false;
        return AtlasPanelLocator.IsAtlasOpen(_reader, inGameState);
    }

    /// <summary>Atlas panel discovery diagnostics (fingerprint node-list path).</summary>
    public AtlasPanelLocator.PanelDiag GetAtlasPanelDiag(nint inGameState)
    {
        if (inGameState == 0)
            return new AtlasPanelLocator.PanelDiag(false, false, 0, 0);
        return AtlasPanelLocator.GetDiag(_reader, inGameState);
    }

    /// <summary>Throttled node-class re-detect counter (0..29) — exposed for atlas failure logging.</summary>
    public int AtlasNodeDetectRetry => _nodeRetry % 30;

    /// <summary>Read the live atlas node list. Atlas nodes are all children of one canvas container; we
    /// detect the node element-class + canvas once (BFS, vtable-grouped) and cache them, then each call
    /// just reads the canvas's children (cheap). Re-detects (throttled) if the cache goes stale or the
    /// atlas hasn't been opened yet. Returns empty when not in/near the Atlas.</summary>
    /// <summary>Snapshot from the last successful full read (for API / light ticks).</summary>
    public IReadOnlyList<AtlasNodeLive> NodeSnapshot
    {
        get
        {
            lock (_nodeLock) return _nodeSnapshot;
        }
    }

    private int _offsetsVersion = OffsetOverrides.Version;

    public List<AtlasNodeLive> ReadNodes(nint inGameState, AtlasNodeReadMode mode = AtlasNodeReadMode.Full, float winW = 0, float winH = 0)
    {
        if (inGameState == 0) return new List<AtlasNodeLive>();

        lock (_nodeLock) // called from both the tick thread (BuildAtlasMarks) and the API thread (AtlasJson)
        {
            if (_offsetsVersion != OffsetOverrides.Version)
            {
                _offsetsVersion = OffsetOverrides.Version;
                Invalidate();
            }
            // A rebuilt page has new nodes; what was found on the old one no longer counts.
            if (_nodeCanvas != 0 && AtlasPanelLocator.TryGetAtlasPage(_reader, inGameState, out var page, out _, out var shown)
                && shown && page != _nodeCanvas)
                Invalidate();

            // Panel closed → drop snapshot immediately (don't hold stale nodes for hiddenTicks self-heal).
            if (!AtlasPanelOpen(inGameState))
            {
                if (_nodeSnapshot.Count > 0 || _nodeCanvas != 0) Invalidate();
                return new List<AtlasNodeLive>();
            }

            if (mode == AtlasNodeReadMode.Light && _nodeSnapshot.Count > 0)
                return new List<AtlasNodeLive>(_nodeSnapshot);

            if (mode == AtlasNodeReadMode.Positions && _nodeSnapshot.Count > 0 && _nodeCanvas != 0 && _nodeVtable != 0)
            {
                if (HierarchicallyVisible(_nodeCanvas))
                {
                    if (ReadCanvasPositions(_nodeCanvas, winW, winH))
                        return _nodeSnapshot;
                }
                else
                {
                    Invalidate();
                    return new List<AtlasNodeLive>();
                }
            }

            var nodes = new List<AtlasNodeLive>();
            // Fast path: cached canvas. Cheap gate first — when the Atlas is CLOSED the canvas isn't
            // hierarchically visible, so we skip reading ~1100 nodes (this runs on the tick loop).
            if (_nodeCanvas != 0 && _nodeVtable != 0)
            {
                if (HierarchicallyVisible(_nodeCanvas))
                {
                    if (ReadCanvasNodes(_nodeCanvas, nodes, winW, winH))
                    {
                        _nodeSnapshot = new List<AtlasNodeLive>(nodes);
                        return nodes;
                    }
                    // read failed → ReadCanvasNodes already Invalidated; fall through to re-detect.
                }
                else
                {
                    // Canvas hidden = atlas closed or recreated. Drop the cache immediately so callers
                    // stop drawing stale marks and the next open detects the fresh panel/canvas.
                    Invalidate();
                    return nodes;
                }
            }

            // Cheap open-gate (the key cost saver). We only reach here with NO cached canvas — i.e. the
            // atlas has never been opened this session, or the cache self-healed. DetectNodeClass below
            // BFS-walks the entire (~50k-element) UI tree, and while the atlas is CLOSED it can never
            // succeed (the node elements aren't instantiated until first open), so without this gate it
            // would burn that whole-tree BFS on every retry — the entire time you're mapping. Instead,
            // gate on the atlas panel's visible bit (a persistent UiRoot child; ~4 reads). Closed → bail
            // cheaply. Fail-safe: any read failure reads as closed, so a drifted index degrades to
            // feature-off, never back to a per-tick BFS.
            if (!AtlasPanelOpen(inGameState)) return nodes;

            // Panel is open but we have no canvas cache — run detection every tick. BFS is scoped to the
            // UiRootStruct manager subtree when fingerprint init fails, so this stays cheap enough.
            _nodeRetry++;
            if (!DetectNodeClass(inGameState))
                return nodes;
            if (HierarchicallyVisible(_nodeCanvas) && ReadCanvasNodes(_nodeCanvas, nodes, winW, winH))
                _nodeSnapshot = new List<AtlasNodeLive>(nodes);
            return nodes;
        }
    }

    /// <summary>Read the cached canvas's children, keeping those of the node class. Returns false (and
    /// invalidates the cache) if the canvas no longer looks right, forcing a re-detect.</summary>
    private bool ReadCanvasNodes(nint canvas, List<AtlasNodeLive> outNodes, float winW, float winH)
    {
        var first = Ptr(canvas + Poe2.UiElement.Children);
        if (first == 0 || !_reader.TryReadStruct<nint>(canvas + Poe2.UiElement.ChildrenEnd, out var last)) { Invalidate(); return false; }
        var count = ((long)last - (long)first) / 8;
        if (count is <= 0 or > 20000) { Invalidate(); return false; }

        var projectionElements = new Dictionary<nint, UiElementProjection.Element>(256);
        var projectionParents = new Dictionary<nint, UiElementProjection.Point>(64);
        FindContentTable(first, count);
        var matched = 0;
        var resolveBudget = 160;  // cap new content resolves per call → spread the first-read cost
        var allCached = true;    // false if any node was left unresolved this pass (budget spent)
        for (long i = 0; i < count; i++)
        {
            var el = Ptr(first + (nint)(i * 8));
            if (el == 0 || Ptr(el) != _nodeVtable) continue;     // vtable == node class
            _reader.TryReadStruct<uint>(el + Poe2.AtlasNode.MapNodeId, out var id);
            _reader.TryReadStruct<uint>(el + Poe2.AtlasNode.Content, out var content);
            _reader.TryReadStruct<byte>(el + Poe2.AtlasNode.State, out var state);
            _reader.TryReadStruct<byte>(el + Poe2.AtlasNode.Biome, out var directBiome);
            _reader.TryReadStruct<byte>(el + Poe2.AtlasNode.Flags, out var directFlags);
            _reader.TryReadStruct<byte>(el + Poe2.AtlasNode.Completion, out var compl);
            _reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos, out var x);
            _reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos + 4, out var y);
            _reader.TryReadStruct<float>(el + Poe2.UiElement.LocalScaleMul, out var scale);
            if (!TryReadAtlasNodeIdentity(el, out var gridX, out var gridY, out var w, out var h, out var data))
                continue;
            matched++;
            _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var uiFlags);
            var visible = ((uiFlags >> Poe2.UiElement.FlagVisibleBit) & 1) != 0;
            var biome = data.Resolved && data.Biome <= Poe2.AtlasNode.MaxBiome ? data.Biome : directBiome;
            var flags = data.Resolved ? AtlasNodeState.FlagsFromStatus(data.Status) : directFlags;
            if (data.Resolved) state = data.Status;
            var (sx, sy, sw, sh) = TryScreenRect(el, winW, winH, projectionElements, projectionParents, out var screen)
                ? screen
                : (x, y, w, h);
            // The node's content/icon TYPE lives on a nested sigil-icon child (content int 1..~50);
            // walk first-children a few levels to find it. Lets us classify + match nodes to in-game icons.
            if (!_iconTypeCache.TryGetValue(el, out var iconType))
            {
                iconType = 0;
                var d = el;
                for (var lvl = 0; lvl < 5 && d != 0; lvl++)
                {
                    if (_reader.TryReadStruct<uint>(d + Poe2.AtlasNode.Content, out var c) && c is > 0 and < 256) { iconType = (int)c; break; }
                    d = Ptr(Ptr(d + Poe2.UiElement.Children));
                }
                _iconTypeCache[el] = iconType;
            }
            // Resolved (cached): map name (all nodes) + rolled content tags (nodes with a Content row).
            // Budget-limited per call so the first read doesn't hitch the tick; fills in over a few calls.
            if (!_tagCache.TryGetValue(el, out var resolved))
            {
                if (resolveBudget > 0) { resolved = ResolveAndRemember(el, gridX, gridY); resolveBudget--; }
                else { resolved = ("", "", NoTags, NoTags, 0); allCached = false; } // budget spent — retried next call (not cached)
            }
            var mapCode = data.Resolved && !string.IsNullOrEmpty(data.MapCode) ? data.MapCode : resolved.mapCode;
            var mapName = !string.IsNullOrEmpty(resolved.map) ? resolved.map : !string.IsNullOrEmpty(mapCode) ? AtlasCatalog.Shared.MapName(mapCode) : "";
            outNodes.Add(new AtlasNodeLive(el, id, content, state, biome, flags, compl, x, y, w, h, scale, visible, iconType,
                sx, sy, sw, sh, gridX, gridY, mapName, resolved.content, mapCode, resolved.badges, resolved.contentCount));
        }
        if (matched == 0) { Invalidate(); return false; }          // canvas no longer the node container
        AllTagsResolved = allCached;   // true once every node's tags are cached (seed defaults only then)
        RebuildElementIndex(outNodes);
        EnsureGraph();                 // (re)read the connection-edge vector once per canvas (cached)
        return true;
    }

    /// <summary>Live relPos/scale refresh for pan tracking — no tag resolve, no new lists.</summary>
    private bool ReadCanvasPositions(nint canvas, float winW, float winH)
    {
        var first = Ptr(canvas + Poe2.UiElement.Children);
        if (first == 0 || !_reader.TryReadStruct<nint>(canvas + Poe2.UiElement.ChildrenEnd, out var last)) { Invalidate(); return false; }
        var count = ((long)last - (long)first) / 8;
        if (count is <= 0 or > 20000) { Invalidate(); return false; }

        var projectionElements = new Dictionary<nint, UiElementProjection.Element>(256);
        var projectionParents = new Dictionary<nint, UiElementProjection.Point>(64);
        var matched = 0;
        var knownNodesSeen = 0;
        var sawUnknownValidNode = false;
        for (long i = 0; i < count; i++)
        {
            var el = Ptr(first + (nint)(i * 8));
            if (el == 0 || Ptr(el) != _nodeVtable) continue;
            matched++;
            if (!_elementIndex.TryGetValue(el, out var idx))
            {
                if (TryReadAtlasNodeIdentity(el, out _, out _, out _, out _, out _))
                    sawUnknownValidNode = true;
                continue;
            }
            if (idx >= _nodeSnapshot.Count)
            {
                sawUnknownValidNode = true;
                continue;
            }
            knownNodesSeen++;
            _reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos, out var x);
            _reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos + 4, out var y);
            _reader.TryReadStruct<float>(el + Poe2.UiElement.LocalScaleMul, out var scale);
            _reader.TryReadStruct<byte>(el + Poe2.AtlasNode.Flags, out var directFlags);
            _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var uiFlags);
            var visible = ((uiFlags >> Poe2.UiElement.FlagVisibleBit) & 1) != 0;
            var old = _nodeSnapshot[idx];
            var screen = TryScreenRect(el, winW, winH, projectionElements, projectionParents, out var rect)
                ? rect
                : (old.ScreenX, old.ScreenY, old.ScreenW, old.ScreenH);
            _nodeSnapshot[idx] = old with { X = x, Y = y, Scale = scale, Flags = directFlags, Visible = visible,
                ScreenX = screen.Item1, ScreenY = screen.Item2, ScreenW = screen.Item3, ScreenH = screen.Item4 };
        }
        if (matched == 0) { Invalidate(); return false; }
        RefreshChangedTags(40);
        if (NeedsFullNodeRefresh(_nodeSnapshot.Count, knownNodesSeen, sawUnknownValidNode))
            return false;
        return true;
    }

    internal static bool NeedsFullNodeRefresh(int snapshotCount, int knownNodesSeen, bool sawUnknownValidNode)
        => sawUnknownValidNode || knownNodesSeen != snapshotCount;

    private AtlasNodeData ReadNodeData(nint node)
    {
        var storage = Ptr(node + Poe2.AtlasNode.DataStorage);
        var data = storage == 0 ? 0 : Ptr(storage + Poe2.AtlasNode.DataModel);
        if (data == 0) return default;

        _reader.TryReadStruct<byte>(data + Poe2.AtlasNode.DataBiome, out var biome);
        _reader.TryReadStruct<byte>(data + Poe2.AtlasNode.DataStatus, out var status);
        var mapCode = ReadDataMapId(data);
        return new AtlasNodeData(true, mapCode, biome, status);
    }

    private string ReadDataMapId(nint data)
    {
        var c = Ptr(data + Poe2.AtlasNode.DataMapId);
        if (c == 0) return "";
        var hdr = Ptr(c);
        var buf = hdr == 0 ? 0 : Ptr(hdr);
        var code = buf == 0 ? "" : _reader.ReadStringUtf16(buf, 64);
        return IsAtlasAreaCode(code) ? code : "";
    }

    internal static bool IsAtlasAreaCode(string code) =>
        code.StartsWith("Map", StringComparison.Ordinal)
        || code.StartsWith("Conquerors_", StringComparison.Ordinal)
        || code.StartsWith("ChayulaLeague_", StringComparison.Ordinal)
        || code is "G_Endgame_Town" or "RitualLeagueBoss" or "PlayerAtlasHideout"
        || code.Length > 0 && AtlasCatalog.Shared.Map(code) is not null
        || code.StartsWith("ExpeditionLogBook_", StringComparison.Ordinal)
        || code.StartsWith("ExpeditionSubArea_", StringComparison.Ordinal);

    /// <summary>
    /// Geometric node gate (sane grid + size). Map identity (<see cref="AtlasNodeData"/>) is optional —
    /// fogged / not-yet-rolled nodes often lack DataStorage but still belong in the snapshot.
    /// </summary>
    private bool TryReadAtlasNodeIdentity(nint el, out int gridX, out int gridY, out float w, out float h, out AtlasNodeData data)
    {
        gridX = gridY = 0;
        w = h = 0f;
        data = default;
        if (!_reader.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos, out gridX)) return false;
        if (!_reader.TryReadStruct<int>(el + Poe2.AtlasNode.GridPos + 4, out gridY)) return false;
        if (!IsSaneAtlasGrid(gridX, gridY)) return false;
        if (!_reader.TryReadStruct<float>(el + Poe2.UiElement.SizeW, out w)) return false;
        if (!_reader.TryReadStruct<float>(el + Poe2.UiElement.SizeH, out h)) return false;
        if (!IsSaneAtlasNodeSize(w, h)) return false;
        data = ReadNodeData(el);
        return true;
    }

    private byte ReadNodeBiomeForDetect(nint el, in AtlasNodeData data)
    {
        if (data.Resolved && data.Biome <= Poe2.AtlasNode.MaxBiome) return data.Biome;
        return _reader.TryReadStruct<byte>(el + Poe2.AtlasNode.Biome, out var b) && b <= Poe2.AtlasNode.MaxBiome ? b : (byte)255;
    }

    private static bool IsSaneAtlasGrid(int x, int y)
        => x is > -512 and < 512 && y is > -512 and < 512;

    private static bool IsSaneAtlasNodeSize(float w, float h)
        => float.IsFinite(w) && float.IsFinite(h) && w is >= 8f and <= 600f && h is >= 8f and <= 600f; // towers are up to 370 high

    private bool TryScreenRect(
        nint el,
        float winW,
        float winH,
        IDictionary<nint, UiElementProjection.Element> elementCache,
        IDictionary<nint, UiElementProjection.Point> parentCache,
        out (float x, float y, float w, float h) rect)
    {
        rect = default;
        if (!UiElementProjection.TryGetRect(el, TryReadProjectionElement, winW, winH, elementCache, parentCache, out var r))
            return false;
        rect = (r.X, r.Y, r.W, r.H);
        return true;

        bool TryReadProjectionElement(nint addr, out UiElementProjection.Element element)
        {
            return UiElementProjection.TryRead(_reader, addr, out element);
        }
    }

    /// <summary>Where a node is on screen right now; null when it is gone.</summary>
    public (float X, float Y, float W, float H)? ReadRect(nint element, float winW, float winH)
    {
        lock (_nodeLock)
        {
            if (_nodeVtable == 0 || Ptr(element) != _nodeVtable) return null;
            return TryScreenRect(element, winW, winH, new Dictionary<nint, UiElementProjection.Element>(),
                new Dictionary<nint, UiElementProjection.Point>(), out var r) ? r : null;
        }
    }

    public Vector2? ReadCenter(nint element, float winW, float winH)
        => ReadRect(element, winW, winH) is { } r ? new Vector2 { X = r.X + r.W * 0.5f, Y = r.Y + r.H * 0.5f } : null;

    private void RebuildElementIndex(List<AtlasNodeLive> nodes)
    {
        _elementIndex.Clear();
        for (var i = 0; i < nodes.Count; i++)
            _elementIndex[nodes[i].Element] = i;
    }

    /// <summary>True once every visible node's tags have been resolved + cached (tag resolution is
    /// budget-limited per read, so it takes a few reads after opening the atlas). Lets callers seed
    /// defaults only when the full map/content set is available.</summary>
    public bool AllTagsResolved { get; private set; }

    public bool IsCanvasLive()
    {
        lock (_nodeLock)
            return _nodeCanvas != 0 && _nodeVtable != 0 && HierarchicallyVisible(_nodeCanvas);
    }

    public void NotifyPanelOpened(nint inGameState)
    {
        _cachedUiManager = 0;
    }

    private void Invalidate()
    {
        _nodeCanvas = 0; _nodeVtable = 0;
        _cachedUiManager = 0;
        _tagCache.Clear(); _tagSignature.Clear(); _tagRefreshAt = 0; _contentRows.Clear(); _contentTable = 0; _iconTypeCache.Clear(); _nodeSnapshot.Clear();
        _elementIndex.Clear();
        _graph.Clear(); _graphCanvas = 0; _currentMarker = 0; _currentMarkerCandidates.Clear();
        _ritualCandidateBegin = 0; _ritualCandidateEnd = 0; _ritualCandidateCache.Clear();
        AllTagsResolved = false;
    }

    /// <summary>Goes up whenever content of an already listed node changed, so callers rebuild what they derived from it.</summary>
    public int TagsVersion { get; private set; }

    // The game only makes the content icons of nodes on screen, and corruption shows nowhere else. So the first look at a
    // node may miss content; what was seen once is kept until the map is run, also over closing the Atlas.
    private readonly Dictionary<nint, long> _tagSignature = new();
    private readonly Dictionary<(int X, int Y, string Code), HashSet<string>> _seenIcons = new();
    private int _tagRefreshAt;

    private (string mapCode, string map, string[] content, string[] badges, int contentCount) ResolveAndRemember(nint el, int gridX, int gridY)
    {
        _tagSignature[el] = TagSignature(el);
        return _tagCache[el] = ResolveTags(el, gridX, gridY);
    }

    /// <summary>Changes when the node gets other content: its map, lists, content row or number of icons.</summary>
    private long TagSignature(nint el)
    {
        var hash = new HashCode();
        foreach (var offset in (ReadOnlySpan<int>)[Poe2.AtlasNode.MapNodeId, Poe2.AtlasNode.Content, Poe2.AtlasNode.StatVec, Poe2.AtlasNode.StatVec + 8,
                     Poe2.AtlasNode.ContentVec, Poe2.AtlasNode.ContentVec + 8])
            hash.Add(Ptr(el + offset));
        var icons = ChildAt(ChildAt(el, 0), 0);
        if (icons != 0)
        {
            var first = Ptr(icons + Poe2.UiElement.Children);
            var last = Ptr(icons + Poe2.UiElement.ChildrenEnd);
            hash.Add(last - first);
            if (first != 0 && last - first is > 0 and <= 128)
                for (var at = first; at < last; at += 8)
                    hash.Add(_reader.TryReadStruct<uint>(Ptr(at) + Poe2.AtlasNode.BadgeId, out var id) ? id : 0);
        }
        return hash.ToHashCode();
    }

    /// <summary>Looks at some nodes per call, one after the other, and reads the content of those that changed again.</summary>
    private void RefreshChangedTags(int nodes)
    {
        for (var i = 0; i < Math.Min(nodes, _nodeSnapshot.Count); i++)
        {
            if (_tagRefreshAt >= _nodeSnapshot.Count) _tagRefreshAt = 0;
            var at = _tagRefreshAt++;
            var node = _nodeSnapshot[at];
            if (_tagSignature.TryGetValue(node.Element, out var known) && known == TagSignature(node.Element)) continue;
            var tags = ResolveAndRemember(node.Element, node.GridX, node.GridY);
            if (node.MapCode == tags.mapCode && node.Tags.SequenceEqual(tags.content)) continue;
            _nodeSnapshot[at] = node with { MapCode = tags.mapCode, MapName = tags.map, Tags = tags.content, Badges = tags.badges, ContentCount = tags.contentCount };
            TagsVersion++;
        }
    }

    /// <summary>Drop the cached atlas node snapshot and tag/graph caches when the Atlas UI closes.</summary>
    public void ClearSession()
    {
        lock (_nodeLock) Invalidate();
    }

    /// <summary>The player's CURRENT atlas node grid coord (the "player icon" tile), via the marker element
    /// (<see cref="Poe2Offsets.AtlasGraph.CurrentMarkerNodePtr"/>): <c>*(marker+0x300)</c> → current node →
    /// its <see cref="Poe2Offsets.AtlasNode.GridPos"/>. Returns null when the marker isn't located or has
    /// gone stale (caller keeps its last-known start). Thread-safe; read each tick — it tracks the player as
    /// they run maps. The marker is found during <see cref="DetectNodeClass"/>.</summary>
    public (int X, int Y)? CurrentNodeGrid()
    {
        lock (_nodeLock)
        {
            var m = _currentMarker;
            if (m == 0 || Ptr(m + Poe2.UiElement.Self) != m) return null;   // not located / stale
            var node = Ptr(m + Poe2.AtlasGraph.CurrentMarkerNodePtr);
            if (node == 0) return null;
            if (!_reader.TryReadStruct<int>(node + Poe2.AtlasNode.GridPos, out var gx)) return null;
            if (!_reader.TryReadStruct<int>(node + Poe2.AtlasNode.GridPos + 4, out var gy)) return null;
            return (gx, gy);
        }
    }

    public Vector2? CurrentMarkerCenter(float winW, float winH)
    {
        lock (_nodeLock)
        {
            if (_currentMarkerCandidates.Count == 0 || _nodeSnapshot.Count == 0) return null;
            var projectionElements = new Dictionary<nint, UiElementProjection.Element>(128);
            var projectionParents = new Dictionary<nint, UiElementProjection.Point>(32);
            var centers = new List<Vector2>(_nodeSnapshot.Count);
            foreach (var node in _nodeSnapshot)
            {
                var center = node.ScreenCenter;
                if (float.IsFinite(center.X) && float.IsFinite(center.Y))
                    centers.Add(center);
            }
            if (centers.Count == 0) return null;

            Vector2? best = null;
            var bestD = float.MaxValue;
            foreach (var marker in _currentMarkerCandidates)
            {
                if (Ptr(marker + Poe2.UiElement.Self) != marker) continue;
                if (!TryScreenRect(marker, winW, winH, projectionElements, projectionParents, out var rect)) continue;
                var c = new Vector2 { X = rect.x + rect.w * 0.5f, Y = rect.y + rect.h * 0.5f };
                var nearest = float.MaxValue;
                foreach (var nodeCenter in centers)
                {
                    var dx = c.X - nodeCenter.X;
                    var dy = c.Y - nodeCenter.Y;
                    var d = dx * dx + dy * dy;
                    if (d < nearest) nearest = d;
                }
                if (nearest < bestD)
                {
                    bestD = nearest;
                    best = c;
                }
            }
            return best;
        }
    }

    /// <summary>Read the canvas's connection-edge <see cref="StdVector"/> (<see cref="Poe2Offsets.AtlasGraph"/>)
    /// once per canvas and build the bidirectional adjacency by grid coord. Each 20-byte edge is
    /// <c>{ int unknown; StdTuple2D&lt;int&gt; source@+0x04; StdTuple2D&lt;int&gt; target@+0x0C }</c>. Bulk-reads
    /// the whole vector in one pass (cheap, ~300 edges). No-op when already built for this canvas. Caller
    /// holds <see cref="_nodeLock"/>.</summary>
    private void EnsureGraph()
    {
        if (_nodeCanvas == 0 || _graphCanvas == _nodeCanvas) return;
        _graph.Clear(); _graphCanvas = _nodeCanvas;
        var begin = Ptr(_nodeCanvas + Poe2.AtlasGraph.ConnectionsVec);
        if (begin == 0 || !_reader.TryReadStruct<nint>(_nodeCanvas + Poe2.AtlasGraph.ConnectionsVec + 8, out var end)) return;
        var bytes = (long)end - (long)begin;
        if (bytes <= 0 || bytes % Poe2.AtlasGraph.EdgeStride != 0) return;
        var count = (int)(bytes / Poe2.AtlasGraph.EdgeStride);
        if (count is <= 0 or > 200000) return;
        var buf = new byte[count * Poe2.AtlasGraph.EdgeStride];
        if (_reader.TryReadBytes(begin, buf) < buf.Length) return;
        for (var i = 0; i < count; i++)
        {
            var o = i * Poe2.AtlasGraph.EdgeStride;
            var sx = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeSourceOff);
            var sy = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeSourceOff + 4);
            var dx = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeTargetOff);
            var dy = BitConverter.ToInt32(buf, o + Poe2.AtlasGraph.EdgeTargetOff + 4);
            if (sx == dx && sy == dy) continue;
            AddEdge((sx, sy), (dx, dy));
            AddEdge((dx, dy), (sx, sy));
        }
    }

    private void AddEdge((int, int) a, (int, int) b)
    {
        if (!_graph.TryGetValue(a, out var list)) { list = new List<(int, int)>(4); _graph[a] = list; }
        if (!list.Contains(b)) list.Add(b);
    }

    /// <summary>A* over the atlas connection graph from <paramref name="start"/> to <paramref name="goal"/>
    /// (both grid coords). Returns the ordered grid-coord path (start … goal inclusive), or null when either
    /// endpoint is absent or the two aren't connected. Cost + heuristic are Euclidean grid distance, so the
    /// result is the fewest-hops / shortest route through the unlocked node mesh. Thread-safe (snapshots the
    /// graph under <see cref="_nodeLock"/>); safe to call from the tick thread alongside ReadNodes.</summary>
    /// <summary>Number of nodes in the cached connection graph (0 ⇒ not built / atlas closed). Diagnostic.</summary>
    public int GraphNodeCount { get { lock (_nodeLock) return _graph.Count; } }

    /// <summary>Cached atlas node canvas address (0 if not detected). Used for ritual-line panel fields.</summary>
    public nint NodeCanvasAddress { get { lock (_nodeLock) return _nodeCanvas; } }

    public readonly record struct AtlasOceanButton(
        nint Element,
        int GridX,
        int GridY,
        bool Visible,
        float ScreenX,
        float ScreenY,
        float ScreenW,
        float ScreenH)
    {
        public (int X, int Y) Chunk => (GridX >> 4, GridY >> 4);
    }

    /// <summary>
    /// Read Atlas2's ocean region buttons from the node canvas. GameHelper identifies these as
    /// non-node children whose row pointer is non-null and whose row index is 2. Visible buttons
    /// represent revealed ocean chunks; hidden buttons are the fog-ship anchors.
    /// </summary>
    public IReadOnlyList<AtlasOceanButton> ReadOceanButtons(float winW, float winH)
    {
        lock (_nodeLock)
        {
            if (_nodeCanvas == 0 || _nodeVtable == 0)
                return Array.Empty<AtlasOceanButton>();

            var first = Ptr(_nodeCanvas + Poe2.UiElement.Children);
            if (first == 0
                || !_reader.TryReadStruct<nint>(_nodeCanvas + Poe2.UiElement.ChildrenEnd, out var last))
                return Array.Empty<AtlasOceanButton>();
            var count = ((long)last - (long)first) / 8;
            if (count is <= 0 or > 20000)
                return Array.Empty<AtlasOceanButton>();

            var result = new List<AtlasOceanButton>(32);
            var projectionElements = new Dictionary<nint, UiElementProjection.Element>(64);
            var projectionParents = new Dictionary<nint, UiElementProjection.Point>(32);
            for (long i = 0; i < count; i++)
            {
                var element = Ptr(first + (nint)(i * 8));
                if (element == 0 || Ptr(element) == _nodeVtable)
                    continue;
                if (Ptr(element + Poe2.AtlasGraph.RegionButtonRowPtr) == 0)
                    continue;
                if (!_reader.TryReadStruct<int>(
                        element + Poe2.AtlasGraph.RegionButtonRowIndex,
                        out var rowIndex)
                    || rowIndex != Poe2.AtlasGraph.OceanRegionButtonRow)
                    continue;
                if (!_reader.TryReadStruct<int>(
                        element + Poe2.AtlasGraph.RegionButtonGrid,
                        out var gridX)
                    || !_reader.TryReadStruct<int>(
                        element + Poe2.AtlasGraph.RegionButtonGrid + 4,
                        out var gridY)
                    || gridX is <= -0x80000 or >= 0x80000
                    || gridY is <= -0x80000 or >= 0x80000)
                    continue;

                _reader.TryReadStruct<uint>(element + Poe2.UiElement.Flags, out var flags);
                var visible = ((flags >> Poe2.UiElement.FlagVisibleBit) & 1) != 0;
                var rect = TryScreenRect(
                    element,
                    winW,
                    winH,
                    projectionElements,
                    projectionParents,
                    out var screen)
                    ? screen
                    : default;
                result.Add(new AtlasOceanButton(
                    element,
                    gridX,
                    gridY,
                    visible,
                    rect.x,
                    rect.y,
                    rect.w,
                    rect.h));
            }
            return result;
        }
    }

    public sealed record RitualLineSnapshot(
        uint LineId,
        IReadOnlyList<(int X, int Y)> Pending,
        IReadOnlyList<(int X, int Y)> Committed,
        IReadOnlyDictionary<(int X, int Y), List<(int X, int Y)>> Candidates,
        IReadOnlyDictionary<int, int> Stats);

    /// <summary>
    /// Read the complete client-side ritual-line state from the active Atlas node-list canvas.
    /// Candidate ordering is preserved because its index is part of the deterministic reward seed.
    /// </summary>
    public bool TryReadRitualLine(out RitualLineSnapshot snapshot)
        => TryReadRitualLine(out snapshot, out _);

    /// <summary>
    /// Diagnostic overload used by the overlay and Research tooling. The status identifies the first
    /// failed boundary without publishing addresses outside the local process.
    /// </summary>
    public bool TryReadRitualLine(out RitualLineSnapshot snapshot, out string status)
    {
        snapshot = new RitualLineSnapshot(
            0,
            Array.Empty<(int, int)>(),
            Array.Empty<(int, int)>(),
            new Dictionary<(int, int), List<(int, int)>>(),
            new Dictionary<int, int>());

        lock (_nodeLock)
        {
            var panel = _nodeCanvas;
            if (panel == 0 || !HierarchicallyVisible(panel))
            {
                status = panel == 0 ? "atlas node canvas unavailable" : "atlas node canvas hidden";
                return false;
            }
            if (!_reader.TryReadStruct<byte>(panel + Poe2.AtlasGraph.RitualPanelLineMode, out var mode))
            {
                status = "ritual line mode unreadable";
                return false;
            }
            if (!AtlasRitualPrediction.IsLineModeActive(mode))
            {
                status = $"ritual line inactive (mode={mode})";
                return false;
            }
            if (!_reader.TryReadStruct<uint>(panel + Poe2.AtlasGraph.RitualPanelLineId, out var lineId))
            {
                status = $"ritual line id unreadable (mode={mode})";
                return false;
            }

            var pending = ReadRitualGridVector(panel + Poe2.AtlasGraph.RitualPanelPendingVec);
            var committed = ReadRitualGridVector(panel + Poe2.AtlasGraph.RitualPanelCommittedVec);
            var tableBegin = Ptr(panel + Poe2.AtlasGraph.RitualCandTableBegin);
            var tableEnd = Ptr(panel + Poe2.AtlasGraph.RitualCandTableEnd);
            var tableBytes = tableBegin == 0 || tableEnd == 0 ? 0L : (long)tableEnd - (long)tableBegin;
            var candidates = ReadRitualCandidateTable(panel);
            if (candidates.Count == 0)
            {
                status = $"candidate table empty (mode={mode}, bytes={tableBytes}, pending={pending.Count}, committed={committed.Count})";
                return false;
            }
            var stats = ReadRitualStats(panel);
            snapshot = new RitualLineSnapshot(lineId, pending, committed, candidates, stats);
            status = $"ritual state ready (mode={mode}, candidates={candidates.Count}, pending={pending.Count}, committed={committed.Count}, stats={stats.Count})";
            return true;
        }
    }

    private List<(int X, int Y)> ReadRitualGridVector(nint vecAddress)
    {
        var result = new List<(int, int)>();
        if (!_reader.TryReadStruct<nint>(vecAddress, out var first) || first == 0) return result;
        if (!_reader.TryReadStruct<nint>(vecAddress + 8, out var last) || last == 0) return result;
        var bytes = (long)last - (long)first;
        if (bytes <= 0 || bytes % 8 != 0 || bytes > 8 * 64L) return result;
        var buffer = new byte[(int)bytes];
        if (_reader.TryReadBytes(first, buffer) < buffer.Length) return result;
        for (var offset = 0; offset < buffer.Length; offset += 8)
            result.Add((BitConverter.ToInt32(buffer, offset), BitConverter.ToInt32(buffer, offset + 4)));
        return result;
    }

    private Dictionary<(int X, int Y), List<(int X, int Y)>> ReadRitualCandidateTable(nint panel)
    {
        var result = new Dictionary<(int, int), List<(int, int)>>();
        if (!_reader.TryReadStruct<nint>(panel + Poe2.AtlasGraph.RitualCandTableBegin, out var begin)
            || !_reader.TryReadStruct<nint>(panel + Poe2.AtlasGraph.RitualCandTableEnd, out var end)
            || begin == 0 || end == 0)
            return result;
        if (begin == _ritualCandidateBegin
            && end == _ritualCandidateEnd
            && _ritualCandidateCache.Count > 0)
            return _ritualCandidateCache;
        var bytes = (long)end - (long)begin;
        var stride = Poe2.AtlasGraph.RitualCandEntryStride;
        if (bytes <= 0 || bytes % stride != 0 || bytes > stride * 65_536L)
            return result;
        var buffer = new byte[(int)bytes];
        if (_reader.TryReadBytes(begin, buffer) < buffer.Length)
            return result;

        var anyCandidates = false;
        for (var offset = 0; offset < buffer.Length; offset += stride)
        {
            var node = (BitConverter.ToInt32(buffer, offset), BitConverter.ToInt32(buffer, offset + 4));
            if (!IsSaneAtlasGrid(node.Item1, node.Item2)) continue;
            var candidates = new List<(int, int)>(5);
            for (var index = 0; index < 5; index++)
            {
                var candidateOffset = offset + 8 + index * 12;
                var candidate = (
                    BitConverter.ToInt32(buffer, candidateOffset),
                    BitConverter.ToInt32(buffer, candidateOffset + 4));
                if (candidate == (0, 0) || !IsSaneAtlasGrid(candidate.Item1, candidate.Item2))
                    continue;
                candidates.Add(candidate);
            }
            anyCandidates |= candidates.Count > 0;
            result[node] = candidates;
        }
        if (!anyCandidates)
            return new Dictionary<(int, int), List<(int, int)>>();
        _ritualCandidateBegin = begin;
        _ritualCandidateEnd = end;
        _ritualCandidateCache = result;
        return _ritualCandidateCache;
    }

    private Dictionary<int, int> ReadRitualStats(nint panel)
    {
        var result = new Dictionary<int, int>();
        var root = Ptr(panel + Poe2.AtlasGraph.RitualStatsRoot);
        var next = root == 0 ? 0 : Ptr(root + Poe2.AtlasGraph.RitualStatsRootNext);
        var holder = next == 0 ? 0 : Ptr(next + Poe2.AtlasGraph.RitualStatsHolder);
        if (holder == 0) return result;
        if (!_reader.TryReadStruct<nint>(holder + Poe2.AtlasGraph.RitualStatsVec, out var begin)
            || !_reader.TryReadStruct<nint>(holder + Poe2.AtlasGraph.RitualStatsVec + 8, out var end)
            || begin == 0 || end == 0)
            return result;
        var bytes = (long)end - (long)begin;
        var stride = Poe2.AtlasGraph.RitualStatsEntryStride;
        if (bytes <= 0 || bytes % stride != 0 || bytes > stride * 8192L)
            return result;
        var buffer = new byte[(int)bytes];
        if (_reader.TryReadBytes(begin, buffer) < buffer.Length)
            return result;
        for (var offset = 0; offset < buffer.Length; offset += stride)
        {
            var id = BitConverter.ToInt32(buffer, offset + Poe2.AtlasGraph.RitualStatsId);
            var value = BitConverter.ToInt32(buffer, offset + Poe2.AtlasGraph.RitualStatsValue);
            if (value != 0)
                result[id] = value;
        }
        return result;
    }

    /// <summary>True if the given grid coord is a vertex in the connection graph (has ≥1 edge). Diagnostic —
    /// a node with no edges can't be a route endpoint.</summary>
    public bool GraphHas((int, int) grid) { lock (_nodeLock) return _graph.ContainsKey(grid); }

    /// <summary>Neighbors of a grid cell in the atlas connection graph (empty if unknown).</summary>
    public bool TryGetNeighbors(int gridX, int gridY, out IReadOnlyList<(int X, int Y)> neighbors)
    {
        lock (_nodeLock)
        {
            if (_graph.TryGetValue((gridX, gridY), out var list) && list.Count > 0)
            {
                neighbors = list;
                return true;
            }
        }
        neighbors = Array.Empty<(int, int)>();
        return false;
    }

    public List<(int X, int Y)>? FindPath((int X, int Y) start, (int X, int Y) goal)
    {
        lock (_nodeLock)
        {
            if (!_graph.ContainsKey(start) || !_graph.ContainsKey(goal)) return null;
            if (start == goal) return new List<(int X, int Y)> { start };
            return FindPathOnGraph(_graph, start, goal);
        }
    }

    public List<(int X, int Y)>? FindPathFromAccessible(IEnumerable<(int X, int Y)> starts, (int X, int Y) goal)
    {
        lock (_nodeLock)
        {
            if (!_graph.ContainsKey(goal)) return null;
            return MultiSourceShortestPath(_graph, starts, goal);
        }
    }

    /// <summary>
    /// Resolve many destinations from one accessible frontier with a single BFS. <paramref name="noPass"/>
    /// nodes may be destinations but are never sources or expanded, matching Atlas2's routing exclusions.
    /// </summary>
    public Dictionary<(int X, int Y), List<(int X, int Y)>> FindPathsFromAccessible(
        IEnumerable<(int X, int Y)> starts,
        IEnumerable<(int X, int Y)> goals,
        IReadOnlySet<(int X, int Y)>? noPass = null)
    {
        lock (_nodeLock)
            return MultiSourceShortestPaths(_graph, starts, goals, noPass);
    }

    private static List<(int X, int Y)>? FindPathOnGraph(
        IReadOnlyDictionary<(int X, int Y), List<(int X, int Y)>> graph,
        (int X, int Y) start,
        (int X, int Y) goal)
    {
        static float Dist((int X, int Y) a, (int X, int Y) b)
        { float dx = a.X - b.X, dy = a.Y - b.Y; return MathF.Sqrt(dx * dx + dy * dy); }

        var cameFrom = new Dictionary<(int, int), (int, int)>();
        var gScore = new Dictionary<(int, int), float> { [start] = 0f };
        var open = new PriorityQueue<(int, int), float>();
        open.Enqueue(start, Dist(start, goal));

        while (open.Count > 0)
        {
            var cur = open.Dequeue();
            if (cur == goal)
            {
                var path = new List<(int X, int Y)> { cur };
                while (cameFrom.TryGetValue(cur, out var prev)) { cur = prev; path.Add(cur); }
                path.Reverse();
                return path;
            }
            if (!graph.TryGetValue(cur, out var neighbours)) continue;
            var baseG = gScore[cur];
            foreach (var nb in neighbours)
            {
                var tentative = baseG + Dist(cur, nb);
                if (gScore.TryGetValue(nb, out var old) && tentative >= old) continue;
                cameFrom[nb] = cur;
                gScore[nb] = tentative;
                open.Enqueue(nb, tentative + Dist(nb, goal));
            }
        }
        return null;
    }

    public static List<(int X, int Y)>? MultiSourceShortestPath(
        IReadOnlyDictionary<(int X, int Y), List<(int X, int Y)>> graph,
        IEnumerable<(int X, int Y)> starts,
        (int X, int Y) goal)
    {
        var paths = MultiSourceShortestPaths(graph, starts, [goal]);
        return paths.TryGetValue(goal, out var path) ? path : null;
    }

    public static Dictionary<(int X, int Y), List<(int X, int Y)>> MultiSourceShortestPaths(
        IReadOnlyDictionary<(int X, int Y), List<(int X, int Y)>> graph,
        IEnumerable<(int X, int Y)> starts,
        IEnumerable<(int X, int Y)> goals,
        IReadOnlySet<(int X, int Y)>? noPass = null)
    {
        noPass ??= new HashSet<(int, int)>();
        var wanted = goals.Where(graph.ContainsKey).ToHashSet();
        var result = new Dictionary<(int, int), List<(int, int)>>();
        if (wanted.Count == 0) return result;
        var queue = new Queue<(int X, int Y)>();
        var seen = new HashSet<(int X, int Y)>();
        var cameFrom = new Dictionary<(int X, int Y), (int X, int Y)>();

        foreach (var s in starts)
        {
            if (!graph.ContainsKey(s) || noPass.Contains(s) || !seen.Add(s)) continue;
            queue.Enqueue(s);
            if (wanted.Remove(s))
                result[s] = [s];
        }
        if (queue.Count == 0 || wanted.Count == 0) return result;

        while (queue.Count > 0 && wanted.Count > 0)
        {
            var cur = queue.Dequeue();
            if (noPass.Contains(cur)) continue;
            if (!graph.TryGetValue(cur, out var neighbours)) continue;
            foreach (var nb in neighbours)
            {
                if (!seen.Add(nb)) continue;
                cameFrom[nb] = cur;
                if (wanted.Remove(nb))
                {
                    var path = new List<(int X, int Y)> { nb };
                    var p = nb;
                    while (cameFrom.TryGetValue(p, out var prev))
                    {
                        p = prev;
                        path.Add(p);
                    }
                    path.Reverse();
                    result[nb] = path;
                    if (wanted.Count == 0) break;
                }
                queue.Enqueue(nb);
            }
        }
        return result;
    }

    /// <summary>
    /// Everything a node holds, by the names players see: its list of content rows, its stats, the icons on it, and its
    /// headline. Each source misses some of it (icons only exist on screen), so they are joined.
    /// </summary>
    private (string mapCode, string map, string[] content, string[] badges, int contentCount) ResolveTags(nint el, int gridX, int gridY)
    {
        var mapCode = "";
        var mapRow = Ptr(el + Poe2.AtlasNode.MapNodeId);
        if (mapRow != 0)
        {
            var w = Ptr(mapRow);
            var code = w != 0 ? _reader.ReadStringUtf16(w, 64) : "";
            if (!IsAtlasAreaCode(code)) { var w2 = Ptr(w); code = w2 != 0 ? _reader.ReadStringUtf16(w2, 64) : code; }
            if (IsAtlasAreaCode(code)) mapCode = code;
        }
        var known = mapCode.Length > 0 ? AtlasCatalog.Shared.Map(mapCode) : null;
        var map = known?.Name ?? "";
        if (known is null && mapCode.Length > 0)
        {
            // A map newer than the list: the game has the name.
            var area = Ptr(el + Poe2.AtlasNode.WorldArea);
            var name = area == 0 ? "" : _reader.ReadStringUtf16(Ptr(area + Poe2.AtlasRow.AreaName), 64);
            map = LooksLikeName(name) ? name : AtlasCatalog.Shared.MapName(mapCode);
        }

        var tags = new List<string>(4);
        foreach (var row in ReadVector(el + Poe2.AtlasNode.ContentVec, 64))
            AddUnique(tags, ContentName(row + ContentBadgeBase));

        var stats = ReadVector(el + Poe2.AtlasNode.StatVec, 8 * 128);
        for (var i = 0; i + 8 <= stats.Length; i += 8)
            if (BitConverter.ToInt32(stats, i + 4) > 0)
                AddUnique(tags, StatContentName(BitConverter.ToInt32(stats, i)));

        var headline = Ptr(Ptr(el + Poe2.AtlasNode.Content) + Poe2.AtlasRow.Headline);
        if (headline != 0) AddUnique(tags, ContentRowName(headline));

        if (mapCode.StartsWith("ExpeditionSubArea", StringComparison.Ordinal)) AddUnique(tags, "Powerful Map Boss");
        else if (mapCode.StartsWith("ExpeditionLogBook", StringComparison.Ordinal)) AddUnique(tags, "Grand Expedition");

        var icons = ReadBadgeContentNames(el);
        var place = (gridX, gridY, mapCode);
        if (_reader.TryReadStruct<byte>(el + Poe2.AtlasNode.Flags, out var status) && (status & AtlasNodeState.CompletedBit) != 0)
            _seenIcons.Remove(place);
        else
        {
            if (!_seenIcons.TryGetValue(place, out var seen) && icons.Count > 0) _seenIcons[place] = seen = new(StringComparer.OrdinalIgnoreCase);
            seen?.UnionWith(icons);
            if (seen is not null) icons = [.. seen];
        }
        foreach (var name in icons) AddUnique(tags, name);

        AddDerivedContent(tags, known?.Tags ?? []);

        var badges = new List<string>(4);
        foreach (var t in tags)
            if (AtlasCatalog.Shared.ContentInfoFor(t) is { } ci)
                AddUnique(badges, ci.Abbrev);

        return (mapCode, map, tags.Count == 0 ? NoTags : tags.ToArray(), badges.Count == 0 ? NoTags : badges.ToArray(), tags.Count);
    }

    /// <summary>The boss's tier comes from the map, and a corrupted map with a strong boss is a Corrupted Nexus (GameHelper's rules).</summary>
    internal static void AddDerivedContent(List<string> tags, IReadOnlyList<string> mapTags)
    {
        var boss = tags.FindIndex(t => t.Equals("Powerful Map Boss", StringComparison.OrdinalIgnoreCase));
        if (boss < 0) return;
        if (mapTags.Contains("pinnacle")) tags[boss] = "Pinnacle Map Boss";
        else if (mapTags.Contains("deadlyboss")) tags[boss] = "Deadly Map Boss";
        if (tags.Contains("Corruption") && !mapTags.Contains("arbiter")) AddUnique(tags, "Corrupted Nexus");
    }

    private static string StatContentName(int stat)
        => stat == Poe2.GameStatIds.MapNodeHasDelirium ? "Delirium"
        : stat == Poe2.GameStatIds.MapNodeHasAbyss ? "Abyss"
        : stat == Poe2.GameStatIds.MapNodeHasRitual ? "Ritual"
        : stat == Poe2.GameStatIds.MapNodeHasBreach ? "Breach"
        : stat == Poe2.GameStatIds.MapNodeHasIncursion ? "Vaal Beacons"
        : stat == Poe2.GameStatIds.MapHasPowerfulBoss ? "Powerful Map Boss"
        : stat == Poe2.GameStatIds.MapHasAbyssBoss ? "Abyss Boss"
        : stat == Poe2.GameStatIds.MapGivesAtlasPoint ? "Atlas Point"
        : stat == Poe2.GameStatIds.MapHasGrandMirror || stat == Poe2.GameStatIds.MapIsGrandMirrorQuest ? "Grand Mirror"
        : stat == Poe2.GameStatIds.MapIsCorrupted ? "Corruption"
        : "";

    private byte[] ReadVector(nint address, int maxBytes)
    {
        if (!_reader.TryReadStruct<StdVector>(address, out var vec) || !IsCanon(vec.First)) return [];
        var length = (long)vec.Last - vec.First;
        if (length <= 0 || length > maxBytes) return [];
        var bytes = new byte[length];
        return _reader.TryReadBytes(vec.First, bytes) == length ? bytes : [];
    }

    // ── content table ──

    private const int ContentBadgeBase = 100;    // an icon's id is its row in the content table + this
    private nint _contentTable;                  // first row
    private readonly Dictionary<int, string> _contentRows = new();

    /// <summary>The game's table of map content, found from the headline of any node. New content then gets its name without an update.</summary>
    private void FindContentTable(nint firstNode, long count)
    {
        if (_contentTable != 0) return;
        for (long i = 0; i < count; i++)
        {
            var row = Ptr(Ptr(Ptr(firstNode + (nint)(i * 8)) + Poe2.AtlasNode.Content) + Poe2.AtlasRow.Headline);
            if (row == 0 || ContentId(row).Length == 0) continue;
            for (var back = 0; back < 1000 && ContentId(row).Length > 0; back++, row -= Poe2.AtlasRow.ContentStride)
                if (ContentId(row) == "PowerfulMapBoss") { _contentTable = row; return; }
            return;
        }
    }

    private string ContentId(nint row)
    {
        var id = _reader.ReadStringUtf16(Ptr(row + Poe2.AtlasRow.ContentId), 64);
        return id.Length >= 3 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? id : "";
    }

    private string ContentRowName(nint row)
    {
        if (AtlasCatalog.Shared.MapContentNameForId(ContentId(row)) is { } known) return known;
        var name = _reader.ReadStringUtf16(Ptr(row + Poe2.AtlasRow.HeadlineName), 64).Replace('\u00A0', ' ').Trim();
        return LooksLikeName(name) ? name : "";
    }

    /// <summary>Name of the content an icon id stands for. Ids from 1000 up are not in the table (1000 = corruption).</summary>
    private string ContentName(int badgeId)
    {
        if (_contentRows.TryGetValue(badgeId, out var name)) return name;
        var row = badgeId - ContentBadgeBase;
        if (_contentTable == 0 || row is < 0 or >= 900)
            return AtlasCatalog.Shared.MapContentNameForBadgeId((uint)badgeId) ?? "";
        var at = _contentTable + row * Poe2.AtlasRow.ContentStride;
        return _contentRows[badgeId] = ContentId(at).Length > 0 ? ContentRowName(at) : "";
    }

    private List<string> ReadBadgeContentNames(nint el)
    {
        var names = new List<string>(4);
        // Fast path: GameHelper layout (child[0] → child[0] → badge icons).
        var nodeChild = ChildAt(el, 0);
        var contentContainer = ChildAt(nodeChild, 0);
        if (contentContainer != 0)
            CollectBadgeNamesFromContainer(contentContainer, names);

        // Gamepad UI can insert extra wrappers — shallow BFS for badge ids (AtlasNode.BadgeId).
        if (names.Count == 0)
            CollectBadgeNamesBfs(el, names);
        return names;
    }

    private void CollectBadgeNamesFromContainer(nint contentContainer, List<string> names)
    {
        var first = Ptr(contentContainer + Poe2.UiElement.Children);
        if (first == 0 || !_reader.TryReadStruct<nint>(contentContainer + Poe2.UiElement.ChildrenEnd, out var last))
            return;
        var count = ((long)last - (long)first) / 8;
        if (count is <= 0 or > 16) return;

        for (long i = 0; i < count; i++)
        {
            var badge = Ptr(first + (nint)(i * 8));
            TryAddBadgeName(badge, names);
        }
    }

    private void CollectBadgeNamesBfs(nint root, List<string> names)
    {
        var queue = new Queue<(nint El, int Depth)>();
        var visited = new HashSet<nint>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0 && names.Count < 16 && visited.Count < 48)
        {
            var (cur, depth) = queue.Dequeue();
            if (cur == 0 || !visited.Add(cur) || depth > 5) continue;
            if (cur != root)
                TryAddBadgeName(cur, names);

            var first = Ptr(cur + Poe2.UiElement.Children);
            if (first == 0 || !_reader.TryReadStruct<nint>(cur + Poe2.UiElement.ChildrenEnd, out var last))
                continue;
            var count = ((long)last - (long)first) / 8;
            if (count is <= 0 or > 32) continue;
            for (long i = 0; i < count; i++)
                queue.Enqueue((Ptr(first + (nint)(i * 8)), depth + 1));
        }
    }

    private void TryAddBadgeName(nint badge, List<string> names)
    {
        if (badge == 0) return;
        if (!_reader.TryReadStruct<uint>(badge + Poe2.AtlasNode.BadgeId, out var id)) return;
        id &= 0xFFFF;
        AddUnique(names, id == Poe2.GameStatIds.MapHasGrandMirror ? "Grand Mirror" : ContentName((int)id));
    }

    private nint ChildAt(nint el, int index)
    {
        if (el == 0 || index < 0) return 0;
        var first = Ptr(el + Poe2.UiElement.Children);
        if (first == 0 || !_reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last)) return 0;
        var count = ((long)last - (long)first) / 8;
        if (index >= count || count is <= 0 or > 10000) return 0;
        return Ptr(first + (nint)(index * 8));
    }

    internal static void AddUnique(List<string> list, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        // "[DNT] …" = the game's own do-not-translate placeholders, never shown to players.
        if (value.StartsWith("[DNT", StringComparison.OrdinalIgnoreCase)) return;
        foreach (var existing in list)
            if (string.Equals(existing, value, StringComparison.OrdinalIgnoreCase)) return;
        list.Add(value);
    }

    private static bool LooksLikeName(string s) => s.Length is >= 3 and <= 64 && s[0] is >= ' ' and < (char)0x7f;

    /// <summary>Cheap "is the Atlas screen open?" gate — delegates to <see cref="AtlasPanelLocator"/>.</summary>
    private bool AtlasPanelOpen(nint inGameState)
        => AtlasPanelLocator.IsAtlasOpen(_reader, inGameState);

    /// <summary>True iff the element and all ancestors (via Parent +0xB8) have the local visible bit set
    /// — i.e. actually shown. Cheap (~6 reads); used to detect "the Atlas screen is open".</summary>
    private bool HierarchicallyVisible(nint el)
    {
        var cur = el; var guard = 0;
        while (cur != 0 && guard++ < 16)
        {
            if (!_reader.TryReadStruct<uint>(cur + Poe2.UiElement.Flags, out var fl)) return false;
            if (((fl >> Poe2.UiElement.FlagVisibleBit) & 1) == 0) return false;
            var par = Ptr(cur + Poe2.UiElement.Parent);
            if (par == cur) break;
            cur = par;
        }
        return true;
    }

    /// <summary>BFS the atlas panel subtree; the atlas-node class is the vtable whose instances spread
    /// across many distinct biome values (0..12) — generic elements are all biome 0. Cache that vtable +
    /// the nodes' common parent (the canvas container).</summary>
    private bool DetectNodeClass(nint inGameState)
    {
        LastDetectFailure = null;
        if (TryResolveGameHelperNodeList(inGameState, out var ghNodeList) && TryInitializeNodeCanvas(ghNodeList))
            return true;

        // The page's place is known, so its nodes are simply not there yet. Searching the whole UI took 0.4 s per try.
        if (AtlasPanelLocator.TryGetAtlasPage(_reader, inGameState, out var knownPage, out _, out _) && knownPage == ghNodeList)
        {
            LastDetectFailure = "the Atlas page has no map nodes yet";
            return false;
        }

        // Fingerprint missed — BFS under the UiRootStruct manager (not the outer UiRoot tree).
        var root = _cachedUiManager;
        if (root == 0 && AtlasPanelLocator.TryResolveNodeList(_reader, inGameState, out _, out root))
            _cachedUiManager = root;
        if (root == 0)
        {
            LastDetectFailure = $"UiRootStruct manager not found (InGameState+0x{Poe2.InGameState.KeyboardUiRootStructPtr:X} / +0x{Poe2.InGameState.GamepadUiRootStructPtr:X})";
            return false;
        }

        var queue = new Queue<nint>(); queue.Enqueue(root);
        var visited = new HashSet<nint>();
        var byVtable = new Dictionary<nint, List<nint>>();
        while (queue.Count > 0 && visited.Count < 200000)
        {
            var el = queue.Dequeue();
            if (el == 0 || !visited.Add(el) || Ptr(el + Poe2.UiElement.Self) != el) continue;
            var vt = Ptr(el);
            if (vt != 0) (byVtable.TryGetValue(vt, out var l) ? l : byVtable[vt] = new()).Add(el);
            var first = Ptr(el + Poe2.UiElement.Children);
            if (first != 0 && _reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last))
            {
                var n = ((long)last - (long)first) / 8;
                if (n is > 0 and <= 16384) for (long k = 0; k < n; k++) queue.Enqueue(Ptr(first + (nint)(k * 8)));
            }
        }

        var ranked = new List<(nint vt, int count, int biomes, int modalW)>();
        foreach (var (vt, list) in byVtable)
        {
            if (list.Count < 30) continue;
            var valid = 0;
            var biomes = new HashSet<int>();
            var widths = new Dictionary<int, int>();
            foreach (var el in list.Take(400))
            {
                if (!TryReadAtlasNodeIdentity(el, out _, out _, out var w, out _, out var data))
                    continue;
                valid++;
                var biome = ReadNodeBiomeForDetect(el, data);
                if (biome <= Poe2.AtlasNode.MaxBiome) biomes.Add(biome);
                var iw = (int)w;
                widths[iw] = widths.GetValueOrDefault(iw) + 1;
            }
            if (valid < 30) continue;
            var modalW = widths.Count == 0 ? 0 : widths.OrderByDescending(k => k.Value).First().Key;
            ranked.Add((vt, valid, biomes.Count, modalW));
        }

        if (ranked.Count == 0)
        {
            LastDetectFailure = $"no vtable with ≥30 instances under atlas panel (visited {visited.Count} elements)";
            return false;
        }

        // Prefer ~40×40 + biome spread ≥3 + highest count (validated live).
        var pick = ranked.Where(r => r.modalW is >= 28 and <= 56 && r.biomes >= 3)
            .OrderByDescending(r => r.count).FirstOrDefault();
        if (pick.vt == 0)
            pick = ranked.Where(r => r.modalW is >= 20 and <= 80 && r.count >= 80)
                .OrderByDescending(r => r.count).FirstOrDefault();
        if (pick.vt == 0)
            pick = ranked.OrderByDescending(r => r.biomes).ThenByDescending(r => r.count).First();
        if (pick.vt == 0 || pick.count < 30)
        {
            LastDetectFailure = $"no qualifying node class (best {pick.count} instances, {pick.biomes} biomes)";
            return false;
        }

        _nodeVtable = pick.vt;
        var nodeList = byVtable[pick.vt]
            .Where(el => TryReadAtlasNodeIdentity(el, out _, out _, out _, out _, out _))
            .ToList();
        var parentCount = new Dictionary<nint, int>();
        foreach (var el in nodeList)
        {
            var p = Ptr(el + Poe2.UiElement.Parent);
            if (p != 0) parentCount[p] = parentCount.GetValueOrDefault(p) + 1;
        }
        if (parentCount.Count == 0)
        {
            LastDetectFailure = "node class found but no parent canvas";
            return false;
        }
        _nodeCanvas = parentCount.OrderByDescending(k => k.Value).First().Key;
        var childCount = parentCount[_nodeCanvas];
        if (childCount < 8)
        {
            LastDetectFailure = $"canvas has only {childCount} node children (expected hundreds)";
            _nodeCanvas = 0;
            _nodeVtable = 0;
            return false;
        }

        _currentMarker = 0;
        var nodeSet = new HashSet<nint>(nodeList);
        foreach (var el in byVtable.Values.SelectMany(v => v))
        {
            if (nodeSet.Contains(el)) continue;
            var p = Ptr(el + Poe2.AtlasGraph.CurrentMarkerNodePtr);
            if (p != 0 && nodeSet.Contains(p)) { _currentMarker = el; break; }
        }

        return true;
    }

    private bool TryResolveGameHelperNodeList(nint inGameState, out nint nodeList)
    {
        nodeList = 0;
        if (!AtlasPanelLocator.TryResolveNodeList(_reader, inGameState, out nodeList, out var mgr))
            return false;

        if (_cachedUiManager != 0 && mgr != _cachedUiManager)
            Invalidate();
        _cachedUiManager = mgr;
        return true;
    }

    private const uint GhAtlasNodeListFlags = 0x00502EF3;
    private const uint GhVisibleMask = 0x800u;

    private bool TryInitializeNodeCanvas(nint canvas)
    {
        var first = Ptr(canvas + Poe2.UiElement.Children);
        if (first == 0 || !_reader.TryReadStruct<nint>(canvas + Poe2.UiElement.ChildrenEnd, out var last))
            return false;
        var count = ((long)last - (long)first) / 8;
        if (count is <= 0 or > 20000) return false;

        var byVtable = new Dictionary<nint, List<nint>>();
        var markerCandidates = new List<nint>();
        for (long i = 0; i < count; i++)
        {
            var child = Ptr(first + (nint)(i * 8));
            if (child == 0 || Ptr(child + Poe2.UiElement.Self) != child) continue;
            if (!_reader.TryReadStruct<uint>(child + Poe2.UiElement.Flags, out var flags)) continue;
            if ((flags & ~GhVisibleMask) == (GhAtlasNodeListFlags & ~GhVisibleMask) && (flags & GhVisibleMask) != 0)
                markerCandidates.Add(child);
            if (!TryReadAtlasNodeIdentity(child, out _, out _, out _, out _, out _)) continue;
            var vt = Ptr(child);
            if (vt != 0) (byVtable.TryGetValue(vt, out var l) ? l : byVtable[vt] = new()).Add(child);
        }

        if (byVtable.Count == 0) return false;
        var pick = byVtable
            .Select(kv => (vt: kv.Key, nodes: kv.Value, maps: kv.Value.Take(400).Count(n => ReadNodeData(n).MapCode.Length > 0), biomes: CountBiomes(kv.Value)))
            .Where(x => x.nodes.Count >= 8 || x.maps > 0)
            // Only map nodes lead to a map; the page holds even more fog pieces, which look the same otherwise.
            .OrderByDescending(x => x.maps)
            .ThenByDescending(x => x.biomes)
            .ThenByDescending(x => x.nodes.Count)
            .FirstOrDefault();
        if (pick.vt == 0) return false;

        _nodeCanvas = canvas;
        _nodeVtable = pick.vt;
        _currentMarkerCandidates.Clear();
        _currentMarkerCandidates.AddRange(markerCandidates);
        _currentMarker = 0;

        var nodeSet = new HashSet<nint>(pick.nodes);
        for (long i = 0; i < count; i++)
        {
            var child = Ptr(first + (nint)(i * 8));
            if (child == 0 || nodeSet.Contains(child)) continue;
            var p = Ptr(child + Poe2.AtlasGraph.CurrentMarkerNodePtr);
            if (p != 0 && nodeSet.Contains(p)) { _currentMarker = child; break; }
        }

        return true;
    }

    private int CountBiomes(IReadOnlyList<nint> nodes)
    {
        var biomes = new HashSet<byte>();
        foreach (var node in nodes.Take(400))
        {
            var data = ReadNodeData(node);
            var biome = ReadNodeBiomeForDetect(node, data);
            if (biome <= Poe2.AtlasNode.MaxBiome) biomes.Add(biome);
        }
        return biomes.Count;
    }
}
