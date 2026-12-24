using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using NumVec2 = System.Numerics.Vector2;
using POE2Radar.Core;
using POE2Radar.Core.Campaign;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Campaign;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Diagnostics;
using POE2Radar.Overlay.Input;
using POE2Radar.Overlay.Native;
using POE2Radar.Overlay.Navigation;
using POE2Radar.Overlay.Stealth;
using POE2Radar.Overlay.UI;
using POE2Radar.Overlay.Web;
using PathCell = POE2Radar.Core.Pathfinding.PathCell;
using GameHelperRadarProjection = POE2Radar.Core.Pathfinding.GameHelperRadarProjection;
using RoutePlanStatus = POE2Radar.Core.Pathfinding.RoutePlanStatus;

namespace POE2Radar.Overlay;

/// <summary>
/// Drives the PoE2 radar: per-tick resolve chain → read player/entities/terrain/map → render.
/// Primarily read-side; explicitly enabled QoL features may send guarded input. Render, live-player,
/// world-scan, HP-bar, and metrics work all use separate configurable
/// cadences so the overlay can draw smoothly without multiplying memory reads.
/// </summary>
public sealed partial class RadarApp : IDisposable
{
    private readonly ProcessHandle _process;
    private readonly MemoryReader _reader;
    private readonly Poe2Live _live;
    private readonly Poe2Atlas _atlas;
    private ImGuiRadarOverlay? _imguiOverlay;
    private Thread? _imguiThread;
    private int _imguiOverlayGeneration;
    private SettingsUiHost? _settingsUi;
    private readonly ApiServer _api;
    private readonly RadarSettings _settings;
    private readonly CampaignSession _campaignSession;
    private readonly object _campaignGate = new();
    private volatile CampaignView _campaignView = CampaignView.Empty;
    private volatile CampaignPathView _campaignPath = CampaignPathView.Empty;
    private readonly HiddenEntities _hidden;
    private readonly WatchedEntities _watched;
    private readonly LandmarkPatterns _landmarkPatterns;
    private readonly DisplayRules _displayRules;
    private readonly ZoneEntityOverrides _zoneOverrides;
    private readonly DisplayRuleEngine _ruleEngine;
    private readonly LandmarkStore _landmarkStore;
    private int _landmarkGen;
    private int _displayRulesGen;
    private int _landmarkStoreGen;
    private int _appliedClusterGap;
    private nint _areaInstanceForApi;   // current AreaInstance, for the /api/tiles tile-path lookup
    private nint _playerRender;         // the player's Render component, read by the overlay thread
    private nint _inGameStateForApi;    // current InGameState, for the /api/atlas node read
    private volatile RadarState _state = RadarState.Empty;
    private volatile WorldSnapshot _snapshot = WorldSnapshot.Empty;
    private readonly MemoryReader _worldReader;
    private readonly Poe2Live _worldLive;
    private readonly Thread _worldThread;
    private readonly object _trackerGate = new();
    private readonly PerfAccumulator _perf = new();
    private readonly ProcessMetricsSampler _processMetrics;
    private PerfSnapshot _perfSnapshot = PerfSnapshot.Empty;
    private volatile float _worldTickMs;
    private readonly PerformanceCadence _liveCadence = new();
    private readonly PerformanceCadence _hpBarCadence = new();
    private readonly PerformanceCadence _atlasRouteCadence = new();
    private readonly VisualMotionSmoother _visualSmoother = new();
    private LiveFrameState _liveFrame = LiveFrameState.Empty;
    private volatile bool _mainLandmarksInvalid;
    private bool _atlasWarmupDone;

    // ── Atlas overlay: live node highlights (takes precedence over the radar when the atlas is open). ──
    private readonly object _atlasLock = new();
    private readonly HashSet<nint> _atlasSel = new();   // selected node element addresses (from the dashboard)
    private volatile bool _atlasOpen;
    private List<AtlasMark> _atlasMarks = new();         // built each world tick (tick thread only)
    private volatile IReadOnlyList<AtlasMark> _atlasMarksPublish = Array.Empty<AtlasMark>(); // snapshot for render thread
    private IReadOnlyList<NumVec2> _atlasRoutePublish = Array.Empty<NumVec2>();
    private IReadOnlyList<AtlasRouteLine> _atlasRoutesPublish = Array.Empty<AtlasRouteLine>();
    private Dictionary<nint, int> _atlasRouteHopsCache = new();
    private List<AtlasTagCatalogEntry> _atlasTagCatalog = new(); // distinct tags/maps for overlay Settings → Atlas
    private DateTime _nextInspectAt = DateTime.MinValue; // F10 hotkey debounce
    // F10 route workflow (manual, no memory-marker dependency): 1st F10 sets START tile, 2nd sets END tile
    // (and routes between them through the connection graph), 3rd resets. Stored by GRID coord so they
    // survive pan/zoom and the tiles going off-screen.
    private (int X, int Y)? _atlasStartGrid;
    private (int X, int Y)? _atlasGoalGrid;
    private NumVec2? _atlasStartPt, _atlasEndPt; // start/end in canvas relPos (for the markers), per tick
    private List<NumVec2> _atlasRoute = new();   // graph path start→end in canvas relPos (empty if none)
    private NumVec2? _atlasCurrentPt;
    private DateTime _atlasGoodAt = DateTime.MinValue; // last tick we read nodes — debounces transient misses
    private long _lastAtlasContentSig;   // highlight/tag/catalog signature — skips tag-catalog rebuild only (not positions)
    private bool _builtAtlasOnce;        // marks built at least once this atlas session
    // Live atlas zoom (= canvas/node scale @ +0x130; 0.85 max-out … larger zoomed in). relPos is read
    // live (pan baked in) and the projection scales by this zoom, so rings track pan AND zoom.
    private volatile float _atlasZoom = 0.85f;
    private List<Poe2Atlas.AtlasNodeLive> _atlasNodesCache = new();
    private readonly object _atlasNodesCacheLock = new();
    private Poe2Live.MapViews _cachedMaps;
    private float _atlasUpdateMs;
    private volatile UpdateChecker.Result? _update;   // GitHub version check (best-effort, set async at startup)
    // Atlas projection is derived live from the game window height (UIscale = winH/1600 × live zoom) in
    // AtlasProjection — resolution-correct, no calibration. (The 1080p reference: scale = (1080/1600)×0.85
    // ≈ 0.574 at max zoom-out, offset 0.)

    /// <summary>Directory holding the user config files (shared with <see cref="RadarSettings"/>).</summary>
    private static string ConfigDir => Path.Combine(AppContext.BaseDirectory, "config");

    private List<Poe2Live.EntityDot> _entities = new();
    private int _lastLoggedAwakeCount = -1;
    private string? _lastAtlasDiagLog;
    private string? _lastAtlasFilterLog;
    private DateTime _atlasPanelOpenSince = DateTime.MinValue;
    private int _lastLoggedSleepingCount = -1;
    // Monster HP-bar pipeline. _hpSpecs (style + which mobs get a bar) is rebuilt at WORLD rate from the
    // resolved rules; _hpFrame (live position + HP) is rebuilt every RENDER frame from cheap per-mob reads
    // so bars track moving monsters smoothly without re-enumerating/re-resolving thousands of entities.
    // Published into the RenderContext and enumerated on the ImGui render thread, so it must never be
    // mutated in place — each frame we swap in a FRESH list (volatile publish) to avoid a cross-thread
    // "collection modified" crash in DrawNameplates.
    private volatile HpBarTarget[] _hpFrame = Array.Empty<HpBarTarget>();
    private IReadOnlyList<Poe2Live.Landmark> _landmarks = Array.Empty<Poe2Live.Landmark>();
    private IReadOnlyList<Poe2Live.ServerMinimapIcon> _serverIcons = Array.Empty<Poe2Live.ServerMinimapIcon>();
    private Poe2Live.TerrainData? _worldTerrain;
    private uint _areaHash;
    private nint _lastAreaInstance;
    private nint _gameHwnd;
    private string _mapDiag = "";
    private volatile bool _shutdown;
    private volatile bool _renderingEnabled = true;

    // ── Auto-flask (opt-in input). Foreground + in-game gated; F8 master kill-switch.
    //    Flask keys are configurable in RadarSettings (LifeKey/ManaKey). ──
    private bool _autoFlask = true;                        // auto-on; toggle with F8
    private DateTime _lifeFiredAt = DateTime.MinValue, _manaFiredAt = DateTime.MinValue;
    private DateTime _nextToggleAt = DateTime.MinValue;
    private DateTime _nextQuitAt = DateTime.MinValue;
    private DateTime _nextPathKeyAt = DateTime.MinValue;
    private DateTime _nextAutoPathToggleAt = DateTime.MinValue;
    private DateTime _nextRenderToggleAt = DateTime.MinValue;
    private DateTime _nextBrowserAt = DateTime.MinValue;
    private DateTime _nextSettingsAt = DateTime.MinValue;
    private bool _lootDetailsKeyWasDown;
    private bool _hideKeyWasDown;
    private bool _trackKeyWasDown;
    private bool _settingsWereOpen;
    private MapFrame _lastMapFrame;
    private MapFrame _lastMiniMapFrame;
    private NumVec2 _lastPlayerGrid;
    private string? _cursorInspectTitle;
    private string? _cursorInspectMeta;
    private float _hpPct = 100f, _manaPct = 100f, _esPct = 100f;
    private string _flaskNote = "";
    private string _areaCode = "";
    private int _charLevel;
    private float[]? _cameraMatrix;

    // Render inputs rebuilt at world rate (30 Hz), not per render frame.

    // ── Phase 1: exploration fog + draw-only path guidance (all gated by RadarSettings flags). ──
    // Unified navigation targets: a single list built each world tick from BOTH terrain-tile
    // landmarks AND entity POIs (bosses, expedition, waypoints…), each addressed by a STABLE STRING
    // id ("t:<path>" / "e:<entityId>"). Multi-select: each selected target draws its OWN full A*
    // route in its OWN color (by selection-order slot). F6 adds the nearest not-yet-selected target;
    // F7 clears the whole selection; clicking a legend row toggles that target. Selection is capped
    // at the palette size so colors stay distinct (and per-tick planning stays bounded). On a zone
    // change the selection is cleared, then the persistent auto-nav patterns re-select matching
    // targets in the new zone.
    private const int MaxSelectedTargets = 8;
    // Background route planner (single reused PathPlanner on a worker thread) + one RouteTracker per
    // selected id. The tick thread does only CHEAP per-tick maintenance (cursor advance) and rebuilds
    // _selectedPaths from the trackers; the worker does all planning. See BackgroundReplanner / RouteTracker.
    private readonly ConcurrentQueue<Action> _commandQueue = new();
    private readonly OffsetFileWatcher _offsetFile;
    private readonly BackgroundReplanner _replanner = new();
    private readonly Dictionary<string, RouteTracker> _trackers = new(); // one per selected id; OWNED by the tick thread
    private RouteTracker _campaignRouteTracker = new();
    private string _campaignRouteTargetId = "";
    private List<NavTarget> _navTargets = new();                         // unified targets, rebuilt each world tick
    private PathCell[] _worldDoorOverrides = Array.Empty<PathCell>();
    private readonly record struct TargetSnapshot(
        string Label,
        NumVec2 Grid,
        bool IsEntity,
        DateTime LastSeenUtc,
        int TileCount,
        int GoalSearchRadius,
        PathCell[] RouteAnchors);
    private readonly record struct TargetSnapshotKey(uint AreaHash, string TargetId);
    private readonly record struct TargetRenderInfo(
        string Id,
        string Label,
        NumVec2 Grid,
        bool IsEntity,
        NavTargetStatus Status,
        int TileCount,
        int GoalSearchRadius,
        PathCell[] RouteAnchors);
    private readonly object _targetSnapshotLock = new();
    private readonly Dictionary<TargetSnapshotKey, TargetSnapshot> _targetSnapshots = new();
    // The ONLY state shared with the HTTP/API thread. Every read/iterate/mutate of _selectedIds is
    // done under _navLock (snapshot to a local, then work outside the lock). Trackers are reconciled
    // from this list on the tick thread only — mutators (in-game + API) just edit _selectedIds.
    private readonly object _navLock = new();
    private readonly List<string> _selectedIds = new();                  // selected target ids (order drives the color slot)
    private readonly HashSet<string> _autoSelectedIds = new();           // ids added by live auto-path (not manual F6/legend)
    private readonly List<SelectedPath> _renderPaths = new();                   // one route per selected target (from trackers)
    private volatile SelectedPath[] _renderPathSnapshot = Array.Empty<SelectedPath>();
    private bool _selectionCapWarned;                                    // log the "cap reached" notice once
    private nint _navTargetsArea = -1;                                   // AreaInstance the auto-nav was applied for
    // Per-instance nav memory: the nav selection for each AreaInstance hash, so returning to a zone
    // (e.g. after a town trip, which re-resolves a fresh AreaInstance) RESTORES what was selected
    // instead of clearing it. AreaHash is the stable per-instance id (same instance → same hash;
    // a re-rolled map → new hash → fresh auto-nav). In-session only and capped (LRU) so a long
    // session can't grow it unbounded. _selectionAreaHash is the hash _selectedIds belong to now.
    private readonly Dictionary<uint, List<string>> _zoneSelections = new();
    private readonly List<uint> _zoneOrder = new();                      // insertion order, for LRU eviction
    private uint _selectionAreaHash;
    private const int MaxRememberedZones = 64;
    private const int MaxTargetSnapshots = 512;
    private int OverlayWidth => _imguiOverlay?.OverlayWidth ?? 0;
    private int OverlayHeight => _imguiOverlay?.OverlayHeight ?? 0;

    private readonly record struct LiveFrameState(
        bool InGame,
        nint InGameState,
        nint AreaInstance,
        nint LocalPlayer,
        NumVec2 PlayerGrid,
        System.Numerics.Vector3 PlayerWorld,
        float PlayerTerrainHeight,
        Poe2Live.MapViews Maps,
        uint AreaHash,
        float[]? CameraMatrix)
    {
        public static readonly LiveFrameState Empty = new(
            false, 0, 0, 0, NumVec2.Zero, System.Numerics.Vector3.Zero, 0f, default, 0, null);
    }

    public void RequestShutdown() => _shutdown = true;

    private DateTime _nextOffsetFilePoll;
    private volatile bool _rereadTerrain;

    /// <summary>The Offset Finder saved a new result: use it right away.</summary>
    private void PollOffsetFile()
    {
        var now = DateTime.UtcNow;
        if (now < _nextOffsetFilePoll) return;
        _nextOffsetFilePoll = now.AddSeconds(1);
        if (_offsetFile.Poll() is not { } result) return;
        _atlasRitualSpecialCache.Clear();
        _rereadTerrain = true;
        Console.WriteLine($"Offsets: {result.Detail}");
        CrashLog.Write("Offsets", result.Detail);
    }

    public RadarApp(ProcessHandle process, MemoryReader reader, nint gameStateSlot)
    {
        _process = process;
        _reader = reader;
        _offsetFile = new OffsetFileWatcher(OffsetOverrides.PathIn(AppContext.BaseDirectory), OffsetOverrides.ReadGameBuild(process, reader));
        _processMetrics = ProcessMetricsSampler.ForOverlay();
        _settings = RadarSettings.Load();
        _campaignSession = new CampaignSession(
            CampaignCatalog.Shared,
            new CampaignProgressStore(Path.Combine(ConfigDir, "campaign_progress.json")));
        _pickupEngine = new Pickup.PickupEngine(ClickPickupTarget);
        Console.WriteLine($"Settings: {RadarSettings.FilePath}");
        Console.WriteLine($"Entity names: {EntityNameResolver.Shared.Count} mappings; zones: {ZoneGuide.Shared.Count}; zone bosses: {ZoneBossCatalog.Shared.Count}");
        _live = new Poe2Live(reader, gameStateSlot);
        _worldReader = new MemoryReader(process);
        _worldLive = new Poe2Live(_worldReader, gameStateSlot);
        _atlas = new Poe2Atlas(reader);
        CrashLog.Write("Backend selected", "Starting ImGuiDx backend.");
        try
        {
            _imguiOverlay = CreateImGuiOverlay();
            _imguiThread = new Thread(RunImGuiOverlayThread)
            {
                IsBackground = true,
                Name = "ImGuiDx",
            };
            _imguiThread.SetApartmentState(ApartmentState.STA);
            _imguiThread.Start();
            Console.WriteLine("Overlay backend: ImGuiDx (GPU draw lists).");
        }
        catch (Exception ex)
        {
            CrashLog.Write("ImGuiDx backend startup failed", ex);
            Console.Error.WriteLine("FATAL: ImGuiDx backend failed to start. Exiting.");
            Environment.Exit(1);
        }
        _hidden = new HiddenEntities(Path.Combine(ConfigDir, "hidden_entities.json"));
        _watched = new WatchedEntities(Path.Combine(ConfigDir, "watched_entities.json"));
        _landmarkPatterns = new LandmarkPatterns(Path.Combine(ConfigDir, "landmark_patterns.json"));
        _live.CustomLandmarkMatch = TileLandmarkMatch;
        _worldLive.CustomLandmarkMatch = TileLandmarkMatch; // surface tiles via landmark patterns + Tile rules
        _landmarkGen = _landmarkPatterns.Generation;
        _live.LandmarkClusterGap = _settings.LandmarkClusterGap;
        _appliedClusterGap = _settings.LandmarkClusterGap;
        // Unified display ruleset — single source of truth for the entity dot decision. On first run
        // (no display_rules.json) seed it from the legacy category styles + mechanics + watched rules
        // so behavior is identical; thereafter it's the authoritative, editable, ordered ruleset.
        _displayRules = new DisplayRules(Path.Combine(ConfigDir, "display_rules.json"));
        _zoneOverrides = new ZoneEntityOverrides(Path.Combine(ConfigDir, "zone_entity_overrides.json"));
        _ruleEngine = new DisplayRuleEngine(_displayRules, _zoneOverrides, () => _settings.Styles);
        if (_displayRules.Count == 0)
        {
            _displayRules.Replace(DisplayRules.BuildDefault(
                _settings.Styles, _settings.ShowMonsters, _watched.All));
            Console.WriteLine($"Display rules: seeded {_displayRules.Count} from legacy config (first run).");
        }
        // One-time: fold any user landmark-tile patterns into Tile display rules (the unified system),
        // then clear the old config so it's retired and won't double-apply or re-migrate.
        if (_landmarkPatterns.All.Count > 0)
        {
            var rules = _displayRules.All.ToList();
            var seen = new HashSet<string>(
                rules.Where(r => r.Categories.Contains("Tile")).SelectMany(r => r.Match), StringComparer.OrdinalIgnoreCase);
            var added = 0;
            foreach (var lp in _landmarkPatterns.All)
            {
                if (!seen.Add(lp.Pattern)) continue;
                rules.Add(new DisplayRule
                {
                    Enabled = lp.Enabled, Name = string.IsNullOrWhiteSpace(lp.Label) ? lp.Pattern : lp.Label,
                    Categories = new() { "Tile" }, Match = new() { lp.Pattern },
                    Shape = "Diamond", Color = "#F259F2", Opacity = 1f, Size = 5f, Navigable = true,
                    Label = string.IsNullOrWhiteSpace(lp.Label) ? null : lp.Label,
                });
                added++;
            }
            if (added > 0) _displayRules.Replace(rules);
            foreach (var lp in _landmarkPatterns.All.ToList()) _landmarkPatterns.Remove(lp.Pattern);
            Console.WriteLine($"Migrated {added} landmark-tile pattern(s) into Tile display rules.");
        }
        // One-time: fold the old AutoNavPatterns list onto matching rules' Auto-path flag (a rule auto-
        // paths when one of its match terms overlaps a pattern), then retire the list. Preserves the
        // "auto-path to the expedition encounter on zone entry" default.
        if (_settings.AutoNavPatterns.Count > 0)
        {
            var rules = _displayRules.All.ToList();
            var pats = _settings.AutoNavPatterns;
            var changed = false;
            foreach (var r in rules)
            {
                if (r.Navigable) continue;
                if (r.Match.Any(m => pats.Any(p =>
                        m.Contains(p, StringComparison.OrdinalIgnoreCase) || p.Contains(m, StringComparison.OrdinalIgnoreCase))))
                { r.Navigable = true; changed = true; }
            }
            if (changed) _displayRules.Replace(rules);
            _settings.AutoNavPatterns = new(); _settings.Save();
            Console.WriteLine("Migrated auto-path patterns onto display rules' Auto-path flag.");
        }
        // One-time: nav qualification is now rule-driven (rule.Navigable), not a hardcoded POI/unique
        // clause. Flip Navigable=true on the default POI/Transition/Unique rules of an existing config so
        // the prior "POIs/transitions/uniques auto-path" behavior is preserved. Name-based (a renamed
        // rule is skipped — acceptable; the user can re-check Nav). Guarded so we never re-stomp edits.
        if (!_settings.NavRuleModelMigrated)
        {
            var navDefaults = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "Point of Interest", "Transition", "Monster · Unique" };
            var rules = _displayRules.All.ToList();
            var changed = false;
            foreach (var r in rules)
                if (!r.Navigable && navDefaults.Contains(r.Name)) { r.Navigable = true; changed = true; }
            if (changed) _displayRules.Replace(rules);
            _settings.NavRuleModelMigrated = true; _settings.Save();
            if (changed) Console.WriteLine("Migrated default POI/Transition/Unique rules to Navigable (rule-driven nav).");
        }
        if (!_settings.EndgameNavMigrated)
        {
            var endgameNav = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Monster · Rare", "Expedition", "Ritual", "Breach", "Strongbox", "Essence", "Shrine",
            };
            var rules = _displayRules.All.ToList();
            var changed = false;
            foreach (var r in rules)
                if (!r.Navigable && endgameNav.Contains(r.Name)) { r.Navigable = true; changed = true; }
            if (changed) _displayRules.Replace(rules);
            _settings.EndgameNavMigrated = true; _settings.Save();
            if (changed) Console.WriteLine("Migrated mechanic + rare monster rules to Navigable (endgame defaults).");
        }
        if (!_settings.GlobalRulesExpandedMigrated)
        {
            var rules = _displayRules.All.ToList();
            foreach (var r in rules)
            {
                if (string.Equals(r.Name, "Monster · Unique", StringComparison.OrdinalIgnoreCase))
                {
                    r.Name = "Boss";
                    r.Label = "Boss";
                }
                else if (string.IsNullOrEmpty(r.Label))
                {
                    if (string.Equals(r.Name, "Monster · Rare", StringComparison.OrdinalIgnoreCase)) r.Label = "Rare";
                    else if (string.Equals(r.Name, "NPC", StringComparison.OrdinalIgnoreCase)) r.Label = "NPC";
                    else if (EntityDisplayHelper.KnownSemanticRuleNames.Contains(r.Name)) r.Label = r.Name;
                }
            }
            DisplayRules.AppendMissingSemanticRules(rules, _settings.Styles, _settings.ShowMonsters);
            _displayRules.Replace(rules);
            _settings.GlobalRulesExpandedMigrated = true;
            _settings.Save();
            Console.WriteLine("Expanded global display rules (quest, waypoint, portal, bridge, Boss labels).");
        }
        if (!_settings.SemanticNamesMigrated)
        {
            var rules = _displayRules.All.ToList();
            foreach (var r in rules)
            {
                if (string.Equals(r.Name, "Point of Interest", StringComparison.OrdinalIgnoreCase))
                {
                    r.Name = "Map marker";
                    r.Label = "Map marker";
                }
            }
            DisplayRules.AppendMissingSemanticRules(rules, _settings.Styles, _settings.ShowMonsters);
            _displayRules.Replace(rules);
            _settings.SemanticNamesMigrated = true;
            _settings.Save();
            Console.WriteLine("Semantic display rule names (Checkpoint, Map marker, Stash, Town portal).");
        }
        if (!_settings.IconDefaultsMigrated)
        {
            var rules = _displayRules.All.ToList();
            DisplayRules.ApplyIconDefaults(rules);
            _displayRules.Replace(rules);
            _settings.IconDefaultsMigrated = true;
            _settings.Save();
            Console.WriteLine("Applied default PNG sprites and icon sizes to display rules.");
        }
        if (!_settings.EndgameMechanicsMigrated)
        {
            var rules = _displayRules.All.ToList();
            var changed = DisplayRules.MigrateEndgameMechanics(rules);
            if (changed) _displayRules.Replace(rules);
            _settings.Styles.Mechanics = EndgameMechanicCatalog.DefaultMechanicStyles();
            _settings.EndgameMechanicsMigrated = true;
            _settings.Save();
            Console.WriteLine("Endgame mechanics migrated (Abyss, Delirium, catalog labels before Map marker).");
        }
        if (!_settings.EndgameMechanicsV2Migrated)
        {
            var rules = _displayRules.All.ToList();
            if (DisplayRules.MigrateEndgameMechanics(rules))
                _displayRules.Replace(rules);
            _settings.Styles.Mechanics = EndgameMechanicCatalog.DefaultMechanicStyles();
            _settings.EndgameMechanicsV2Migrated = true;
            _settings.Save();
            Console.WriteLine("Endgame mechanics v2: Abyss gates/troves (Object+Other), catalog resolves before Map marker.");
        }
        if (!_settings.EndgameMechanicsV3Migrated)
        {
            var rules = _displayRules.All.ToList();
            if (DisplayRules.MigrateEndgameMechanics(rules))
                _displayRules.Replace(rules);
            _settings.Styles.Mechanics = EndgameMechanicCatalog.DefaultMechanicStyles();
            _settings.EndgameMechanicsV3Migrated = true;
            _settings.Save();
            Console.WriteLine("Endgame mechanics v3: Essence frozen-mob matchers; mechanics before Monster Rare; display_rules authoritative.");
        }
        if (!_settings.EndgameMechanicsV7Migrated)
        {
            var rules = _displayRules.All.ToList();
            if (DisplayRules.MigrateEndgameMechanics(rules))
                _displayRules.Replace(rules);
            _settings.Styles.Mechanics = EndgameMechanicCatalog.DefaultMechanicStyles();
            _settings.EndgameMechanicsV7Migrated = true;
            _settings.Save();
            Console.WriteLine("Endgame mechanics v7: Essence rare+POI cluster; Essence rule any-category + monolith matchers.");
        }
        if (!_settings.EndgameMechanicsV8Migrated)
        {
            var rules = _displayRules.All.ToList();
            if (DisplayRules.MigrateEndgameMechanics(rules))
                _displayRules.Replace(rules);
            foreach (var r in rules)
            {
                if (r.Name.StartsWith("Strongbox", StringComparison.OrdinalIgnoreCase))
                    r.Navigable = true;
            }
            _displayRules.Replace(rules);
            _settings.Styles.Mechanics = EndgameMechanicCatalog.DefaultMechanicStyles();
            _settings.EndgameMechanicsV8Migrated = true;
            _settings.Save();
            Console.WriteLine("Endgame mechanics v8: Strongbox split (Unique, Landmark, Cartographer, Researcher, Abyss, generic).");
        }
        if (!_settings.EndgameMechanicsV9Migrated)
        {
            var rules = _displayRules.All.ToList();
            if (DisplayRules.MigrateEndgameMechanics(rules))
                _displayRules.Replace(rules);
            foreach (var r in rules)
            {
                if (r.Name.StartsWith("Strongbox", StringComparison.OrdinalIgnoreCase))
                    r.Navigable = true;
            }
            _displayRules.Replace(rules);
            _settings.Styles.Mechanics = EndgameMechanicCatalog.DefaultMechanicStyles();
            _settings.EndgameMechanicsV9Migrated = true;
            _settings.Save();
            Console.WriteLine("Endgame mechanics v9: strongbox family complete, Ultimatum/Corruption, opened Unique/Landmark exempt.");
        }
        if (!_settings.ServerIconsMigrated)
        {
            var rules = _displayRules.All.ToList();
            DisplayRules.AppendMissingSemanticRules(rules, _settings.Styles, _settings.ShowMonsters);
            _displayRules.Replace(rules);
            _settings.ServerIconsMigrated = true;
            _settings.Save();
            Console.WriteLine("Added server-authoritative minimap icon rules (Waypoint/Entrance/Checkpoint default on).");
        }
        if (!_settings.ServerIconMechanicsMigrated)
        {
            var rules = _displayRules.All.ToList();
            DisplayRules.AppendMissingSemanticRules(rules, _settings.Styles, _settings.ShowMonsters);
            _displayRules.Replace(rules);
            _settings.ServerIconMechanicsMigrated = true;
            _settings.Save();
            Console.WriteLine("Added server-icon mechanic rules (Abyss/Strongbox/Breach/Ritual default on).");
        }
        if (!_settings.ServerIconChestMigrated)
        {
            var rules = _displayRules.All.ToList();
            DisplayRules.AppendMissingSemanticRules(rules, _settings.Styles, _settings.ShowMonsters);
            _displayRules.Replace(rules);
            _settings.ServerIconChestMigrated = true;
            _settings.Save();
            Console.WriteLine("Added server-icon chest rule.");
        }
        if (!_settings.ServerIconPortalMigrated)
        {
            var rules = _displayRules.All.ToList();
            DisplayRules.AppendMissingSemanticRules(rules, _settings.Styles, _settings.ShowMonsters);
            _displayRules.Replace(rules);
            _settings.ServerIconPortalMigrated = true;
            _settings.Save();
            Console.WriteLine("Added server-icon portal rule.");
        }
        if (!_settings.ChestIconOnlyMigrated)
        {
            var rules = _displayRules.All.ToList();
            var changed = false;
            foreach (var r in rules)
                if (ChestDisplayPolicy.ApplyIconOnlyDefaults(r)) changed = true;
            if (changed) _displayRules.Replace(rules);
            _settings.ChestIconOnlyMigrated = true;
            _settings.Save();
            Console.WriteLine("Chest defaults: plain chests icon-only (no labels, no auto-path).");
        }
        if (!_settings.StrongboxDefaultsRestoredMigrated)
        {
            var rules = _displayRules.All.ToList();
            var changed = false;
            foreach (var r in rules)
                if (ChestDisplayPolicy.ApplyStrongboxDefaults(r)) changed = true;
            if (changed) _displayRules.Replace(rules);
            _settings.StrongboxDefaultsRestoredMigrated = true;
            _settings.Save();
            Console.WriteLine("Strongbox defaults restored: labels + auto-path enabled.");
        }
        if (!_settings.RareChestDisplayMigrated)
        {
            var rules = _displayRules.All.ToList();
            if (DisplayRules.MigrateRareChestDisplay(rules, _settings.Styles)) _displayRules.Replace(rules);
            _settings.RareChestDisplayMigrated = true;
            _settings.Save();
            Console.WriteLine("Rare chests: triangle icon, yellow Rare label; normal/magic chests hidden.");
        }
        if (_settings.RadarLookVersion < RadarLook.Version)
        {
            var rules = _displayRules.All.ToList();
            var added = EndgameMechanicCatalog.AddSuppliesRule(rules) | EndgameMechanicCatalog.AddBreachObjects(rules);
            if (RadarLook.Apply(rules) | EndgameMechanicCatalog.AddAbyssPits(rules) | added) _displayRules.Replace(rules);
            RadarLook.Apply(_settings);
            _settings.RadarLookVersion = RadarLook.Version;
            _settings.Save();
            Console.WriteLine("Radar look updated: the game's own icons for each kind. Your own icons and colors were kept.");
        }
        if (!_settings.HpBarLookMigrated)
        {
            _settings.HpBars.UseNewDefaults();
            _settings.HpBarLookMigrated = true;
            _settings.Save();
        }
        LogMissingHpBarTextures();
        _displayRulesGen = _ruleEngine.Generation;
        // User-editable overlay on the baked curated landmark table (the "Landmarks" tab). Inject its
        // lookup so the landmark scan honors user edits on top of the shipped community data.
        _landmarkStore = new LandmarkStore(Path.Combine(ConfigDir, "landmarks.json"));
        _live.CuratedLookup = _landmarkStore.Lookup;
        _worldLive.CuratedLookup = _landmarkStore.Lookup;
        _landmarkStoreGen = _landmarkStore.Generation;
        Console.WriteLine($"Hidden entities: {_hidden.Count} pattern(s); display rules: {_displayRules.Count}");
        _imguiOverlay?.AttachEntityStores(_displayRules, _zoneOverrides, _ruleEngine, _hidden);
        try
        {
            _settingsUi = new SettingsUiHost(
                _settings,
                () => _commandQueue.Enqueue(SwitchToModernSettings),
                _displayRules,
                _hidden,
                new ClassicSettingsActions(
                    () => _commandQueue.Enqueue(ToggleOverlayRendering),
                    () => _commandQueue.Enqueue(() => AddNearestPathTarget()),
                    () => _commandQueue.Enqueue(ClearPathTargets),
                    () => _commandQueue.Enqueue(StartNewLootTrackerSession),
                    () => _commandQueue.Enqueue(StartWaystoneAlchemyFromUi),
                    () => _commandQueue.Enqueue(StopWaystoneAlchemyFromUi),
                    () => _commandQueue.Enqueue(RequestExpeditionPlanFromUi),
                    () => _commandQueue.Enqueue(CompleteCampaignObjective),
                    () => _commandQueue.Enqueue(BackCampaignObjective),
                    () => _commandQueue.Enqueue(() => SetCampaignDismissed(false)),
                    () => _commandQueue.Enqueue(ResetCampaignCharacter),
                    ExportCampaignProgressForClassicUi,
                    ImportCampaignProgressForClassicUi));
            _settingsUi.Start();
        }
        catch (Exception ex)
        {
            CrashLog.Write("WinForms settings UI startup failed; legacy editor remains available", ex);
            _settingsUi?.Dispose();
            _settingsUi = null;
        }
        _worldThread = new Thread(WorldReaderLoop) { IsBackground = true, Name = "WorldReader" };
        _worldThread.Start();
        _api = new ApiServer(() => _state, _settings, GetNavSelection, ToggleNavTarget, ClearNavSelection,
                             _hidden, _displayRules, _zoneOverrides, _ruleEngine, _landmarkStore, CurrentTilePaths,
                             AtlasJson, SetAtlasSelection, SetAtlasHighlight, RitualApiJson, ApplyRitualApi,
                             RunecraftApiJson, ApplyRunecraftApi,
                             VersionJson, _settings.ApiPort);
        try { _api.Start(); Console.WriteLine($"API on http://localhost:{_settings.ApiPort} (dashboard at /)"); }
        catch (Exception ex) { Console.Error.WriteLine($"API server disabled: {ex.Message}"); }
        Console.WriteLine("Hotkeys: configurable in dashboard (Settings → Hotkeys) or overlay settings. "
                          + "Xbox pad supported when Gamepad hotkeys is enabled.");
        // Best-effort version check against GitHub (non-blocking; never fails startup).
        _ = Task.Run(async () =>
        {
            var u = await UpdateChecker.CheckAsync();
            _update = u;
            if (u.UpdateAvailable)
                Console.WriteLine($"\n*** UPDATE AVAILABLE: {u.Latest} — you have v{u.Current}. Download: {u.Url} ***\n");
            else
                Console.WriteLine($"POE2Radar v{u.Current}" + (u.Latest != null ? " (up to date)." : " (update check unavailable)."));
        });
    }

    private void RunImGuiOverlayThread()
    {
        while (!_shutdown)
        {
            try
            {
                if (_imguiOverlay is null) return;
                _imguiOverlay.Run().GetAwaiter().GetResult();
                if (_shutdown) return;
                CrashLog.Write("ImGuiDx backend closed", "Overlay window closed; shutting down the application.");
                RequestShutdown();
                return;
            }
            catch (Exception ex)
            {
                if (_shutdown) return;
                CrashLog.Write("ImGuiDx backend crashed; restarting in 1s", ex);
                Thread.Sleep(1000);
                try { RestartImGuiOverlay(); }
                catch (Exception restartEx)
                {
                    CrashLog.Write("ImGuiDx backend restart failed", restartEx);
                    RequestShutdown();
                    return;
                }
            }
        }
    }

    private ImGuiRadarOverlay CreateImGuiOverlay()
    {
        var generation = Interlocked.Increment(ref _imguiOverlayGeneration);
        var overlay = new ImGuiRadarOverlay(
            cmd => _commandQueue.Enqueue(cmd),
            id => TogglePathTarget(id),
            corner =>
            {
                _settings.NavMenuCorner = corner;
                _settings.Save();
            },
            (x, y) =>
            {
                _settings.NavTaskbarX = x;
                _settings.NavTaskbarY = y;
                _settings.Save();
            },
            ToggleOverlayRendering,
            () => AddNearestPathTarget(),
            () => ClearPathTargets(),
            () => StartNewLootTrackerSession(),
            StartWaystoneAlchemyFromUi,
            StopWaystoneAlchemyFromUi,
            RequestExpeditionPlanFromUi,
            CompleteCampaignObjective,
            BackCampaignObjective,
            SetCampaignDismissed,
            ResetCampaignCharacter,
            SetCampaignObjectivesComplete,
            ExportCampaignProgress,
            ImportCampaignProgress,
            (x, y) =>
            {
                _settings.Campaign.WidgetX = x;
                _settings.Campaign.WidgetY = y;
                _settings.Save();
            },
            _settings,
            generation == 1
                ? StealthIdentity.WindowTitle
                : $"{StealthIdentity.WindowTitle}{generation}");
        overlay.SetExternalSettingsAction(OpenClassicSettings);
        overlay.FocusAtlas = FocusAtlas;
        overlay.AtlasFocusStatus = () => _atlasFocusStatus;
        var viewReader = new MemoryReader(_process);   // drawn on its own thread
        var labelReader = new Poe2Live(viewReader, 0);   // only for reading labels it is given
        overlay.ReadConquerors = () => _conquerorsView;
        overlay.ReadArmyOpen = () => _armyOpen;
        overlay.LockConquerors = locked => _conquerorsLocked = locked;
        overlay.ReadLabel = (label, screen, parents) => labelReader.TryUiElementRect(label.Element, screen.X, screen.Y,
            out var x, out var y, out var w, out var h, label.FirstLine, parents) ? new Poe2Live.UiRect(x, y, w, h) : null;
        overlay.ReadView = () => Poe2Live.ReadView(viewReader, _inGameStateForApi, _playerRender);
        overlay.ReadPosition = (entity, render) => Poe2Live.ReadPosition(viewReader, entity, render);
        overlay.ReadHealth = (entity, life) => _live.ReadHealth(viewReader, entity, life);
        return overlay;
    }

    private void CompleteCampaignObjective()
    {
        lock (_campaignGate) _campaignSession.CompleteCurrent();
    }

    private void BackCampaignObjective()
    {
        lock (_campaignGate) _campaignSession.Back();
    }

    private void SetCampaignDismissed(bool dismissed)
    {
        lock (_campaignGate) _campaignSession.SetDismissed(dismissed);
    }

    private void ResetCampaignCharacter()
    {
        lock (_campaignGate) _campaignSession.ResetCurrentCharacter();
    }

    private void SetCampaignObjectivesComplete(string[] objectiveIds, bool complete)
    {
        lock (_campaignGate) _campaignSession.SetObjectivesComplete(objectiveIds, complete);
    }

    private string ExportCampaignProgress()
    {
        lock (_campaignGate) return _campaignSession.ExportCurrentCharacter();
    }

    private bool ImportCampaignProgress(string progressCode)
    {
        lock (_campaignGate) return _campaignSession.ImportCurrentCharacter(progressCode);
    }

    private void ExportCampaignProgressForClassicUi()
    {
        var code = ExportCampaignProgress();
        if (code.Length == 0)
        {
            System.Windows.Forms.MessageBox.Show(
                "Enter the game with a character before exporting campaign progress.",
                "Campaign Guide");
            return;
        }
        System.Windows.Forms.Clipboard.SetText(code);
        System.Windows.Forms.MessageBox.Show(
            "Campaign progress code copied to the clipboard.",
            "Campaign Guide");
    }

    private void ImportCampaignProgressForClassicUi()
    {
        var code = System.Windows.Forms.Clipboard.ContainsText()
            ? System.Windows.Forms.Clipboard.GetText()
            : "";
        var imported = ImportCampaignProgress(code);
        System.Windows.Forms.MessageBox.Show(
            imported
                ? "Campaign progress imported."
                : "The clipboard does not contain a valid POE2Radar campaign progress code.",
            "Campaign Guide");
    }

    private bool SettingsUiOpen => _settingsUi?.IsOpen == true || _imguiOverlay?.IsSettingsOpen == true;

    private void ToggleSettingsUi()
    {
        if (IsModernInterface)
        {
            _settingsUi?.Hide();
            _imguiOverlay?.ToggleSettings();
        }
        else
        {
            if (_imguiOverlay?.IsSettingsOpen == true)
                _imguiOverlay.ToggleSettings();
            if (_settingsUi is { } settingsUi)
                settingsUi.Toggle();
            else
                _imguiOverlay?.ToggleSettings();
        }
    }

    private bool IsModernInterface =>
        string.Equals(_settings.InterfaceStyle, "Modern", StringComparison.OrdinalIgnoreCase);

    private void SwitchToModernSettings()
    {
        _settings.InterfaceStyle = "Modern";
        _settings.Save();
        _settingsUi?.Hide();
        if (_imguiOverlay?.IsSettingsOpen != true)
            _imguiOverlay?.ToggleSettings();
    }

    private void OpenClassicSettings()
    {
        _settings.InterfaceStyle = "Old";
        _settings.Save();
        if (_imguiOverlay?.IsSettingsOpen == true)
            _imguiOverlay.ToggleSettings();
        _settingsUi?.Show();
    }

    private void RestartImGuiOverlay()
    {
        var previous = _imguiOverlay;
        _imguiOverlay = null;
        if (previous is not null)
        {
            try
            {
                previous.Dispose();
            }
            catch (Exception ex)
            {
                // A destroyed Win32 window can make the third-party backend's
                // unregister step fail. A unique next class name still lets us recover.
                CrashLog.Write("ImGuiDx backend cleanup warning", ex);
            }
        }

        _imguiOverlay = CreateImGuiOverlay();
        _imguiOverlay.AttachEntityStores(_displayRules, _zoneOverrides, _ruleEngine, _hidden);
        if (_gameHwnd != 0)
            TrackImGuiGameWindow(_gameHwnd);
    }

    /// <summary>API (/api/version): this build's version + the latest known on GitHub + a download URL.
    /// Lets the dashboard show an "update available" banner. Null-ish until the async check completes.</summary>
    private object VersionJson()
    {
        var u = _update;
        return new
        {
            current = u?.Current ?? UpdateChecker.Current,
            latest = u?.Latest,
            updateAvailable = u?.UpdateAvailable ?? false,
            url = u?.Url ?? UpdateChecker.ReleasesPage,
        };
    }

    public void Run()
    {
        _gameHwnd = OverlayNative.FindWindowForProcess(_process.ProcessId);
        while (!_shutdown)
        {
            var frameStart = Stopwatch.GetTimestamp();
            if (_gameHwnd == 0) _gameHwnd = OverlayNative.FindWindowForProcess(_process.ProcessId);
            if (_gameHwnd != 0)
                TrackImGuiGameWindow(_gameHwnd);
            Tick();
            // Configurable frame budget (read live so dashboard edits apply immediately). World,
            // live, HP, and metrics reads are independently throttled by their own cadences.
            var hz = Math.Clamp(_settings.FpsCap, 15, 360);
            var budgetMs = 1000.0 / hz;
            var elapsedMs = Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds;
            var sleepMs = budgetMs - elapsedMs;
            if (sleepMs >= 1)
                Thread.Sleep((int)sleepMs);
        }
    }

    private void TrackImGuiGameWindow(nint gameHwnd)
    {
        if (_imguiOverlay is null) return;
        // GameHelper2 parity: anchor to the game's CLIENT area, not the outer window rect.
        // GetWindowRect includes title bar + borders in windowed mode, which shifts every UI
        // coordinate and inflates the winH/1600 UI scale — the radar then never lines up with
        // the game's own minimap.
        if (!OverlayNative.GetClientRect(gameHwnd, out var client)) return;
        var w = client.Right - client.Left;
        var h = client.Bottom - client.Top;
        if (w <= 0 || h <= 0) return;
        var origin = new OverlayNative.POINT { X = 0, Y = 0 };
        if (!OverlayNative.ClientToScreen(gameHwnd, ref origin)) return;
        _imguiOverlay.SetGameBounds(origin.X, origin.Y, w, h);
    }

    private void Tick()
    {
        var tickStart = Stopwatch.GetTimestamp();
        double hpBarsMs = 0;

        while (_commandQueue.TryDequeue(out var action)) action();

        PollOffsetFile();
        HandleHotkeys();
        RefreshRunecraftMonolithWindowGate();

        var snap = _snapshot;
        var windowWidth = OverlayWidth;
        var windowHeight = OverlayHeight;
        if (windowWidth <= 0 || windowHeight <= 0)
            ResolveGameClientSize(out windowWidth, out windowHeight);
        var realActive = IsGameFocused();
        var overlayFocused = _imguiOverlay?.IsOverlayFocused == true;
        var drawActive = ShouldDrawOverlay(_renderingEnabled, realActive, overlayFocused);

        if (_liveCadence.IsDue(PerformanceCadence.ClampHz(_settings.LiveRefreshHz, 5, 120)))
            _liveFrame = RefreshLiveFrame(snap, windowWidth, windowHeight, drawActive, realActive);

        var live = _liveFrame;
        if (live.InGame)
            live = RefreshHudLock(live, windowWidth, windowHeight, drawActive, _atlasOpen);

        if (live.InGame)
            RefreshRitual(live, windowWidth, windowHeight, drawActive);
        else
            ClearRitualWindowSession(open: false);

        if (live.InGame)
            RefreshRunecraft(live, snap, windowWidth, windowHeight, drawActive);
        else
            ClearRunecraftSession(open: false);

        if (live.InGame)
            RefreshExpeditionPlanner(live, snap);
        else
            ClearExpeditionPlanner();

        if (live.InGame)
            RefreshStashValue(live, windowWidth, windowHeight, drawActive);
        else
            ClearStashValue();

        RefreshSekhemaSafe(live, snap, windowWidth, windowHeight, drawActive);
        RefreshWaystoneAlchemy(live, realActive);
        RefreshPickup(live, snap, windowWidth, windowHeight, realActive);
        if (live.InGame && _settings.LootValue.Enabled && _lootPriceCadence.IsDue(1)) UpdatePrices(live);

        if (live.InGame)
            RefreshLootTracker(live, snap);
        else
            RefreshLootTracker(LiveFrameState.Empty, snap);

        if (live.InGame)
        {
            BuildRenderPaths(live.PlayerGrid, snap);
            BuildCampaignRenderPath(live.PlayerGrid);
            if (!_atlasOpen && _hpBarCadence.IsDue(PerformanceCadence.ClampHz(_settings.HpBarRefreshHz, HpBarMinHz, 30)))
            {
                var hpBarsStart = Stopwatch.GetTimestamp();
                RefreshHpBars(snap);
                hpBarsMs = ElapsedMs(hpBarsStart);
            }
            else if (_atlasOpen && _hpFrame.Length > 0)
                _hpFrame = Array.Empty<HpBarTarget>();
        }
        else
        {
            _renderPaths.Clear();
            _renderPathSnapshot = Array.Empty<SelectedPath>();
            _campaignPath = CampaignPathView.Empty;
            if (_atlasOpen) CloseAtlasSession();
            if (_hpFrame.Length > 0) _hpFrame = Array.Empty<HpBarTarget>();
        }

        var largeMap = live.Maps.LargeMap;
        var miniMap = live.Maps.MiniMap;
        var pathDiag = BuildPathDiag(live);
        _state = new RadarState(live.InGame, snap.AreaHash, snap.AreaLevel, largeMap.IsVisible, largeMap.Zoom, live.PlayerGrid, snap.Entities, snap.Landmarks,
            _hpPct, _manaPct, _esPct, _autoFlask, _flaskNote, _areaCode, snap.CharLevel, _perfSnapshot,
            MapDiag: _mapDiag,
            MiniMapVisible: miniMap.IsVisible, MiniMapRect: miniMap.HasScreenRect,
            MiniMapW: miniMap.Width, MiniMapH: miniMap.Height,
            GameFocused: realActive, OverlayActive: drawActive,
            OverlayW: windowWidth, OverlayH: windowHeight, GameHwnd: _gameHwnd,
            PathTargetCount: _renderPathSnapshot.Length,
            PathLayersEnabled: _settings.AnyPathLayerEnabled,
            CameraMatrixOk: live.CameraMatrix is { Length: >= 16 },
            PathDiag: pathDiag,
            AtlasOpen: _atlasOpen,
            AtlasRitualLineActive: _atlasRitualLineActive,
            AtlasRitualChoiceCount: _atlasRitualPlannerPublish.Length,
            AtlasRitualCompleteLineCount: _atlasRitualPlannerTotalChains,
            AtlasRitualDiagnostic: _atlasRitualDiagnostic);

        var atlasProj = AtlasProjection();
        var mapFrame = BuildLargeMapFrame(
            largeMap,
            windowWidth,
            windowHeight,
            live.PlayerTerrainHeight);
        var miniMapFrame = BuildMiniMapFrame(miniMap, windowWidth, windowHeight, live.PlayerTerrainHeight);
        var visual = _visualSmoother.Update(
            Stopwatch.GetTimestamp(),
            _settings.SmoothOverlayMotion,
            Math.Clamp(_settings.OverlaySmoothingMs, 0, 150),
            new LiveVisualSample(
                live.InGame,
                snap.AreaHash,
                windowWidth,
                windowHeight,
                live.PlayerGrid,
                live.PlayerWorld,
                live.PlayerTerrainHeight,
                largeMap,
                miniMap,
                mapFrame,
                miniMapFrame,
                _atlasOpen,
                live.CameraMatrix));
        // Map-space projection must use one live snapshot. Smoothing the player origin or terrain
        // height while the game map frame remains live displaces every configured marker.
        _lastMapFrame = mapFrame;
        _lastMiniMapFrame = miniMapFrame;
        _lastPlayerGrid = live.PlayerGrid;
        if (live.InGame)
        {
            UpdateCursorInspect(live);
            HandleCursorPickHotkeys();
        }
        else
        {
            _cursorInspectTitle = null;
            _cursorInspectMeta = null;
        }

        var ctx = new RenderContext(
            InGame: live.InGame,
            Active: drawActive,
            WindowWidth: windowWidth,
            WindowHeight: windowHeight,
            PlayerGrid: visual.PlayerGrid,
            PlayerWorld: visual.PlayerWorld,
            RawPlayerGrid: live.PlayerGrid,
            RawPlayerWorld: live.PlayerWorld,
            Map: largeMap,
            MiniMap: miniMap,
            MapFrame: mapFrame,
            MiniMapFrame: miniMapFrame,
            Entities: snap.Entities,
            Landmarks: snap.Landmarks,
            ServerIcons: snap.ServerIcons,
            MapEntities: snap.MapEntities,
            MapLandmarks: snap.MapLandmarks,
            MapServerIcons: snap.MapServerIcons,
            AreaHash: snap.AreaHash,
            Terrain: snap.Terrain,
            ScaleMul: _settings.ScaleMul,
            OffsetX: _settings.OffX,
            OffsetY: _settings.OffY,
            HpPct: _hpPct,
            ManaPct: _manaPct,
            EsPct: _esPct,
            FlaskNote: _flaskNote,
            AreaCode: snap.AreaCode,
            CharLevel: snap.CharLevel,
            CameraMatrix: live.CameraMatrix,
            ImportantOnly: _settings.ImportantOnly,
            GlobalIconScale: _settings.GlobalIconScale,
            ShowPathWorld: _settings.ShowPathWorld,
            ShowGroundWaypoints: _settings.ShowGroundWaypoints,
            ShowPathMap: _settings.ShowPathMap,
            ShowPathMinimap: _settings.ShowPathMinimap,
            UseCuratedLandmarks: _settings.UseCuratedLandmarks,
            ShowMonsters: _settings.ShowMonsters,
            ShowTerrain: _settings.ShowTerrain,
            ShowPlayerBlip: _settings.ShowPlayerBlip,
            HpBarNormal: _settings.HpBarNormal,
            HpBarMagic: _settings.HpBarMagic,
            HpBarRare: _settings.HpBarRare,
            HpBarUnique: _settings.HpBarUnique,
            SelectedPaths: _renderPathSnapshot,
            Campaign: _campaignView,
            CampaignPath: _campaignPath,
            SelectedIds: snap.SelectedIds,
            Legend: snap.Legend,
            NavMenuExpanded: false,
            NavMenuCorner: _settings.NavMenuCorner,
            ShowPerfStats: _settings.ShowPerfStats,
            ShowFpsOverlay: _settings.ShowFpsOverlay,
            ShowCpuUsage: _settings.ShowCpuUsage,
            ShowGpuUsage: _settings.ShowGpuUsage,
            SmoothOverlayMotion: _settings.SmoothOverlayMotion,
            OverlaySmoothingMs: Math.Clamp(_settings.OverlaySmoothingMs, 0, 150),
            Perf: _perfSnapshot,
            Styles: _settings.Styles,
            HpBars: _settings.HpBars,
            HpBarTargets: _hpFrame,
            TerrainStyle: _settings.Terrain,
            RitualLabels: _ritualLabels,
            RitualShowPricesWindow: RitualShowPricesWindow(),
            RitualShopOpen: _ritualStatus.Open,
            RitualPanelRows: _ritualPanelRows,
            RunecraftLabels: _runecraftLabels,
            RunecraftMapLabels: _runecraftMapLabels,
            RunecraftShowMonolithWindow: RunecraftMonolithWindowActive(),
            RunecraftShowMonolithDebugWindow: _settings.Runecraft.ShowMonolithDebugWindow,
            RunecraftMonolithRows: _runecraftMonolithRows,
            Sekhema: _sekhemaView,
            ExpeditionPlanner: _expeditionView,
            StashValueLabels: _stashValueLabels,
            LootValues: _lootValueLabels,
            StashUtilityHighlights: _stashUtilityHighlights,
            HoveredStashTier: _hoveredStashTier,
            WaystoneAlchemyHints: _waystoneAlchemyHints,
            WaystoneAlchemyStatus: _waystoneAlchemyStatus,
            PickupStatus: _pickupView.Status,
            PickupRunning: _pickupView.Running,
            PickupTarget: _pickupView.Target is { } pickupTarget
                ? new PickupHint(
                    new NumVec2(pickupTarget.X, pickupTarget.Y),
                    new NumVec2(pickupTarget.Width, pickupTarget.Height),
                    pickupTarget.Label,
                    pickupTarget.Distance,
                    _settings.PickupHelper.ShowTargetHighlight)
                : null,
            StashValueDebug: new StashValueDebugInfo(
                _stashValueStatus.Active,
                _stashValueStatus.SlotCount,
                _stashValueStatus.LabelCount,
                _stashValueStatus.ScannedNodes,
                _stashValueStatus.CandidateSlots,
                _stashValueStatus.AnyHovered,
                _stashValueStatus.LastScanMs,
                _stashValueStatus.League),
            LootTracker: _lootTrackerView,
            AtlasOpen: _atlasOpen,
            AtlasNodes: _atlasMarksPublish,
            // Simple Atlas product: always show every memory node + fog; no badge/arrow chrome.
            AtlasShowOnScreenNodes: true,
            AtlasTrackedOnly: false,
            AtlasShowNames: _settings.AtlasShowNames,
            AtlasRevealFog: true,
            AtlasOffScreenArrows: _settings.AtlasOffScreenArrows,
            AtlasIconScale: _settings.AtlasIconScale,
            AtlasLabelScale: _settings.AtlasLabelScale,
            AtlasShowRouteChevrons: _settings.AtlasShowRouteChevrons,
            AtlasRouteLineThickness: _settings.AtlasRouteLineThickness,
            AtlasRouteChevronSpacing: _settings.AtlasRouteChevronSpacing,
            AtlasManualRouteColor: _settings.AtlasManualRouteColor,
            AtlasRouteOpacity: _settings.AtlasRouteOpacity,
            AtlasShowBiomeBorders: _settings.AtlasShowBiomeBorders,
            AtlasShowContentBadges: _settings.AtlasShowContentBadges,
            AtlasShowContentCount: _settings.AtlasShowContentCount,
            AtlasShowContentTokens: _settings.AtlasShowContentTokens,
            AtlasLabelOffsetX: _settings.AtlasLabelOffsetX,
            AtlasLabelOffsetY: _settings.AtlasLabelOffsetY,
            AtlasAnchorNudgeY: _settings.AtlasAnchorNudgeY,
            AtlasUiScale: ImGuiRadarOverlay.ComputeAtlasUiScale(OverlayWidth, OverlayHeight, _settings.AtlasBaseWidth, _settings.AtlasBaseHeight, _settings.AtlasScaleMultiplier),
            AtlasBiomeBorderThickness: _settings.AtlasBiomeBorderThickness,
            AtlasShowNodeSprites: _settings.AtlasShowNodeSprites,
            AtlasDrawLinesSearchQuery: true,
            AtlasShowContentIcons: _settings.AtlasShowContentIcons,
            AtlasContentIconSize: _settings.AtlasContentIconSize,
            AtlasUseUniversalFont: _settings.AtlasUseUniversalFont,
            AtlasDefaultBackgroundColor: _settings.AtlasDefaultBackgroundColor,
            AtlasDefaultFontColor: _settings.AtlasDefaultFontColor,
            AtlasLanguage: _settings.AtlasLanguage,
            AtlasTagCatalog: _atlasOpen ? _atlasTagCatalog.ToArray() : null,
            AtlasScale: (float)atlasProj[0],
            AtlasScaleY: (float)atlasProj[4],
            AtlasOffX: (float)atlasProj[2],
            AtlasOffY: (float)atlasProj[5],
            AtlasShearX: (float)atlasProj[1],
            AtlasShearY: (float)atlasProj[3],
            AtlasPersX: (float)atlasProj[6],
            AtlasPersY: (float)atlasProj[7],
            AtlasStart: _atlasOpen ? _atlasStartPt : null,
            AtlasEnd: _atlasOpen ? _atlasEndPt : null,
            AtlasRoute: (_atlasOpen && _atlasRoutePublish.Count >= 2) ? _atlasRoutePublish : null,
            AtlasRoutes: (_atlasOpen && _atlasRoutesPublish.Count > 0) ? _atlasRoutesPublish : null,
            AtlasCurrent: _atlasOpen ? _atlasCurrentPt : null,
            AtlasFogShips: (_atlasOpen && _atlasFogShipsPublish.Length > 0) ? _atlasFogShipsPublish : null,
            AtlasLeylines: (_atlasOpen && _atlasLeylinePublish.Length > 0) ? _atlasLeylinePublish : null,
            AtlasUnchartedLeylineColor: _settings.AtlasUnchartedLeylineColor,
            AtlasUnchartedLeylineThickness: _settings.AtlasUnchartedLeylineThickness,
            AtlasShowUnchartedLeylines: _settings.AtlasShowUnchartedLeylines,
            AtlasShowIslandRumours: _settings.AtlasShowIslandRumours,
            AtlasShowIslandRumourBadges: _settings.AtlasShowIslandRumourBadges,
            AtlasIslandRumourPriorityColor: _settings.AtlasIslandRumourPriorityColor,
            AtlasRitualPredictions: (_atlasOpen && _atlasRitualPredPublish.Length > 0) ? _atlasRitualPredPublish : null,
            AtlasRitualPlannerRows: (_atlasOpen && _atlasRitualPlannerPublish.Length > 0) ? _atlasRitualPlannerPublish : null,
            AtlasRitualNodeCenters: _atlasOpen ? _atlasRitualNodeCentersPublish : null,
            AtlasShowRitualPrediction: _settings.AtlasShowRitualPrediction,
            AtlasShowRitualPlanner: _settings.AtlasShowRitualPlanner,
            AtlasRitualLineActive: _atlasRitualLineActive,
            AtlasRitualPlannerFontScale: _settings.AtlasRitualPlannerFontScale,
            AtlasRitualLineLength: _atlasRitualLineLength,
            AtlasRitualCommittedMaps: _atlasRitualCommittedMaps,
            AtlasRitualPlannerTotalChains: _atlasRitualPlannerTotalChains,
            AtlasRitualPlannerCapped: _atlasRitualPlannerCapped,
            CursorInspectTitle: _cursorInspectTitle,
            CursorInspectMeta: _cursorInspectMeta,
            MapDiag: _mapDiag,
            PathDiagNote: pathDiag,
            Amanamu: BuildAmanamuView(),
            MapContent: snap.MapContent,
            MapContentStyle: _settings.MapContent,
            RitualWisps: snap.RitualWisps,
            RitualStyle: _settings.Ritual,
            RadarHidden: _settings.HideRadarInTown && ZoneGuide.IsTownOrHideout(snap.AreaCode ?? ""));
        // Manual content hiding keeps the compact taskbar available. Clicking our own menu can
        // briefly move foreground focus from PoE2 to the overlay; only a genuinely external
        // Alt-Tab should suppress the whole overlay window.
        _imguiOverlay?.SetDrawEnabled(ShouldShowOverlayWindow(live.InGame, realActive, overlayFocused));
        _imguiOverlay?.UpdateContext(ctx);
        _settingsUi?.UpdateStatus(ctx, _renderingEnabled);

        var overlayMetrics = _imguiOverlay?.GetRenderMetrics().Snapshot() ?? default;
        _perf.RecordRender(
            overlayMetrics.RenderMs,
            0,
            overlayMetrics.NameplatesMs,
            overlayMetrics.MapMs,
            overlayMetrics.PathsMs,
            overlayMetrics.NavMenuMs,
            overlayMetrics.AtlasMs);
        _processMetrics.Sample(
            enabled: true,
            PerformanceCadence.ClampHz(_settings.MetricsRefreshHz, 1, 10));

        _perfSnapshot = _perf.RecordFrame(
            tickMs: ElapsedMs(tickStart),
            worldMs: _worldTickMs,
            entitiesMs: 0,
            hpBarsMs: hpBarsMs,
            mainReadCount: _reader.ReadCount,
            mainReadBytes: _reader.BytesRead,
            worldReadCount: _worldReader.ReadCount,
            worldReadBytes: _worldReader.BytesRead,
            failedReads: _reader.FailedReads + _worldReader.FailedReads,
            entityCount: _entities.Count,
            hpBarCount: _hpFrame.Length,
            selectedPathCount: _renderPathSnapshot.Length,
            renderFps: overlayMetrics.RenderFps,
            renderMs: overlayMetrics.RenderMs,
            processCpuPct: _processMetrics.CpuPercent,
            workingSetMb: _processMetrics.WorkingSetMb,
            gpuPercent: _processMetrics.GpuPercent,
            gpuMemoryMb: _processMetrics.GpuMemoryMb) with { Late = _imguiOverlay?.GetRenderMetrics().Late ?? default };
    }
    private static double ElapsedMs(long start)
        => Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    private LiveFrameState RefreshLiveFrame(WorldSnapshot snap, int windowWidth, int windowHeight, bool drawActive, bool realActive)
    {
        if (_mainLandmarksInvalid)
        {
            _mainLandmarksInvalid = false;
            _live.LandmarkClusterGap = _appliedClusterGap;
            _live.InvalidateLandmarks();
        }

        var inGame = _live.TryResolve(out var inGameState, out var areaInstance, out var localPlayer);
        if (!inGame)
            return LiveFrameState.Empty;

        _playerRender = _live.RenderOf(localPlayer);
        _areaInstanceForApi = areaInstance;
        _inGameStateForApi = inGameState;
        _areaHash = _live.AreaHash(areaInstance);

        var player = _live.PlayerGrid(localPlayer) ?? NumVec2.Zero;
        var playerWorld = _live.PlayerWorld(localPlayer) is { } pw
            ? new System.Numerics.Vector3(pw.X, pw.Y, pw.Z)
            : new System.Numerics.Vector3(
                player.X * POE2Radar.Core.Pathfinding.GridConstants.GridToWorld,
                player.Y * POE2Radar.Core.Pathfinding.GridConstants.GridToWorld,
                0f);
        var playerTerrainHeight = _live.PlayerTerrainHeight(localPlayer) ?? Poe2Live.GroundHeight(_worldTerrain, player);

        if (_atlasOpen && (!_atlas.IsAtlasOpen(inGameState) || !_atlas.IsCanvasLive()))
            CloseAtlasSession();

        var maps = _cachedMaps;
        if (!_atlasOpen)
        {
            // Map HUD reads run every tick via RefreshHudLock when the overlay is drawing; keep LiveRefreshHz
            // reads only when the overlay is hidden so cached shift/zoom stay warm for the next focus.
            if (!drawActive)
            {
                maps = _live.ReadMaps(inGameState, areaInstance, windowWidth, windowHeight);
                _cachedMaps = maps;
            }
            else
                maps = _cachedMaps;

            if (_settings.ShowPerfStats)
                _mapDiag = _live.MapDiagnostics(inGameState, windowWidth, windowHeight);
        }

        MaybeMigratePerTypeRules();

        var needsCamera =
            _settings.ShowPathWorld ||
            _renderPathSnapshot.Length > 0 ||
            _hpFrame.Length > 0 ||
            _settings.HpBarNormal || _settings.HpBarMagic || _settings.HpBarRare || _settings.HpBarUnique ||
            (_settings.PickupHelper.Enabled && _settings.PickupHelper.Mode != 1) ||
            (_settings.Amanamu.Enabled && _settings.Amanamu.ShowWorldOverlay && _amanamuAlerts.Length > 0) ||
            _snapshot.RitualWisps.Length > 0 ||
            _settings.TrackEntityHotkey > 0 || _settings.HideEntityHotkey > 0;
        _cameraMatrix = needsCamera ? CopyCameraMatrix(_live.CameraMatrix(inGameState)) : null;

        if (realActive)
            TickAutoFlask(localPlayer);
        else
            _flaskNote = _autoFlask ? "paused (PoE2 not focused)" : "OFF (F8)";

        return new LiveFrameState(
            true, inGameState, areaInstance, localPlayer, player, playerWorld, playerTerrainHeight,
            maps, _areaHash, _cameraMatrix);
    }

    /// <summary>Fast HUD lock between live refreshes: player grid + map shift/zoom/rect at render cadence
    /// when the map overlay is active so markers stay pixel-locked to the game HUD.</summary>
    private LiveFrameState RefreshHudLock(LiveFrameState live, int windowWidth, int windowHeight, bool drawActive, bool atlasOpen)
    {
        if (!live.InGame || live.LocalPlayer == 0 || live.InGameState == 0 || live.AreaInstance == 0)
            return live;

        var player = _live.PlayerGrid(live.LocalPlayer) ?? live.PlayerGrid;
        var playerTerrainHeight = _live.PlayerTerrainHeight(live.LocalPlayer) ?? Poe2Live.GroundHeight(_worldTerrain, player);
        var maps = live.Maps;

        if (drawActive && !atlasOpen)
        {
            maps = _live.ReadMaps(live.InGameState, live.AreaInstance, windowWidth, windowHeight);
            _cachedMaps = maps;
        }

        if (player == live.PlayerGrid && maps.Equals(live.Maps) && playerTerrainHeight.Equals(live.PlayerTerrainHeight))
            return live;

        return live with
        {
            PlayerGrid = player,
            PlayerTerrainHeight = playerTerrainHeight,
            Maps = maps,
        };
    }

    private string BuildPathDiag(LiveFrameState live)
    {
        if (!live.InGame) return "";
        var count = _renderPathSnapshot.Length;
        if (!_settings.AnyPathLayerEnabled && count == 0) return "";

        var layers = new List<string>(3);
        if (_settings.ShowPathWorld && _settings.ShowGroundWaypoints) layers.Add("grd");
        if (_settings.ShowPathMap) layers.Add("map");
        if (_settings.ShowPathMinimap) layers.Add("mini");
        var note = $"paths:{count} layers:{string.Join(",", layers)}";
        if (_settings.ShowPathWorld && _settings.ShowGroundWaypoints &&
            live.CameraMatrix is not { Length: >= 16 })
            note += " | ground paths need camera matrix (read failed)";
        return note;
    }

    // Only decides which monsters have a bar. Where it is and how full comes from the overlay thread, every frame.
    private const int HpBarMinHz = 15;

    private void RefreshHpBars(WorldSnapshot snap)
    {
        if (snap.HpSpecs.Length == 0)
        {
            if (_hpFrame.Length > 0) _hpFrame = Array.Empty<HpBarTarget>();
            return;
        }

        var cap = Math.Clamp(_settings.MaxLiveHpBars, 0, 256);
        if (cap == 0)
        {
            _hpFrame = Array.Empty<HpBarTarget>();
            return;
        }

        var hpFrame = new List<HpBarTarget>(Math.Min(cap, snap.HpSpecs.Length));
        foreach (var spec in snap.HpSpecs.OrderBy(HpBarPriority).Take(cap))
        {
            if (!_live.TryLiveBar(spec.Entity, out var w, out var cur, out var max, out var esCur, out var esMax) || max <= 0 || cur <= 0)
                continue;
            var esFrac = esMax > 0 && esCur > 0 ? Math.Clamp((float)esCur / esMax, 0f, 1f) : 0f;
            hpFrame.Add(new HpBarTarget(w, Math.Clamp((float)cur / max, 0f, 1f), esFrac, spec.Width, spec.Height, spec.Fill, spec.BorderWidth, spec.Border,
                spec.Entity, _live.RenderOf(spec.Entity),
                _settings.HpBars.CanCull(spec.Rarity, cur + Math.Max(0, esCur), max + Math.Max(0, esMax)), _live.LifeOf(spec.Entity), spec.Rarity, cur + Math.Max(0, esCur)));
        }
        _hpFrame = hpFrame.Count > 0 ? hpFrame.ToArray() : Array.Empty<HpBarTarget>();
    }

    private static int HpBarPriority(HpBarSpec spec)
        => spec.Rarity switch
        {
            Poe2Live.Rarity.Unique => 0,
            Poe2Live.Rarity.Rare => 1,
            Poe2Live.Rarity.Magic => 2,
            Poe2Live.Rarity.Normal => 3,
            _ => 4,
        };

    private static float[]? CopyCameraMatrix(float[]? source)
    {
        if (source is not { Length: >= 16 }) return null;
        var copy = new float[16];
        Array.Copy(source, copy, 16);
        return copy;
    }


    private MapFrame BuildLargeMapFrame(
        Poe2Live.MapUi map,
        int windowWidth,
        int windowHeight,
        float playerTerrainHeight)
    {
        // MordWraith/Gamehelper Radar parity: live UI center + pan/default shift + calibrated bias.
        // Scale is its 2560x1600 base diagonal adjusted only by the live map height and zoom.
        var w = MathF.Max(1f, windowWidth);
        var h = MathF.Max(1f, windowHeight);
        var hasLiveAnchor =
            map.HasScreenRect &&
            float.IsFinite(map.CenterX) &&
            float.IsFinite(map.CenterY);
        var mapCenter = hasLiveAnchor
            ? new NumVec2(map.CenterX, map.CenterY)
            : new NumVec2(w * 0.5f, h * 0.5f);
        var center = GameHelperRadarProjection.LargeMapCenter(
            mapCenter,
            new NumVec2(map.ShiftX, map.ShiftY),
            new NumVec2(map.DefaultShiftX, map.DefaultShiftY),
            new NumVec2(_settings.OffX, _settings.OffY));
        var zoom = map.Zoom > 0f ? map.Zoom : 1f;
        var mapHeight = map.Height > 1f ? map.Height : h;
        var scale = GameHelperRadarProjection.LargeMapScale(
            mapHeight,
            zoom,
            MathF.Max(0.01f, _settings.LargeMapScaleMultiplier));
        return new MapFrame(
            center,
            scale,
            w,
            h,
            map.Element,
            playerTerrainHeight,
            NumVec2.Zero,
            IsMinimap: false);
    }

    private MapFrame BuildMiniMapFrame(Poe2Live.MapUi map, int windowWidth, int windowHeight, float playerTerrainHeight)
    {
        var fallbackSide = MathF.Max(1f, MathF.Min(windowWidth, windowHeight) * 0.28f);
        var width = map.Width;
        var height = map.Height;
        var x = map.PositionX;
        var y = map.PositionY;
        var hasUiFrame =
            map.Element != 0 &&
            map.HasScreenRect &&    // raw unscaled values must never place the on-screen frame
            float.IsFinite(width) && float.IsFinite(height) &&
            float.IsFinite(x) && float.IsFinite(y) &&
            width >= 32f && height >= 32f &&
            width <= MathF.Max(1f, windowWidth) && height <= MathF.Max(1f, windowHeight);

        if (!hasUiFrame)
        {
            width = fallbackSide;
            height = fallbackSide;
            x = MathF.Max(0f, windowWidth - width - 18f);
            y = 18f;
        }

        var center = GameHelperRadarProjection.MiniMapCenter(
            new NumVec2(x, y),
            new NumVec2(width, height),
            userXOffset: 0f);
        // GameHelper minimap scale uses the same height-derived diagonal with its 0.748 baseline.
        var scale = GameHelperRadarProjection.MiniMapScale(
            MathF.Max(1f, height),
            map.Zoom > 0f ? map.Zoom : 1f,
            MathF.Max(0.01f, _settings.ScaleMul));
        return new MapFrame(center, scale, width, height, map.Element, playerTerrainHeight, new NumVec2(x, y), IsMinimap: true);
    }

    /// <summary>Decide which monsters get an HP bar and precompute each bar's style (width + packed
    /// fill/border colours) at WORLD rate. This is the work that used to run per entity per render frame in
    /// the renderer (rarity gate + rule resolve + colour parse); doing it once per world tick — only for
    /// mobs with a live HP pool — leaves the render-frame path to just re-read position/HP and draw, which
    /// is what keeps 50–100 bars smooth without re-resolving thousands of entities every frame.</summary>
    private List<HpBarSpec> BuildHpSpecsFrom(List<Poe2Live.EntityDot> entities)
    {
        var specs = new List<HpBarSpec>();
        var hb = _settings.HpBars;
        foreach (var e in entities)
        {
            if (e.Category != Poe2Live.EntityCategory.Monster) continue;
            if (!e.IsAlive || e.HpMax <= 0) continue;
            var on = e.Rarity switch
            {
                Poe2Live.Rarity.Normal => _settings.HpBarNormal,
                Poe2Live.Rarity.Magic  => _settings.HpBarMagic,
                Poe2Live.Rarity.Rare   => _settings.HpBarRare,
                Poe2Live.Rarity.Unique => _settings.HpBarUnique,
                _                      => false,
            };
            if (!on) continue;
            // Match map dots: only skip explicit state hides (dead/opened). Do NOT apply ImportantOnly
            // trash here — magic/rare bars should show even when trash dots are curated off the map.
            var rule = _ruleEngine.ResolveGlobal(e, _entities);
            if (rule is { Hide: true }) continue;
            var (bw, bh, fillHex, borderW, borderHex) = HpBarStyleFor(e.Rarity, hb);
            if (bw <= 0f) continue;
            specs.Add(new HpBarSpec(e.Address, e.Rarity, bw, bh, PackColor(fillHex), borderW, PackColor(borderHex)));
        }
        return specs;
    }

    // The bars have colors of their own: the map's are white for "the icon's own colors".
    private static (float Width, float Height, string Fill, float BorderW, string BorderHex) HpBarStyleFor(Poe2Live.Rarity rarity, HpBarSettings hb)
        => rarity switch
        {
            Poe2Live.Rarity.Normal => (hb.WidthNormal, hb.Height, hb.ColorNormal, hb.BorderNormal, hb.BorderColorNormal),
            Poe2Live.Rarity.Magic => (hb.WidthMagic, hb.HeightMagic, hb.ColorMagic, hb.BorderMagic, hb.BorderColorMagic),
            Poe2Live.Rarity.Rare => (hb.WidthRare, hb.HeightRare, hb.ColorRare, hb.BorderRare, hb.BorderColorRare),
            Poe2Live.Rarity.Unique => (hb.WidthUnique, hb.HeightUnique, hb.ColorUnique, hb.BorderUnique, hb.BorderColorUnique),
            _ => (0f, 0f, hb.ColorNormal, 0f, hb.BorderColorNormal),
        };

    /// <summary>Parse a "#RRGGBB" hex colour to packed 0xFFRRGGBB once (opacity = 1, matching the old
    /// per-frame ParseColor(hex, 1f) for HP bars). Falls back to opaque white on a malformed string.</summary>
    private static uint PackColor(string hex)
    {
        if (hex is { Length: >= 7 } && hex[0] == '#'
            && byte.TryParse(hex.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, null, out var r)
            && byte.TryParse(hex.AsSpan(3, 2), System.Globalization.NumberStyles.HexNumber, null, out var g)
            && byte.TryParse(hex.AsSpan(5, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        return 0xFFFFFFFFu;
    }

    /// <summary>
    /// Auto-flask: press the life/mana flask key when the corresponding pool drops below its
    /// threshold. Hard-gated: enabled + PoE2 is the foreground window + per-flask cooldown.
    /// The life flask's trigger pool is selectable (LifeFlaskMode): Health%, Energy Shield%, or
    /// Either — ES is ignored on builds with no ES pool, so "Either" is safe for a pure-life build.
    /// </summary>
    private void TickAutoFlask(nint localPlayer)
    {
        // No plausible vitals read (Life component missing, or vital offsets drifted past the auto-
        // relocation's reach): DON'T fire — firing on unknown HP would either spam or never trigger.
        // Surface it so a post-patch break is visible instead of silently "armed but never fires".
        if (_live.PlayerVitals(localPlayer) is not { } v)
        {
            _flaskNote = "paused (vitals unreadable — offsets may have drifted)";
            return;
        }
        _hpPct = v.HpPct; _manaPct = v.ManaPct; _esPct = v.EsPct;

        if (!_autoFlask) { _flaskNote = "OFF (F8)"; return; }
        if (!IsGameFocused()) { _flaskNote = "paused (PoE2 not focused)"; return; }
        _flaskNote = "armed";

        // Which pool(s) the single life-flask key watches. ES only participates when a real ES pool is
        // present (HasEs) — a build with no shield never trips the ES branch even in "Either" mode.
        var hpLow = v.HpPct < _settings.LifeThresholdPct;
        var esLow = v.HasEs && v.EsPct < _settings.EsThresholdPct;
        var (lifeTrigger, lifeReason) = _settings.LifeFlaskMode switch
        {
            "EnergyShield" => (esLow, $"es@{v.EsPct:F0}%"),
            "Either"       => (hpLow || esLow, hpLow ? $"life@{v.HpPct:F0}%" : $"es@{v.EsPct:F0}%"),
            _              => (hpLow, $"life@{v.HpPct:F0}%"), // "Health" (default)
        };

        var now = DateTime.UtcNow;
        if (lifeTrigger && now - _lifeFiredAt >= TimeSpan.FromMilliseconds(_settings.LifeCooldownMs))
        {
            _lifeFiredAt = now;
            _flaskNote = SendInputNative.Press((ushort)_settings.LifeKey) ? lifeReason : "life key could not be pressed";
        }
        if (v.ManaPct < _settings.ManaThresholdPct &&
            now - _manaFiredAt >= TimeSpan.FromMilliseconds(_settings.ManaCooldownMs))
        {
            _manaFiredAt = now;
            _flaskNote = SendInputNative.Press((ushort)_settings.ManaKey) ? $"mana@{v.ManaPct:F0}%" : "mana key could not be pressed";
        }
    }

    /// <summary>Poll overlay hotkeys (keyboard, mouse VK, or Xbox pad). Map calibration is web-only.</summary>
    private void HandleHotkeys()
    {
        HotkeyPoll.BeginTick(_settings);

        if (HotkeyPressed(_settings.AutoFlaskToggleHotkey, ref _nextToggleAt))
        {
            _autoFlask = !_autoFlask;
            Console.WriteLine($"\nAuto-flask: {(_autoFlask ? "ON" : "OFF")}");
        }

        if (HotkeyPressed(_settings.QuitHotkey, ref _nextQuitAt, debounceMs: 0))
            { Console.WriteLine("\nQuit hotkey — exiting."); RequestShutdown(); }

        if (HotkeyPressed(_settings.OpenDashboardHotkey, ref _nextBrowserAt, debounceMs: 800, requireGameFocus: true))
            OpenDashboard();

        if (HotkeyPressed(_settings.ToggleSettingsHotkey, ref _nextSettingsAt, requireGameFocus: true))
            ToggleSettingsUi();

        if (HotkeyPressed(_settings.ToggleRenderingHotkey, ref _nextRenderToggleAt))
            ToggleOverlayRendering();

        var lootDetailsDown = _settings.LootTracker.DetailsHotkey > 0 &&
            IsGameFocused() &&
            HotkeyPoll.IsDown(_settings.LootTracker.DetailsHotkey);
        if (lootDetailsDown && !_lootDetailsKeyWasDown)
            _imguiOverlay?.CycleLootDetails();
        _lootDetailsKeyWasDown = lootDetailsDown;

        if (DateTime.UtcNow >= _nextPathKeyAt)
        {
            if (HotkeyPressed(_settings.AddNearestPathHotkey, ref _nextPathKeyAt))
                AddNearestPathTarget();
            else if (HotkeyPressed(_settings.ClearPathsHotkey, ref _nextPathKeyAt))
                ClearPathTargets();
        }

        if (HotkeyPressed(_settings.AutoPathToggleHotkey, ref _nextAutoPathToggleAt, requireGameFocus: true))
        {
            _settings.AutoPathNavigable = !_settings.AutoPathNavigable;
            _settings.Save();
            Console.WriteLine($"\nAuto-path: {(_settings.AutoPathNavigable ? "ON" : "OFF")}");
        }

        if (HotkeyPressed(_settings.AtlasPickHotkey, ref _nextInspectAt, debounceMs: 250))
            AtlasRoutePick();
    }

    private void ToggleOverlayRendering()
    {
        _renderingEnabled = !_renderingEnabled;
        Console.WriteLine($"\nOverlay rendering: {(_renderingEnabled ? "ON" : "OFF")}");
    }

    private bool HotkeyPressed(int binding, ref DateTime nextAt, int debounceMs = 300, bool requireGameFocus = false)
    {
        if (binding <= 0 || !HotkeyPoll.IsDown(binding)) return false;
        if (requireGameFocus && !IsGameFocused()) return false;
        if (debounceMs > 0 && DateTime.UtcNow < nextAt) return false;
        if (debounceMs > 0) nextAt = DateTime.UtcNow.AddMilliseconds(debounceMs);
        return true;
    }

    /// <summary>F4/F5 cursor picks — run after map frames + entities are refreshed this tick.</summary>
    private void HandleCursorPickHotkeys()
    {
        HotkeyPoll.BeginTick(_settings);
        if (!IsGameFocused() || _areaInstanceForApi == 0) return;

        var settingsOpen = SettingsUiOpen;
        if (_settingsWereOpen && !settingsOpen)
        {
            _hideKeyWasDown = false;
            _trackKeyWasDown = false;
        }
        _settingsWereOpen = settingsOpen;
        if (settingsOpen) return;

        var hideDown = _settings.HideEntityHotkey > 0 && HotkeyPoll.IsDown(_settings.HideEntityHotkey);
        if (hideDown && !_hideKeyWasDown)
            HideEntityUnderCursor();
        _hideKeyWasDown = hideDown;

        var inspectDown = _settings.TrackEntityHotkey > 0 && HotkeyPoll.IsDown(_settings.TrackEntityHotkey);
        if (inspectDown && !_trackKeyWasDown)
            InspectEntityUnderCursor();
        _trackKeyWasDown = inspectDown;
    }

    private bool TryGetCursorClient(out NumVec2 cursor, string? logPrefix = null)
    {
        if (!GetCursorPos(out var screenPt))
        {
            if (logPrefix != null)
                Console.WriteLine($"\n[{logPrefix}] could not read cursor position.");
            cursor = default;
            return false;
        }

        var client = new OverlayNative.POINT { X = screenPt.X, Y = screenPt.Y };
        if (_gameHwnd == 0 || !OverlayNative.ScreenToClient(_gameHwnd, ref client))
        {
            if (logPrefix != null)
                Console.WriteLine($"\n[{logPrefix}] could not map cursor to game client area.");
            cursor = default;
            return false;
        }

        cursor = new NumVec2(client.X, client.Y);
        return true;
    }

    private float[]? ResolveCameraMatrixForPick()
    {
        var live = _liveFrame;
        if (live.CameraMatrix is { Length: >= 16 }) return live.CameraMatrix;
        if (_cameraMatrix is { Length: >= 16 }) return _cameraMatrix;
        if (!live.InGame || live.InGameState == 0) return null;
        var matrix = CopyCameraMatrix(_live.CameraMatrix(live.InGameState));
        if (matrix != null) _cameraMatrix = matrix;
        return matrix;
    }

    private void UpdateCursorInspect(LiveFrameState live)
    {
        _cursorInspectTitle = null;
        _cursorInspectMeta = null;
        if (_areaInstanceForApi == 0 || _atlasOpen) return;
        if (SettingsUiOpen) return;
        if (!TryGetCursorClient(out var cursor)) return;
        if (!TryPickEntityAt(cursor, live.PlayerGrid, out var entity, out _)) return;

        var rule = _ruleEngine.Resolve(entity, _areaCode, _settings.ImportantOnly, _entities);
        _cursorInspectTitle = EntityLabel(entity, rule);
        _cursorInspectMeta = entity.Metadata;
    }

    private bool TryPickEntityAt(
        NumVec2 cursor,
        NumVec2 playerGrid,
        out Poe2Live.EntityDot entity,
        out string? failReason)
    {
        entity = default;
        failReason = null;

        ResolveGameClientSize(out var windowWidth, out var windowHeight);
        if (windowWidth <= 0 || windowHeight <= 0)
        {
            failReason = "game client size unavailable";
            return false;
        }

        IReadOnlyList<Poe2Live.EntityDot> entities =
            _snapshot.Entities.Length > 0 ? _snapshot.Entities : _entities;
        var (largeFrame, miniFrame) = ActiveMapFrames(_liveFrame.Maps);
        if (!EntityUnderCursorPicker.TryPick(
                cursor,
                windowWidth,
                windowHeight,
                largeFrame,
                miniFrame,
                playerGrid,
                entities,
                _settings.ImportantOnly,
                _settings.Styles,
                e => _ruleEngine.Resolve(e, _areaCode, _settings.ImportantOnly, _entities),
                _settings.GlobalIconScale,
                ResolveCameraMatrixForPick(),
                out entity))
        {
            failReason = "no entity under cursor";
            return false;
        }

        return true;
    }

    private (MapFrame Large, MapFrame Mini) ActiveMapFrames(Poe2Live.MapViews maps)
    {
        var large = MapOverlayDrawPolicy.ShouldDrawLargeMap(maps.LargeMap) ? _lastMapFrame : default;
        var mini = MapOverlayDrawPolicy.ShouldDrawMinimap(maps.LargeMap, maps.MiniMap) ? _lastMiniMapFrame : default;
        return (large, mini);
    }

    private bool TryPickEntityUnderCursor(string failPrefix, out Poe2Live.EntityDot entity)
    {
        entity = default;
        if (!TryGetCursorClient(out var cursor, failPrefix)) return false;

        if (!TryPickEntityAt(cursor, _lastPlayerGrid, out entity, out var failReason))
        {
            Console.WriteLine($"\n[{failPrefix}] {failReason}.");
            return false;
        }

        return true;
    }

    /// <summary>Hotkey: pick the map icon under the cursor and add its TypeToken to the hidden-metadata cull list.</summary>
    private void HideEntityUnderCursor()
    {
        if (!TryPickEntityUnderCursor("hide", out var entity)) return;

        var pattern = EntityDisplayHelper.TypeToken(entity.Metadata);
        if (pattern.Length == 0)
        {
            var slash = entity.Metadata.LastIndexOf('/');
            pattern = slash >= 0 ? entity.Metadata[(slash + 1)..] : entity.Metadata;
        }

        if (string.IsNullOrWhiteSpace(pattern))
        {
            Console.WriteLine("\n[hide] entity has no metadata token.");
            return;
        }

        if (_hidden.Add(pattern))
        {
            Console.WriteLine($"\n[hide] Added pattern '{pattern}' — metadata: {entity.Metadata}");
            _entities = _entities.Where(ent => !_hidden.IsHidden(ent.Metadata)).ToList();
        }
        else
            Console.WriteLine($"\n[hide] Pattern '{pattern}' already hidden.");
    }

    /// <summary>Hotkey: pick entity under cursor → add to display rules and open settings.</summary>
    private void InspectEntityUnderCursor()
    {
        if (!TryPickEntityUnderCursor("inspect", out var entity)) return;

        var merged = _ruleEngine.Resolve(entity, _areaCode, _settings.ImportantOnly, _entities);
        var token = EntityDisplayHelper.TypeToken(entity.Metadata);
        if (token.Length == 0)
        {
            Console.WriteLine("\n[inspect] entity has no metadata token.");
            return;
        }

        var displayLabel = EntityDisplayHelper.FormatEntityLabel(entity, merged, _entities, _areaCode);
        var (index, created) = TypeDisplayRulePromoter.Promote(
            _displayRules,
            _zoneOverrides,
            _areaCode,
            token,
            entity,
            merged,
            _settings.Styles,
            displayLabel);

        if (created)
            Console.WriteLine($"\n[inspect] Added display rule for '{token}' — metadata: {entity.Metadata}");
        else
            Console.WriteLine($"\n[inspect] Already in display rules: '{token}' — metadata: {entity.Metadata}");

        var idx = index;
        _commandQueue.Enqueue(() => _imguiOverlay?.FocusDisplayRule(idx));
    }

    /// <summary>F10: pick the atlas tile under the cursor using the live UI-element screen rect.</summary>
    private void AtlasRoutePick()
    {
        if (_inGameStateForApi == 0 || !TryGetCursorClient(out var cursor)) { Console.WriteLine("\n[atlas route] not in game."); return; }
        double curX = cursor.X, curY = cursor.Y;

        Poe2Atlas.AtlasNodeLive? bestIn = null, bestAny = null; double bdIn = 1e18, bdAny = 1e18;
        foreach (var n in _atlas.ReadNodes(_inGameStateForApi, AtlasNodeReadMode.Positions, OverlayWidth, OverlayHeight))
        {
            if (!float.IsFinite(n.ScreenX) || !float.IsFinite(n.ScreenY)) continue;
            var c = n.ScreenCenter;
            double dx = curX - c.X, dy = curY - c.Y, d = dx * dx + dy * dy;
            if (d < bdAny) { bdAny = d; bestAny = n; }     // nearest centre (fallback)
            double hw = (n.ScreenW > 1 ? n.ScreenW : 40) * 0.5, hh = (n.ScreenH > 1 ? n.ScreenH : 40) * 0.5;
            if (Math.Abs(dx) <= hw && Math.Abs(dy) <= hh && d < bdIn) { bdIn = d; bestIn = n; } // cursor inside the tile box
        }
        if ((bestIn ?? bestAny) is not { } b) { Console.WriteLine("\n[atlas route] no tile under cursor (is the Atlas open?)."); return; }

        // 1st press → set START · 2nd press → set END (route computed each tick) · 3rd → reset.
        string stage;
        if (_atlasStartGrid is null) { _atlasStartGrid = b.Grid; _atlasGoalGrid = null; stage = $"START = {b.Grid} '{b.MapName}'  (F10 another tile to set END)"; }
        else if (_atlasGoalGrid is null) { _atlasGoalGrid = b.Grid; stage = $"END = {b.Grid} '{b.MapName}'  (routing from {_atlasStartGrid}; F10 again to reset)"; }
        else { _atlasStartGrid = null; _atlasGoalGrid = null; stage = "route RESET (F10 a tile to set a new START)"; }
        Console.WriteLine($"\n[atlas route] {stage}");
    }

    /// <summary>The atlas projection, derived LIVE from the game window height and live atlas zoom:
    /// screen = relPos × (UIscale×zoom), UIscale = winH/1600. Pure uniform scale, NO offset — relPos
    /// already has pan baked in and the canvas origin sits at screen (0,0) (the long-proven 1080p default
    /// was scale≈0.572 / offset 0). This is what lines up at any resolution with no hand-calibration.
    /// Returned in the 8-coeff homography layout (shear + perspective + offset = 0).</summary>
    private double[] AtlasProjection()
    {
        var h = OverlayHeight;
        float uiScale = h > 0 ? h / 1600f : 1080f / 1600f;
        float scale = uiScale * (_atlasZoom > 0.01f ? _atlasZoom : 0.85f);
        return new double[] { scale, 0, 0, 0, scale, 0, 0, 0 };
    }

    // ── Unified navigation-target selection (draw-only guidance, multi-select). ──────────────
    // Model: _navTargets is one list built each world tick from BOTH tile landmarks AND entity POIs,
    // each addressed by a STABLE STRING id ("t:<path>" / "e:<entityId>"). _selectedIds is the ordered
    // set of selected ids; an id's position in that list is its color SLOT (0..7), so each selected
    // target draws its own A* route + legend swatch in its own color. F6 adds the nearest not-yet-
    // selected target; F7 clears all; clicking a legend row toggles that target. The selection is
    // capped at MaxSelectedTargets (palette size) so colors stay distinct and per-tick planning is
    // bounded. On a zone change the selection is cleared and the persistent auto-nav patterns re-
    // select matching targets.

    /// <summary>
    /// Build the unified navigation-target list for this world tick: every tile landmark first, then
    /// qualifying entity targets nearest-first. Nav qualification is RULE-DRIVEN — the single source of
    /// truth — so what auto-paths is exactly what the display rules say: an entity qualifies iff its
    /// resolved rule is matched, not <see cref="DisplayRule.Hide"/>, and has <see cref="DisplayRule.Navigable"/>.
    /// (No hardcoded POI/unique clauses — those bypassed the rules and made waypoints un-excludable.)
    /// Each target carries <see cref="NavTarget.AutoPath"/> mirroring that flag. Deduped by id.
    /// </summary>
    private List<NavTarget> BuildNavTargets(NumVec2 player)
    {
        var targets = new List<NavTarget>(_landmarks.Count + 16);
        var seen = new HashSet<string>();

        // (a) Tile landmarks — id "t:<key>" (per-cluster). Auto-path when a Tile rule opts in.
        foreach (var lm in _landmarks)
        {
            var id = "t:" + lm.Key;
            if (!seen.Add(id)) continue;
            var autoPath = _displayRules.ResolveTile(lm.Path, requireMatch: false)?.Navigable ?? false;
            var radius = LandmarkGoalSearchRadius(lm.TileCount);
            _pathContents[id] = PathContent.Of(LandmarkLabel(lm));
            targets.Add(new NavTarget(
                id,
                LandmarkLabel(lm),
                lm.Center,
                lm.Path,
                IsEntity: false,
                AutoPath: autoPath,
                TileCount: lm.TileCount,
                GoalSearchRadius: radius,
                RouteAnchors: lm.RouteAnchors ?? Array.Empty<PathCell>()));
        }

        // (b) Entity targets — id "e:<entityId>", nearest-first. An entity qualifies only when its
        // resolved display rule says so (visible + navigable); this is what lets the Entities-tab
        // Nav/Hide toggles (and the web dashboard) actually include/exclude a type from auto-path.
        // An encounter can be several objects on one spot. Only the one with the map icon says it is finished, and
        // that one is out of memory when the player is far away, so remember the spot.
        if (_finishedSpotsArea != _areaHash) { _finishedSpots.Clear(); _finishedSpotsArea = _areaHash; }
        foreach (var e in _entities)
            if (e.IconComplete && !IsFinishedSpot(e.Grid)) _finishedSpots.Add(e.Grid);
        var pois = _entities
            .Where(e => e.IsAlive)
            .Select(e => (e, rule: _ruleEngine.Resolve(e, _areaCode, _settings.ImportantOnly, _entities)))
            .Where(x => x.rule is { Hide: false, Navigable: true })
            .OrderBy(x => NumVec2.DistanceSquared(x.e.Grid, player));
        foreach (var (e, rule) in pois)
        {
            var id = "e:" + e.Id;
            if (!seen.Add(id)) continue;
            _pathContents[id] = PathContent.Of(rule!);
            targets.Add(new NavTarget(
                id,
                EntityLabel(e, rule),
                e.Grid,
                e.Metadata,
                IsEntity: true,
                AutoPath: true,
                TileCount: 1,
                GoalSearchRadius: 24,
                RouteAnchors: Array.Empty<PathCell>(),
                Done: IsFinishedSpot(e.Grid)));
        }

        // (c) Server-authoritative minimap icons — id "s:<gridKey>". Qualify when their rule is
        // navigable; skip if a live entity/landmark already covers the same spot.
        foreach (var icon in _serverIcons)
        {
            var id = "s:" + icon.Key;
            if (!seen.Add(id)) continue;
            if (IsNearExistingNavTarget(icon.Grid, targets)) continue;
            var e = ToEntityDot(icon);
            var rule = _ruleEngine.Resolve(e, _areaCode, _settings.ImportantOnly, _entities);
            if (rule is not { Hide: false, Navigable: true }) continue;
            _pathContents[id] = PathContent.Of(rule);
            targets.Add(new NavTarget(
                id,
                icon.Name,
                icon.Grid,
                icon.Name,
                IsEntity: false,
                AutoPath: true,
                TileCount: 1,
                GoalSearchRadius: 24,
                RouteAnchors: Array.Empty<PathCell>()));
        }

        return targets;

        static bool IsNearExistingNavTarget(NumVec2 grid, List<NavTarget> targets, float radius = 5f)
        {
            var r2 = radius * radius;
            foreach (var t in targets)
                if (NumVec2.DistanceSquared(t.Grid, grid) <= r2)
                    return true;
            return false;
        }
    }

    // Target id → content, for its color. Kept while a target is out of sight; cleared per area.
    private readonly ConcurrentDictionary<string, string> _pathContents = new();

    private string PathColorFor(string id, string label)
        => PathContent.Color(_settings.PathColors, _pathContents.TryGetValue(id, out var content) ? content : PathContent.Of(label));

    private readonly List<NumVec2> _finishedSpots = new();
    private uint _finishedSpotsArea;

    private bool IsFinishedSpot(NumVec2 grid)
    {
        foreach (var spot in _finishedSpots)
            if (NumVec2.DistanceSquared(spot, grid) <= 8f * 8f) return true;
        return false;
    }

    private static int LandmarkGoalSearchRadius(int tileCount)
        => Math.Clamp((int)MathF.Round(23f + MathF.Sqrt(Math.Max(1, tileCount)) * 23f), 32, 96);

    private static Poe2Live.EntityDot ToEntityDot(Poe2Live.ServerMinimapIcon icon)
        => new(
            Id: icon.Id,
            Address: 0,
            Grid: icon.Grid,
            World: icon.World,
            TerrainHeight: 0f,
            Category: Poe2Live.EntityCategory.ServerIcon,
            Metadata: icon.Name,
            HpCur: 0,
            HpMax: 0,
            Poi: false,
            Reaction: 0,
            Rarity: Poe2Live.Rarity.NonMonster,
            Opened: false,
            IconComplete: false,
            IsSleeping: false);

    /// <summary>Remember the friendly label + last known grid for currently visible nav targets, so a
    /// selected entity keeps a readable label and route after it leaves the live entity set.</summary>
    private void RefreshTargetSnapshots(IReadOnlyList<NavTarget> targets)
    {
        if (targets.Count == 0) return;

        var now = DateTime.UtcNow;
        var selected = SnapshotSelection();
        var selectedSet = selected.Count == 0
            ? null
            : new HashSet<TargetSnapshotKey>(selected.Select(TargetSnapshotKeyFor));

        lock (_targetSnapshotLock)
        {
            foreach (var t in targets)
                _targetSnapshots[TargetSnapshotKeyFor(t.Id)] = new TargetSnapshot(
                    t.Name,
                    t.Grid,
                    t.IsEntity,
                    now,
                    t.TileCount,
                    t.GoalSearchRadius,
                    t.RouteAnchors ?? Array.Empty<PathCell>());
            PruneTargetSnapshotsLocked(selectedSet);
        }
    }

    private bool TryGetTargetSnapshot(string id, out TargetSnapshot snapshot)
    {
        lock (_targetSnapshotLock)
            return _targetSnapshots.TryGetValue(TargetSnapshotKeyFor(id), out snapshot);
    }

    private TargetSnapshotKey TargetSnapshotKeyFor(string id) => new(_areaHash, id);

    private void PruneTargetSnapshotsLocked(HashSet<TargetSnapshotKey>? selected)
    {
        if (_targetSnapshots.Count <= MaxTargetSnapshots) return;

        var over = _targetSnapshots.Count - MaxTargetSnapshots;
        var removable = _targetSnapshots
            .Where(kv => selected is null || !selected.Contains(kv.Key))
            .OrderBy(kv => kv.Value.LastSeenUtc)
            .Take(over)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var id in removable)
            _targetSnapshots.Remove(id);
    }

    /// <summary>Zone change: remember the leaving zone's selection (by its instance hash), then either
    /// RESTORE the selection we previously had for the zone we're entering (so a town round-trip keeps
    /// your pathing) or — on a first visit — seed it from the persistent auto-nav patterns. Trackers are
    /// NOT touched here — the per-tick reconciliation (ReconcileTrackers) syncs them to _selectedIds.</summary>
    private void OnAreaChanged()
    {
        int count; bool restored;
        _pathContents.Clear();
        lock (_navLock)
        {
            // Save what was selected in the zone we're leaving, keyed by ITS instance hash.
            // Automatic paths are picked again on return; kept here they would turn into manual ones.
            if (_selectionAreaHash != 0)
                RememberZoneSelection(_selectionAreaHash, _selectedIds.Where(id => !_autoSelectedIds.Contains(id)).ToList());

            _selectedIds.Clear();
            _autoSelectedIds.Clear();
            _selectionCapWarned = false;
            _selectionAreaHash = _areaHash;

            // Returning to a remembered instance → restore its selection verbatim (the user's explicit
            // choices win, including an intentionally-empty one, so a zone they cleared stays cleared).
            List<string>? remembered = null;
            restored = _areaHash != 0 && _zoneSelections.TryGetValue(_areaHash, out remembered);
            if (restored)
            {
                foreach (var id in remembered!)
                {
                    if (_selectedIds.Count >= MaxSelectedTargets) break;
                    if (!_selectedIds.Contains(id)) _selectedIds.Add(id);
                }
            }
            // First visit: AutoSelectNavigable runs right after this and fills in the automatic paths.
            count = _selectedIds.Count;
        }
        _renderPaths.Clear();

        if (count > 0)
            Console.WriteLine($"\nNav: {(restored ? "restored" : "auto-selected")} {count} target(s) on zone change.");
    }

    /// <summary>When <see cref="RadarSettings.AutoPathNavigable"/> is on, keep paths to the nearest navigation
    /// targets (<see cref="RadarSettings.AutoPathCount"/> of them). Targets picked by hand are kept and come on
    /// top. A target the player reached or removed gets no automatic path again in this area.</summary>
    private void AutoSelectNavigable(NumVec2 player)
    {
        if (!_settings.AutoPathNavigable)
        {
            if (_autoSelectedIds.Count == 0) return;
            lock (_navLock)
                StopAutomaticTargetDiscovery(_autoSelectedIds);
            return;
        }

        lock (_navLock)
        {
            var skip = AutoSkipForArea();
            foreach (var t in _navTargets)
                if (_autoSelectedIds.Contains(t.Id) && HasReached(t, player)) skip.Add(t.Id);

            var manual = _selectedIds.Where(id => !_autoSelectedIds.Contains(id)).ToHashSet();
            var count = Math.Min(Math.Clamp(_settings.AutoPathCount, 1, MaxSelectedTargets), MaxSelectedTargets - manual.Count);
            var desired = ChooseAutomaticTargets(_navTargets, player, id => skip.Contains(id) || manual.Contains(id), count)
                .Take(MaxSelectedTargets - manual.Count).ToList();

            foreach (var id in _autoSelectedIds.Where(id => !desired.Contains(id)).ToList())
            {
                _selectedIds.Remove(id);
                _autoSelectedIds.Remove(id);
            }
            foreach (var id in desired)
                if (_autoSelectedIds.Add(id)) _selectedIds.Add(id);
        }
    }

    /// <summary>What a display rule marks for paths goes first, then other landmarks; nearest first in each. Supplies
    /// come on top of the count, so they do not take the place of something else.</summary>
    internal static List<string> ChooseAutomaticTargets(
        IEnumerable<NavTarget> targets, NumVec2 player, Func<string, bool> skip, int count)
    {
        var open = targets.Where(t => !t.Done && !skip(t.Id) && !HasReached(t, player)).ToLookup(IsSupplies);
        return open[true].Concat(open[false]
                .OrderByDescending(t => t.AutoPath)
                .ThenBy(t => NumVec2.DistanceSquared(t.Grid, player))
                .Take(Math.Max(0, count)))
            .Select(t => t.Id)
            .ToList();

        static bool IsSupplies(NavTarget t) => t.AutoPath && SuppliesFinder.IsChest(t.MatchKey);
    }

    /// <summary>A landmark is an area whose center is often not walkable, so being near it is enough. Supplies
    /// and rituals keep their path until they are opened or finished: it is easy to run past one.</summary>
    internal static bool HasReached(NavTarget t, NumVec2 player)
    {
        if (SuppliesFinder.IsChest(t.MatchKey) || t.MatchKey.Contains("/Leagues/Ritual/", StringComparison.Ordinal)) return false;
        var radius = t.Id.StartsWith("t:", StringComparison.Ordinal) ? Math.Min(t.GoalSearchRadius, 40) : 12;
        return NumVec2.DistanceSquared(t.Grid, player) <= radius * radius;
    }

    // Area hash → targets that must not get an automatic path. Guarded by _navLock.
    private readonly Dictionary<uint, HashSet<string>> _autoSkip = new();

    private HashSet<string> AutoSkipForArea()
    {
        if (_autoSkip.TryGetValue(_selectionAreaHash, out var skip)) return skip;
        if (_autoSkip.Count >= MaxRememberedZones) _autoSkip.Remove(_autoSkip.Keys.First());
        return _autoSkip[_selectionAreaHash] = new HashSet<string>();
    }

    internal static void StopAutomaticTargetDiscovery(ISet<string> automaticallySelectedIds)
    {
        // Disabling discovery freezes the current selection. Routes remain selected and visible
        // until the user explicitly removes or clears them.
        automaticallySelectedIds.Clear();
    }

    /// <summary>Store a copy of <paramref name="ids"/> under <paramref name="hash"/>, evicting the
    /// oldest remembered zone when the table is full. Call under <see cref="_navLock"/>.</summary>
    private void RememberZoneSelection(uint hash, List<string> ids)
    {
        if (!_zoneSelections.ContainsKey(hash))
        {
            if (_zoneOrder.Count >= MaxRememberedZones)
            {
                _zoneSelections.Remove(_zoneOrder[0]);
                _zoneOrder.RemoveAt(0);
            }
            _zoneOrder.Add(hash);
        }
        _zoneSelections[hash] = new List<string>(ids);
    }

    /// <summary>Surfacing matcher fed to Poe2Live: a terrain tile surfaces as a landmark when a user
    /// landmark pattern matches OR a (non-hide) "Tile" display rule with explicit match terms matches.
    /// Returns the label to show (empty string = use the tile's derived name), or null to not surface.</summary>
    private string? TileLandmarkMatch(string tilePath)
    {
        var tr = _displayRules.ResolveTile(tilePath, requireMatch: true);
        return tr is { Hide: false } ? (tr.Label ?? "") : null;
    }

    /// <summary>Distinct terrain-tile paths for the current area (served by /api/tiles for the add-rule
    /// picker). Empty when not in game. Cached per area inside Poe2Live.</summary>
    private IReadOnlyList<string> CurrentTilePaths()
        => _areaInstanceForApi != 0 ? _live.TilePaths(_areaInstanceForApi) : Array.Empty<string>();


    /// <summary>F6: add the nearest navigation target not already selected into the selection.</summary>
    private void AddNearestPathTarget()
    {
        if (_navTargets.Count == 0) return;
        var player = _state.Player;

        // _navTargets isn't fully distance-sorted (tiles come first), so scan for the nearest
        // unselected target by grid distance. Snapshot the selection to test membership.
        var selected = SnapshotSelection();
        var bestId = (string?)null;
        var bestD = float.MaxValue;
        foreach (var t in _navTargets)
        {
            if (selected.Contains(t.Id)) continue;
            var d = NumVec2.DistanceSquared(t.Grid, player);
            if (d < bestD) { bestD = d; bestId = t.Id; }
        }
        if (bestId is not null) ToggleSelectionCore(bestId); // shares the cap check + locked mutate + log
    }

    /// <summary>F7: clear the entire path selection. Only edits _selectedIds (under the lock); the
    /// per-tick reconciliation removes the now-orphaned trackers.</summary>
    private void ClearPathTargets()
    {
        bool wasEmpty;
        lock (_navLock)
        {
            wasEmpty = _selectedIds.Count == 0;
            // Otherwise auto-path would fill the map again right away. Targets found later still get a path.
            AutoSkipForArea().UnionWith(_navTargets.Select(t => t.Id));
            _selectedIds.Clear();
            _autoSelectedIds.Clear();
            _selectionCapWarned = false;
        }
        if (!wasEmpty) Console.WriteLine("\nPath targets: cleared");
    }

    /// <summary>
    /// Toggle a navigation target by its stable id (legend-row click / F6 / API). Delegates to the
    /// single locked toggle core so in-game and API mutations share identical semantics.
    /// </summary>
    private void TogglePathTarget(string id) => ToggleSelectionCore(id);

    /// <summary>Add a target id if absent and under the cap. Returns false if already selected or full.</summary>
    private bool AddSelectionCore(string id, bool logSelection = true)
    {
        if (string.IsNullOrEmpty(id)) return false;

        bool added;
        string labels;
        lock (_navLock)
        {
            if (_selectedIds.Contains(id)) return false;
            if (_selectedIds.Count >= MaxSelectedTargets)
            {
                if (!_selectionCapWarned)
                {
                    Console.WriteLine($"\nPath targets: selection full ({MaxSelectedTargets}); ignoring add.");
                    _selectionCapWarned = true;
                }
                return false;
            }

            _selectedIds.Add(id);
            _selectionCapWarned = false;
            added = true;
            labels = string.Join(", ", _selectedIds.Select(TargetLabel));
        }

        if (added && logSelection) Console.WriteLine($"\nPath targets: {labels}");
        return added;
    }

    /// <summary>
    /// THE one place the selection set is mutated. Adds the id if absent (unless at the cap), removes
    /// it if present — all under <see cref="_navLock"/>. Does NOT touch trackers (those are created/
    /// removed by the tick-thread reconciliation from _selectedIds), so it is safe to call from the
    /// HTTP thread. Returns the new selection labels for logging.
    /// </summary>
    private void ToggleSelectionCore(string id, bool logSelection = true)
    {
        if (string.IsNullOrEmpty(id)) return;

        bool changed;
        string labels;
        lock (_navLock)
        {
            if (_selectedIds.Remove(id))
            {
                _autoSelectedIds.Remove(id);
                AutoSkipForArea().Add(id);
                _selectionCapWarned = false;
                changed = true;
            }
            else if (_selectedIds.Count >= MaxSelectedTargets)
            {
                if (!_selectionCapWarned)
                {
                    Console.WriteLine($"\nPath targets: selection full ({MaxSelectedTargets}); ignoring add.");
                    _selectionCapWarned = true;
                }
                return; // over cap — ignore the add
            }
            else
            {
                _selectedIds.Add(id);
                changed = true;
            }

            labels = _selectedIds.Count == 0 ? "none" : string.Join(", ", _selectedIds.Select(TargetLabel));
        }

        if (changed && logSelection) Console.WriteLine($"\nPath targets: {labels}");
    }

    /// <summary>Snapshot the current selection ids (under the lock) into a fresh list — the standard
    /// way every reader observes the selection without holding the lock during its work.</summary>
    private List<string> SnapshotSelection()
    {
        lock (_navLock) return new List<string>(_selectedIds);
    }

    /// <summary>
    /// Tick-thread tracker reconciliation: bring the (tick-thread-owned) <see cref="_trackers"/> map in
    /// line with the selection. Creates a <see cref="RouteTracker"/> (and enqueues its initial replan)
    /// for any selected id lacking one, and removes trackers whose id is no longer selected (their
    /// in-flight results are ignored on drain). This is the ONLY code that adds/removes trackers, so
    /// API-thread selection edits never race the tracker map. Takes a selection snapshot.
    /// </summary>


    /// <summary>
    /// Resolve ANY selected id to display/planning info. Live targets win; cached last-known targets
    /// keep selected entity routes readable/drawable after they leave read range.
    /// </summary>
    private bool TryResolveTargetInfo(
        string id,
        IReadOnlyList<NavTarget> navTargets,
        IReadOnlyList<Poe2Live.Landmark> landmarks,
        IReadOnlyList<Poe2Live.EntityDot> entities,
        uint areaHash,
        out TargetRenderInfo info)
    {
        info = default;
        if (string.IsNullOrEmpty(id) || id.Length < 2) return false;

        foreach (var t in navTargets)
        {
            if (t.Id != id) continue;
            info = new TargetRenderInfo(
                id,
                t.Name,
                t.Grid,
                t.IsEntity,
                NavTargetStatus.Live,
                t.TileCount,
                t.GoalSearchRadius,
                t.RouteAnchors ?? Array.Empty<PathCell>());
            return true;
        }

        if (id.StartsWith("t:", StringComparison.Ordinal))
        {
            var key = id[2..];
            foreach (var lm in landmarks)
            {
                if (lm.Key != key) continue;
                var label = LandmarkLabel(lm);
                var radius = LandmarkGoalSearchRadius(lm.TileCount);
                var anchors = lm.RouteAnchors ?? Array.Empty<PathCell>();
                RememberTargetSnapshot(id, label, lm.Center, isEntity: false, lm.TileCount, radius, anchors);
                info = new TargetRenderInfo(
                    id,
                    label,
                    lm.Center,
                    IsEntity: false,
                    NavTargetStatus.Live,
                    lm.TileCount,
                    radius,
                    anchors);
                return true;
            }
        }
        else if (id.StartsWith("e:", StringComparison.Ordinal) && uint.TryParse(id[2..], out var entityId))
        {
            foreach (var e in entities)
            {
                if (e.Id != entityId) continue;
                var label = EntityLabel(e, _ruleEngine.Resolve(e, _areaCode, _settings.ImportantOnly, entities));
                RememberTargetSnapshot(id, label, e.Grid, isEntity: true, 1, 24, Array.Empty<PathCell>());
                info = new TargetRenderInfo(
                    id,
                    label,
                    e.Grid,
                    IsEntity: true,
                    NavTargetStatus.Live,
                    1,
                    24,
                    Array.Empty<PathCell>());
                return true;
            }
        }

        if (TryGetTargetSnapshot(id, out var cached))
        {
            info = new TargetRenderInfo(
                id,
                cached.Label,
                cached.Grid,
                cached.IsEntity,
                NavTargetStatus.Cached,
                cached.TileCount,
                cached.GoalSearchRadius,
                cached.RouteAnchors);
            return true;
        }

        return false;
    }

    private bool TryResolveTargetGrid(
        string id,
        IReadOnlyList<Poe2Live.Landmark> landmarks,
        IReadOnlyList<Poe2Live.EntityDot> entities,
        out NumVec2 grid)
    {
        if (TryResolveTargetInfo(id, _navTargets, landmarks, entities, _areaHash, out var info))
        {
            grid = info.Grid;
            return true;
        }

        grid = default;
        return false;
    }

    /// <summary>Display label for a selected id: live nav target first, cached last-known label second,
    /// raw id only when the target was never observed.</summary>

    private void RememberTargetSnapshot(
        string id,
        string label,
        NumVec2 grid,
        bool isEntity,
        int tileCount,
        int goalSearchRadius,
        PathCell[] routeAnchors)
    {
        if (string.IsNullOrEmpty(id)) return;
        lock (_targetSnapshotLock)
            _targetSnapshots[TargetSnapshotKeyFor(id)] = new TargetSnapshot(
                label,
                grid,
                isEntity,
                DateTime.UtcNow,
                tileCount,
                goalSearchRadius,
                routeAnchors);
    }

    private void EnqueueReplan(string id, RouteTracker tracker, TargetRenderInfo info, NumVec2 player)
    {
        if (_worldTerrain is not { } terrain)
        {
            tracker.MarkWaitingForTerrain();
            return;
        }
        tracker.MarkReplanRequested();
        _replanner.Enqueue(new BackgroundReplanner.Request(
            id,
            terrain,
            ((int)MathF.Round(player.X), (int)MathF.Round(player.Y)),
            ((int)MathF.Round(info.Grid.X), (int)MathF.Round(info.Grid.Y)),
            info.GoalSearchRadius,
            info.RouteAnchors,
            _worldDoorOverrides,
            AllowPartialPath: true));
    }

    private string TargetLabel(string id)
    {
        return TryResolveTargetInfo(id, _navTargets, _landmarks, _entities, _areaHash, out var info) ? info.Label : id;
    }

    /// <summary>Friendly display label for a tile landmark (curated if enabled + present, else derived).</summary>
    private string LandmarkLabel(Poe2Live.Landmark lm)
        => EntityDisplayHelper.FormatLandmarkLabel(
            lm.Path,
            _settings.UseCuratedLandmarks ? lm.CuratedName : null,
            lm.Name,
            _entities,
            _areaCode);

    /// <summary>One-time: relocate per-token rows from display_rules.json into zone overrides for the
    /// current area code (legacy Types-in-zone wrote globals).</summary>
    private void MaybeMigratePerTypeRules()
    {
        if (_settings.PerTypeRulesMigrated || string.IsNullOrEmpty(_areaCode)) return;

        var rules = _displayRules.All.ToList();
        var removed = 0;
        for (var i = rules.Count - 1; i >= 0; i--)
        {
            if (!EntityDisplayHelper.IsPerTypeEntityRule(rules[i])) continue;
            var token = rules[i].Match[0];
            _zoneOverrides.SetOverride(_areaCode, token, rules[i].Hide, rules[i].Navigable);
            rules.RemoveAt(i);
            removed++;
        }
        if (removed > 0) _displayRules.Replace(rules);
        _settings.PerTypeRulesMigrated = true;
        _settings.Save();
        if (removed > 0)
            Console.WriteLine($"Migrated {removed} per-type global rule(s) to zone overrides for '{_areaCode}'.");
    }

    private static void LogMissingHpBarTextures()
    {
        foreach (var name in new[] { "full_bar.png", "hollow_bar.png" })
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Overlay", "Textures", name);
            if (!File.Exists(path))
                Console.Error.WriteLine($"HP bar texture not found: Overlay/Textures/{name}");
        }
    }

    /// <summary>
    /// Turn an entity metadata path into a readable label: take the last '/'-segment, strip a trailing
    /// "_NN"/digit run, and insert spaces before interior capitals
    /// (e.g. ".../Expedition2/Expedition2Encounter" → "Expedition Encounter";
    /// "Waypoint_LongActivationRadius" → "Waypoint Long Activation Radius").
    /// </summary>
    private string EntityLabel(Poe2Live.EntityDot e, DisplayRule? rule)
        => EntityDisplayHelper.FormatEntityLabel(e, rule, _entities, _areaCode);

    /// <summary>Build the legend rows (one per unified navigation target), marking the selected targets
    /// and their selection-order color slot (-1 when unselected). Takes a selection snapshot so it
    /// doesn't touch _selectedIds while the API thread may be mutating it.</summary>
    private List<LegendEntry> BuildLegend(List<string> selected, NumVec2 player)
    {
        var legend = new List<LegendEntry>(_navTargets.Count + selected.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in _navTargets)
        {
            var slot = selected.IndexOf(t.Id);
            var dist = NumVec2.Distance(t.Grid, player);
            var pathDist = TryGetPathDistance(t.Id, out var pd) ? pd : -1f;
            var routeStatus = slot >= 0 ? GetRouteStatus(t.Id) : RoutePlanStatus.Unplanned;
            var status = slot >= 0 && !HasSelectedPath(t.Id) ? NavTargetStatus.NoPath : NavTargetStatus.Live;
            legend.Add(new LegendEntry(t, slot, slot >= 0, status, dist, pathDist, routeStatus, GetRouteFailure(t.Id),
                slot >= 0 ? PathColorFor(t.Id, t.Name) : ""));
            seen.Add(t.Id);
        }

        for (var i = 0; i < selected.Count; i++)
        {
            var id = selected[i];
            if (seen.Contains(id)) continue;

            var slot = Math.Min(i, MaxSelectedTargets - 1);
            if (TryResolveTargetInfo(id, _navTargets, _landmarks, _entities, _areaHash, out var info))
            {
                var target = new NavTarget(
                    id,
                    info.Label,
                    info.Grid,
                    "",
                    info.IsEntity,
                    TileCount: info.TileCount,
                    GoalSearchRadius: info.GoalSearchRadius,
                    RouteAnchors: info.RouteAnchors);
                var status = HasSelectedPath(id) ? info.Status : NavTargetStatus.NoPath;
                var pathDist = TryGetPathDistance(id, out var pd) ? pd : -1f;
                legend.Add(new LegendEntry(
                    target,
                    slot,
                    true,
                    status,
                    NumVec2.Distance(info.Grid, player),
                    pathDist,
                    GetRouteStatus(id),
                    GetRouteFailure(id),
                    PathColorFor(id, info.Label)));
            }
            else
            {
                var target = new NavTarget(id, id, player, "", id.StartsWith("e:", StringComparison.Ordinal));
                legend.Add(new LegendEntry(
                    target,
                    slot,
                    true,
                    NavTargetStatus.NoPath,
                    -1f,
                    RouteStatus: RoutePlanStatus.TargetUnavailable,
                    RouteFailureReason: "target unavailable",
                    Color: PathColorFor(id, id)));
            }
        }
        return legend;
    }

    private bool HasSelectedPath(string id)
    {
        foreach (var p in _renderPaths)
            if (p.TargetId == id && p.RouteStatus == RoutePlanStatus.Planned && p.Points.Length > 0) return true;
        return false;
    }

    private RoutePlanStatus GetRouteStatus(string id)
    {
        lock (_trackerGate)
            return _trackers.TryGetValue(id, out var tracker) ? tracker.Status : RoutePlanStatus.Unplanned;
    }

    private string GetRouteFailure(string id)
    {
        lock (_trackerGate)
            return _trackers.TryGetValue(id, out var tracker) ? tracker.FailureReason : "";
    }

    private bool TryGetPathDistance(string id, out float pathDistance)
    {
        foreach (var p in _renderPaths)
            if (p.TargetId == id)
            {
                pathDistance = p.PathDistance;
                return true;
            }
        pathDistance = -1f;
        return false;
    }

    private static float SumPathGridDistance(IReadOnlyList<(int x, int y)> points)
    {
        if (points.Count < 2) return 0f;
        float sum = 0f;
        for (var i = 1; i < points.Count; i++)
        {
            var dx = points[i].x - points[i - 1].x;
            var dy = points[i].y - points[i - 1].y;
            sum += MathF.Sqrt(dx * dx + dy * dy);
        }
        return sum;
    }

    // ── Public navigation accessors (callable from the API/HTTP thread; all _navLock-guarded). ──

    /// <summary>API: a snapshot of the selected ids with their slot (index in selection order).
    /// Safe to call concurrently with the tick loop.</summary>
    public IReadOnlyList<NavSelectionInfo> GetNavSelection()
    {
        List<string> selected;
        lock (_navLock)
        {
            selected = new List<string>(_selectedIds);
        }

        lock (_trackerGate)
        {
            var list = new List<NavSelectionInfo>(selected.Count);
            for (var i = 0; i < selected.Count; i++)
            {
                var id = selected[i];
                if (_trackers.TryGetValue(id, out var tracker))
                {
                    list.Add(new NavSelectionInfo(
                        id,
                        i,
                        tracker.Status,
                        tracker.CurrentPoints.Count,
                        tracker.ResolvedGoal,
                        tracker.FailureReason,
                        tracker.LastPlanMilliseconds));
                }
                else
                {
                    list.Add(new NavSelectionInfo(
                        id,
                        i,
                        RoutePlanStatus.Unplanned,
                        0,
                        null,
                        "",
                        0));
                }
            }
            return list;
        }
    }

    /// <summary>API: toggle a nav target by id — add if absent (respecting the cap), remove if present.
    /// Shares the exact locked core the in-game toggle uses; only edits _selectedIds (trackers are
    /// reconciled on the tick thread). Safe to call concurrently with the tick loop.</summary>
    public void ToggleNavTarget(string id) => ToggleSelectionCore(id);

    /// <summary>API: clear the whole nav selection. Safe to call concurrently with the tick loop.</summary>
    public void ClearNavSelection() => ClearPathTargets();

    /// <summary>API (/api/atlas): a JSON-ready snapshot of the atlas map-data we can read — the full
    /// map-archetype catalog and the set of map types present in the current atlas region. Inspection /
    /// validation only (no spatial graph yet — see resources/atlas-research-notes.md). The reader scans
    /// + caches, so the first call after entering the atlas may take a moment; called on the API thread.</summary>
    private object AtlasJson()
    {
        // Anchor the scan to the live game-heap slab (the catalog shares the arena with AreaInstance).
        var d = _atlas.Read(_lastAreaInstance);
        // Live node graph (atlas nodes are UiElements) — summary + the locally-visible highlight set.
        List<Poe2Atlas.AtlasNodeLive> nodes;
        lock (_atlasNodesCacheLock)
            nodes = _atlasNodesCache.Count > 0
                ? new List<Poe2Atlas.AtlasNodeLive>(_atlasNodesCache)
                : _inGameStateForApi != 0
                    ? _atlas.ReadNodes(_inGameStateForApi, AtlasNodeReadMode.Light)
                    : new List<Poe2Atlas.AtlasNodeLive>();
        var vis = nodes.Where(n => n.Visible).ToList();
        return new
        {
            located = d.Located,
            note = d.Note,
            catalogAddr = $"0x{d.CatalogAddr:X}",
            catalogCount = d.CatalogCount,
            regionCount = d.Region.Count,
            catalog = d.Catalog.Select(m => new { id = m.Id, code = m.Code, name = m.Name, kind = m.Kind, parsedObj = $"0x{m.ParsedObj:X}" }),
            region = d.Region.Select(r => new { code = r.Code, name = r.Name, kind = r.Kind }),
            atlasCatalog = AtlasCatalog.Shared.Maps.Select(m => new { code = m.Code, name = m.Name, type = m.Type, tags = m.Tags, group = m.Group }),
            biomes = AtlasCatalog.Shared.Biomes.Select(b => new { id = b.Id, name = b.Name, color = b.Color, show = b.Show }),
            contentCatalog = AtlasCatalog.Shared.Content.Select(c => new { key = c.Key, label = c.Label, abbrev = c.Abbrev, isFlag = c.IsFlag, description = c.Description }),
            mapContentCatalog = AtlasCatalog.Shared.MapContents.Select(c => new { name = c.Name, icon = c.IconBasename, description = c.Description }),
            routeGroups = _settings.AtlasRouteGroups,
            islandRumours = _atlasIslandManifestsPublish.Select(manifest => new
            {
                chunkX = manifest.ChunkX,
                chunkY = manifest.ChunkY,
                total = manifest.TotalIslands,
                priority = _atlasIslandPriorityChunks?.Contains((manifest.ChunkX, manifest.ChunkY)) == true,
                hasMoor = manifest.HasMoorOfFallenSkies,
                rows = manifest.Rows.Select(row => new
                {
                    rumour = row.Definition.Rumour,
                    destination = row.Definition.Destination,
                    kind = row.Definition.Kind,
                    summary = row.Definition.Summary,
                    tier = row.Definition.Tier,
                    tierColor = row.Definition.TierColor,
                    color = row.Definition.Color,
                    count = row.Count,
                    prep = row.Definition.Preparation.Investment,
                    tablets = row.Definition.Preparation.Tablets,
                    waystone = row.Definition.Preparation.Waystone,
                    isMoor = row.Definition.IsMoorPriority,
                }),
            }),
            nodes = new
            {
                total = nodes.Count,
                visible = vis.Count,
                hasContent = nodes.Count(n => n.HasContent),
                unvisited = nodes.Count(n => !n.Visited),
                unlocked = nodes.Count(n => n.Unlocked),
                biomes = nodes.GroupBy(n => (int)n.Biome).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            },
            // Every distinct content tag currently on the atlas (+ count), for the dashboard's filter /
            // highlight-rule pickers. These are the readable content/mechanic names (Powerful Map Boss,
            // Breach, Delirium, …) resolved from each node's EndgameMapAtlas row.
            allTags = nodes.SelectMany(n => n.Tags).GroupBy(t => t).OrderByDescending(g => g.Count())
                .Select(g => new { tag = g.Key, count = g.Count() }),
            // Distinct MAP NAMES (Sun Temple, Precursor Tower, Vaal City, …) — the separate "Map" filter
            // group, so towers/temples/specific maps are highlightable independently of rolled content.
            allMaps = nodes.Where(n => !string.IsNullOrEmpty(n.MapName)).GroupBy(n => n.MapName)
                .OrderBy(g => g.Key).Select(g => new { tag = g.Key, count = g.Count() }),
            // The currently active rules (persisted): tracked tags (rings + route targets) + arrow tags (off-screen
            // direction). Match against BOTH content tags and map names.
            highlightTags = _settings.AtlasHighlightTags,
            arrowTags = _settings.AtlasArrowTags,
            // The individual live nodes for the dashboard's grid. On-screen first, then content/unvisited.
            nodeList = nodes
                .OrderByDescending(n => n.Visible).ThenByDescending(n => n.HasContent).ThenByDescending(n => !n.Visited)
                .Take(2000)
                .Select(n => new
                {
                    el = ((long)n.Element).ToString(), // unique stable key (element address) for selection
                    id = n.Id, biome = (int)n.Biome, type = n.IconType, hasContent = n.HasContent,
                    unlocked = n.Unlocked, visited = n.Visited, completed = n.Completed, accessible = n.AccessibleNow,
                    visible = n.Visible, contentCount = n.ContentCount,
                    x = (int)n.X, y = (int)n.Y, sx = (int)n.ScreenCenter.X, sy = (int)n.ScreenCenter.Y,
                    code = n.MapCode, map = n.MapName, tags = n.Tags, badges = n.Badges,
                }),
        };
    }

    /// <summary>Read the live atlas nodes and update the F10 route. Cheap when the atlas is closed (ReadNodes
    /// returns empty via its visibility gate). When open, tracks the live zoom (for projection) and rebuilds
    /// the START/END markers + route path. Rides over transient empty reads so the route doesn't flicker.</summary>
    /// <summary>Signature for highlight-rule / tag-catalog work only. Node relPos must be re-read every tick
    /// (pan rewrites +0x118 live) — never use view position to skip mark/route rebuild.</summary>
    private long ComputeAtlasContentSig(int nodeCount)
    {
        int selCnt; lock (_atlasLock) selCnt = _atlasSel.Count;
        unchecked
        {
            long h = nodeCount;
            h = (h * 31) ^ (_atlas.AllTagsResolved ? 1 : 0);
            if (_settings.AtlasHighlightTags is { Count: > 0 } highlightTags)
            {
                foreach (var tag in highlightTags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
                {
                    var key = tag ?? "";
                    h = (h * 31) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(key);
                    if (_settings.AtlasHighlightColors.TryGetValue(key, out var color))
                        h = (h * 31) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(color ?? "");
                }
            }
            if (_settings.AtlasArrowTags is { Count: > 0 } arrowTags)
            {
                foreach (var tag in arrowTags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
                    h = (h * 31) ^ StringComparer.OrdinalIgnoreCase.GetHashCode("arrow:" + (tag ?? ""));
            }
            h = (h * 31) ^ selCnt;
            h = (h * 31) ^ (_settings.AtlasShowOnScreenNodes ? 1 : 0);
            h = (h * 31) ^ (_settings.AtlasShowNames ? 1 : 0);
            h = (h * 31) ^ (_settings.AtlasRevealFog ? 1 : 0);
            h = (h * 31) ^ (_settings.AtlasOffScreenArrows ? 1 : 0);
            h = (h * 31) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(_settings.AtlasSearchQuery ?? "");
            h = (h * 31) ^ (_settings.AtlasHideCompletedMaps ? 1 : 0);
            h = (h * 31) ^ (_settings.AtlasHideNotAccessibleMaps ? 1 : 0);
            h = (h * 31) ^ (_settings.AtlasHideAvailableMaps ? 1 : 0);
            h = (h * 31) ^ (_settings.AtlasRouteGroups.Sum(g => (g.DrawPaths ? 1 : 0) + g.Entries.Count(e => e.DrawPath)));
            return h;
        }
    }

    /// <summary>Atlas UI closed — hide overlay, free node snapshot, reset route state.</summary>
    private int _atlasTagsVersion;

    private void CloseAtlasSession()
    {
        _atlasOpen = false;
        _builtAtlasOnce = false;
        _atlasFocusStatus = "";
        _lastAtlasContentSig = 0;
        _atlas.ClearSession();
        lock (_atlasNodesCacheLock) _atlasNodesCache = new();
        _atlasMarks.Clear();
        _atlasMarksPublish = Array.Empty<AtlasMark>();
        _atlasRoutePublish = Array.Empty<NumVec2>();
        _atlasRoutesPublish = Array.Empty<AtlasRouteLine>();
        _atlasRouteHopsCache = new();
        _atlasFogShipsPublish = Array.Empty<AtlasFogShip>();
        _atlasLeylinePublish = Array.Empty<AtlasLeylineSeg>();
        ResetAtlasIslandRumours();
        _atlasRitualPredPublish = Array.Empty<AtlasRitualPredictionMark>();
        _atlasRitualPlannerPublish = Array.Empty<AtlasRitualPlannerRow>();
        _atlasRitualNodeCentersPublish = new Dictionary<(int X, int Y), NumVec2>();
        _atlasRitualLineActive = false;
        _atlasRitualLineLength = 0;
        _atlasRitualCommittedMaps = 0;
        _atlasRitualPlannerTotalChains = 0;
        _atlasRitualPlannerCapped = false;
        _atlasRitualDiagnostic = "atlas closed";
        _atlasRitualSpecialCache.Clear();
        _atlasRitualPlanCache = null;
        _atlasRitualPlanSignature = null;
        if (_atlasTagCatalog.Count > 0) _atlasTagCatalog = new();
        _atlasRoute = new();
        _atlasStartPt = null;
        _atlasEndPt = null;
        _atlasCurrentPt = null;
        _atlasStartGrid = null;
        _atlasGoalGrid = null;
        _loggedRoute = null;
        _lastAtlasDiagLog = null;
        _atlasPanelOpenSince = DateTime.MinValue;
    }

    private void UpdateAtlas(nint inGameState)
    {
        if (!_atlas.IsAtlasOpen(inGameState))
        {
            _atlasPanelOpenSince = DateTime.MinValue;
            if (_settings.ShowPerfStats)
            {
                var d = _atlas.GetAtlasPanelDiag(inGameState);
                if (!d.NodeListResolved)
                    LogAtlasDiagOnce("atlas closed — UiRootStruct node-list fingerprint not found (open Endgame Atlas map)");
                else if (!d.NodeListOpen)
                    LogAtlasDiagOnce($"atlas closed — node list 0x{d.NodeList:X} not hierarchically visible");
            }
            if (_atlasOpen || _atlasMarksPublish.Count > 0) CloseAtlasSession();
            return;
        }

        if (_atlasOpen && !_atlas.IsCanvasLive())
        {
            CloseAtlasSession();
            return;
        }

        if (_atlasPanelOpenSince == DateTime.MinValue)
        {
            _atlasPanelOpenSince = DateTime.UtcNow;
            _atlas.NotifyPanelOpened(inGameState);
        }

        var readMode = _builtAtlasOnce && _atlas.AllTagsResolved
            ? AtlasNodeReadMode.Positions
            : AtlasNodeReadMode.Full;
        var nodes = _atlas.ReadNodes(inGameState, readMode, OverlayWidth, OverlayHeight);
        var tagsChanged = _atlasTagsVersion != _atlas.TagsVersion;
        _atlasTagsVersion = _atlas.TagsVersion;
        if (nodes.Count == 0)
        {
            var panelOpen = _atlas.IsAtlasOpen(inGameState);
            var detecting = panelOpen && (DateTime.UtcNow - _atlasPanelOpenSince).TotalSeconds < 20;
            var transient = panelOpen && (DateTime.UtcNow - _atlasGoodAt).TotalSeconds < 0.4;
            if (_settings.ShowPerfStats && panelOpen && !detecting && !transient)
            {
                var d = _atlas.GetAtlasPanelDiag(inGameState);
                var why = _atlas.LastDetectFailure ?? "unknown";
                LogAtlasDiagOnce(
                    $"ReadNodes returned 0 while panel open (nodeList=0x{d.NodeList:X} manager=0x{d.UiManager:X} detectAttempts={_atlas.AtlasNodeDetectRetry}) — {why}");
            }
            if (detecting || (_atlasOpen && transient)) return;
            if (_atlasOpen || _atlasMarksPublish.Count > 0) CloseAtlasSession();
            return;
        }
        _atlasGoodAt = DateTime.UtcNow;
        _atlasOpen = true;
        lock (_atlasNodesCacheLock)
        {
            if (readMode == AtlasNodeReadMode.Full || tagsChanged)
                _atlasNodesCache = new List<Poe2Atlas.AtlasNodeLive>(nodes);
            else if (_atlasNodesCache.Count == 0)
                _atlasNodesCache = new List<Poe2Atlas.AtlasNodeLive>(nodes);
        }

        var scales = nodes.Where(n => n.Scale > 0.01f).Select(n => n.Scale).OrderBy(s => s).ToList();
        if (scales.Count > 0) _atlasZoom = scales[scales.Count / 2];

        var contentSig = ComputeAtlasContentSig(nodes.Count);
        var catalogStale = !_builtAtlasOnce || tagsChanged || readMode == AtlasNodeReadMode.Full || contentSig != _lastAtlasContentSig;
        _lastAtlasContentSig = contentSig;
        _builtAtlasOnce = true;

        HashSet<nint> sel; lock (_atlasLock) sel = new HashSet<nint>(_atlasSel);

        if (catalogStale)
        {
            // One-time default: track + arrow every Citadel until the user edits rules. Wait until tag
            // resolution has caught up so we seed ALL citadels, not just the first batch resolved.
            if (!_settings.AtlasRulesInitialized && _atlas.AllTagsResolved)
            {
                var cit = nodes.Where(n => !string.IsNullOrEmpty(n.MapName) && n.MapName.Contains("Citadel", StringComparison.OrdinalIgnoreCase))
                               .Select(n => n.MapName).Distinct().ToList();
                if (cit.Count > 0)
                {
                    _settings.AtlasHighlightTags = new List<string>(cit);
                    _settings.AtlasArrowTags = new List<string>(cit);
                    foreach (var c in cit) _settings.AtlasHighlightColors[c] = "#e0b341"; // Citadel gold
                    _settings.AtlasRulesInitialized = true;
                    _settings.Save();
                }
            }

            var tagCounts = new Dictionary<string, (string Kind, int Count)>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in AtlasCatalog.Shared.MapContents)
            {
                if (!string.IsNullOrWhiteSpace(c.Name))
                    tagCounts[c.Name] = ("content", 0);
            }
            foreach (var n in nodes)
            {
                if (!string.IsNullOrEmpty(n.MapName))
                {
                    if (!tagCounts.TryGetValue(n.MapName, out var e)) tagCounts[n.MapName] = ("map", 1);
                    else tagCounts[n.MapName] = (e.Kind, e.Count + 1);
                }
                if (n.Tags is { Count: > 0 })
                    foreach (var t in n.Tags)
                        if (!string.IsNullOrEmpty(t))
                        {
                            if (!tagCounts.TryGetValue(t, out var e)) tagCounts[t] = ("tag", 1);
                            else tagCounts[t] = (e.Kind, e.Count + 1);
                        }
            }
            _atlasTagCatalog = tagCounts
                .Select(kv => new AtlasTagCatalogEntry(kv.Key, kv.Value.Kind, kv.Value.Count))
                .OrderByDescending(e => e.Count).ThenBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // A node matches a rule set if its map name or one of its content tags is in the set; returns the
        // matched tag (drives label + colour). Track set ⇒ route + ring; Arrow set ⇒ off-screen edge arrow.
        var search = AtlasSearch.Parse(_settings.AtlasSearchQuery, _settings.AtlasLanguage);
        var routeTargets = BuildAtlasRouteTargets(nodes, search);
        var routeTargetElements = routeTargets.Select(t => t.Node.Element).ToHashSet();
        Dictionary<nint, int> routeHopsByElement;
        if (_atlasRouteCadence.IsDue(8) || _atlasRouteHopsCache.Count == 0)
        {
            var geometry = BuildAtlasRoutes(nodes, routeTargets);
            _atlasRouteHopsCache = geometry.HopsByElement;
            _atlasRoutesPublish = geometry.Lines;
            routeHopsByElement = _atlasRouteHopsCache;
        }
        else
        {
            routeHopsByElement = _atlasRouteHopsCache;
        }

        var needContentChips = _settings.AtlasShowContentTokens || _settings.AtlasShowContentIcons
            || _settings.AtlasShowContentBadges || _settings.AtlasShowContentCount;

        if (_atlasMarks.Capacity < nodes.Count) _atlasMarks.Capacity = nodes.Count;
        _atlasMarks.Clear();
        foreach (var n in nodes)
        {
            var selected = sel.Contains(n.Element);
            var searchMatch = search.Matches(n.MapName, n.MapCode, n.Tags, n.Badges);
            var isRouteTarget = routeTargetElements.Contains(n.Element);
            var isTracked = selected || isRouteTarget;
            if (_settings.AtlasHideCompletedMaps && n.Completed && !isRouteTarget) continue;
            if (_settings.AtlasHideNotAccessibleMaps && !n.AccessibleNow && !n.Completed && !isRouteTarget) continue;
            var dimmed = !search.IsEmpty && !searchMatch && !isRouteTarget && !selected;
            var mapName = string.IsNullOrEmpty(n.MapName) ? null : n.MapName;
            if (!string.IsNullOrEmpty(n.MapCode))
                mapName = AtlasCatalog.Shared.LocalizedMapName(n.MapCode, _settings.AtlasLanguage);
            var tier = AtlasEndgameCatalog.Classify(n.MapName, n.Tags);
            var center = n.ScreenCenter;
            var biome = AtlasCatalog.Shared.Biome((byte)n.Biome);
            string? highlight = null;
            string? color = null;
            if (searchMatch && !search.IsEmpty)
            {
                highlight = mapName ?? "Match";
                color = "#3BDBFF";
            }
            else if (isRouteTarget)
            {
                var rt = routeTargets.FirstOrDefault(t => t.Node.Element == n.Element);
                if (!string.IsNullOrEmpty(rt.Label))
                {
                    highlight = rt.Label;
                    color = rt.Color;
                }
            }
            AtlasContentChip[]? flagChips = null;
            AtlasContentChip[]? contentChips = null;
            string[]? contentNames = null;
            if (needContentChips && n.Tags is { Count: > 0 })
            {
                // What has an icon needs no text badge as well.
                var badgeTags = _settings.AtlasShowContentIcons
                    ? n.Tags.Where(t => !AtlasContentIcons.TryGetPath(AtlasCatalog.Shared.ContentIconBasename(t), out _))
                    : n.Tags;
                AtlasCatalog.Shared.CategorizeContentTags(badgeTags, out var flagInfos, out var contentInfos);
                if (flagInfos.Count > 0) flagChips = flagInfos.Select(AtlasContentChip.FromInfo).ToArray();
                if (contentInfos.Count > 0) contentChips = contentInfos.Select(AtlasContentChip.FromInfo).ToArray();
                contentNames = n.Tags.ToArray();
            }
            routeHopsByElement.TryGetValue(n.Element, out var routeHops);
            _atlasMarks.Add(new AtlasMark(n.X, n.Y, isTracked || (searchMatch && !search.IsEmpty), n.HasContent, n.Visited, n.Unlocked, n.Visible,
                n.Biome, n.IconType, center.X, center.Y, n.ScreenW, n.ScreenH, mapName, highlight, color, Arrow: false, tier,
                BiomeColor: _settings.AtlasShowBiomeBorders && biome.Show ? biome.Color : null,
                BiomeAlpha: biome.Alpha,
                LabelBg: null,
                LabelFg: null,
                Badges: n.Badges,
                ContentCount: n.ContentCount,
                Completed: n.Completed,
                FlagChips: flagChips,
                ContentChips: contentChips,
                ContentNames: contentNames,
                RouteHops: routeHops,
                Dimmed: dimmed));
        }

        UpdateAtlasUncharted(nodes);
        UpdateAtlasRitualLine(nodes);

        BuildAtlasRoute(nodes, routeTargets);
        _atlasMarksPublish = _atlasMarks.Count > 0 ? _atlasMarks.ToArray() : Array.Empty<AtlasMark>();
        _atlasRoutePublish = _atlasRoute.Count > 0 ? _atlasRoute.ToArray() : Array.Empty<NumVec2>();
    }

    private void LogAtlasDiagOnce(string message)
    {
        if (!_settings.ShowPerfStats || _lastAtlasDiagLog == message) return;
        _lastAtlasDiagLog = message;
        Console.WriteLine($"\n[atlas] {message}");
    }

    private void LogAtlasFilterOnce(string message)
    {
        if (_lastAtlasFilterLog == message) return;
        _lastAtlasFilterLog = message;
        Console.WriteLine($"\n[atlas] {message}");
    }

    private readonly record struct AtlasRouteTarget(Poe2Atlas.AtlasNodeLive Node, string Label, string Color, int MaxHops, float LineThickness = 1f);

    private readonly record struct AtlasRouteGeometry(Dictionary<nint, int> HopsByElement, IReadOnlyList<AtlasRouteLine> Lines);

    private AtlasRouteGeometry BuildAtlasRoutes(
        IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes,
        IReadOnlyList<AtlasRouteTarget> targets)
    {
        var hopsMap = new Dictionary<nint, int>();
        if (targets.Count == 0) return new AtlasRouteGeometry(hopsMap, Array.Empty<AtlasRouteLine>());

        var gridToScreen = new Dictionary<(int, int), NumVec2>(nodes.Count);
        var accessible = new List<(int, int)>();
        var noPass = new HashSet<(int, int)>();
        foreach (var n in nodes)
        {
            var c = n.ScreenCenter;
            if (float.IsFinite(c.X) && float.IsFinite(c.Y))
                gridToScreen[n.Grid] = new NumVec2(c.X, c.Y);
            if (n.AccessibleNow) accessible.Add(n.Grid);
            if (string.Equals(n.MapCode, "MapUniqueReactor_04", StringComparison.OrdinalIgnoreCase))
                noPass.Add(n.Grid);
        }

        var lines = new List<AtlasRouteLine>();
        var drawLines = true; // Simple Atlas always draws search routes
        var phase = 0;
        var paths = _atlas.FindPathsFromAccessible(accessible, targets.Select(target => target.Node.Grid), noPass);
        foreach (var t in targets)
        {
            if (!paths.TryGetValue(t.Node.Grid, out var path) || path.Count < 2) continue;
            var hops = path.Count - 1;
            if (t.MaxHops > 0 && hops > t.MaxHops) continue;
            hopsMap[t.Node.Element] = hops;
            if (!drawLines) continue;
            var thickness = t.LineThickness > 0 ? t.LineThickness : _settings.AtlasRouteLineThickness;
            lines.AddRange(AtlasRoutePolylineBuilder.BuildSegments(path, gridToScreen, t.Label, t.Color, hops,
                thickness, phase++));
        }

        var routeLines = lines.Count > 0 ? lines.Take(256).ToArray() : Array.Empty<AtlasRouteLine>();
        return new AtlasRouteGeometry(hopsMap, routeLines);
    }

    private List<AtlasRouteTarget> BuildAtlasRouteTargets(
        IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes,
        AtlasSearch.Query search)
    {
        var targets = new List<AtlasRouteTarget>();

        // Search category (always when query active).
        if (!search.IsEmpty)
        {
            foreach (var n in nodes)
            {
                if (n.Completed) continue;
                if (!search.Matches(n.MapName, n.MapCode, n.Tags, n.Badges)) continue;
                var label = !string.IsNullOrEmpty(n.MapName) ? n.MapName
                    : !string.IsNullOrEmpty(n.MapCode) ? AtlasCatalog.Shared.MapName(n.MapCode)
                    : "Search match";
                targets.Add(new AtlasRouteTarget(
                    n,
                    label,
                    _settings.AtlasSearchRouteColor,
                    0,
                    _settings.AtlasRouteLineThickness));
                if (targets.Count >= 80) break;
            }
        }

        foreach (var group in _settings.AtlasRouteGroups)
        {
            if (!group.DrawPaths) continue;
            if (string.Equals(group.BuiltInKey, "search", StringComparison.OrdinalIgnoreCase))
                continue; // handled above

            var maxHops = group.MaxHops > 0 ? group.MaxHops : 100;
            var thickness = group.LineThickness > 0 ? group.LineThickness : _settings.AtlasRouteLineThickness;
            var color = string.IsNullOrWhiteSpace(group.Color) ? "#58A6FF" : group.Color;

            if (string.Equals(group.ContentRule, "corrupted_nexus", StringComparison.OrdinalIgnoreCase)
                || string.Equals(group.BuiltInKey, "corrupted_nexus", StringComparison.OrdinalIgnoreCase))
            {
                if (!group.Entries.Any(entry => entry.DrawPath))
                    continue;
                foreach (var n in nodes)
                {
                    if (n.Completed
                        || !AtlasCategoryTargetAllowed(search, n.MapName, n.MapCode, n.Tags, n.Badges)
                        || !Atlas2Defaults.IsCorruptedNexus(n))
                        continue;
                    targets.Add(new AtlasRouteTarget(n, "Corrupted Nexus", color, maxHops, thickness));
                    if (targets.Count >= 512) break;
                }
                continue;
            }

            if (string.Equals(group.ContentRule, "grand_mirror", StringComparison.OrdinalIgnoreCase)
                || string.Equals(group.BuiltInKey, "grand_mirror", StringComparison.OrdinalIgnoreCase))
            {
                if (!group.Entries.Any(entry => entry.DrawPath))
                    continue;
                foreach (var n in nodes)
                {
                    if (n.Completed
                        || !AtlasCategoryTargetAllowed(search, n.MapName, n.MapCode, n.Tags, n.Badges)
                        || !Atlas2Defaults.IsGrandMirror(n))
                        continue;
                    targets.Add(new AtlasRouteTarget(n, "Grand Mirror", color, maxHops, thickness));
                    if (targets.Count >= 512) break;
                }
                continue;
            }

            foreach (var entry in group.Entries.Where(e => e.DrawPath))
            {
                var match = string.IsNullOrWhiteSpace(entry.Match) ? $"name:{entry.Name}" : entry.Match;
                var entryColor = string.IsNullOrWhiteSpace(entry.Color) ? color : entry.Color;
                var hops = entry.MaxHops > 0 ? entry.MaxHops : maxHops;
                foreach (var n in nodes)
                {
                    if (n.Completed) continue;
                    if (!AtlasCategoryTargetAllowed(search, n.MapName, n.MapCode, n.Tags, n.Badges))
                        continue;
                    if (!AtlasRouteEntryMatches(n, match)
                        && !(match.StartsWith("name:", StringComparison.OrdinalIgnoreCase)
                             && !string.IsNullOrEmpty(n.MapName)
                             && string.Equals(n.MapName, entry.Name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var label = entry.Name.Length > 0 ? entry.Name : n.MapName;
                    targets.Add(new AtlasRouteTarget(n, label, entryColor, hops, thickness));
                    if (targets.Count >= 512) break;
                }
            }
        }

        return targets
            .GroupBy(t => t.Node.Element)
            .Select(g => g.First())
            .Take(512)
            .ToList();
    }

    internal static bool AtlasCategoryTargetAllowed(
        AtlasSearch.Query search,
        string? mapName,
        string? mapCode,
        IReadOnlyList<string>? tags,
        IReadOnlyList<string>? badges)
        => search.IsEmpty || search.Matches(mapName, mapCode, tags, badges);

    private static bool AtlasTrackedRuleMatches(
        in Poe2Atlas.AtlasNodeLive node,
        IReadOnlySet<string> trackedRules,
        out string matched)
    {
        matched = "";
        if (trackedRules.Count == 0) return false;

        if (!string.IsNullOrEmpty(node.MapName) && trackedRules.Contains(node.MapName))
        {
            matched = node.MapName;
            return true;
        }

        if (!string.IsNullOrEmpty(node.MapCode) && trackedRules.Contains(node.MapCode))
        {
            matched = node.MapCode;
            return true;
        }

        if (node.Tags is { Count: > 0 })
        {
            foreach (var tag in node.Tags)
            {
                if (!trackedRules.Contains(tag)) continue;
                matched = tag;
                return true;
            }
        }

        if (node.Badges is { Count: > 0 })
        {
            foreach (var badge in node.Badges)
            {
                if (!trackedRules.Contains(badge)) continue;
                matched = badge;
                return true;
            }
        }

        var map = !string.IsNullOrEmpty(node.MapCode) ? AtlasCatalog.Shared.Map(node.MapCode) : null;
        if (map.HasValue)
        {
            var info = map.Value;
            if (!string.IsNullOrEmpty(info.Type) && trackedRules.Contains(info.Type))
            {
                matched = info.Type;
                return true;
            }
            if (!string.IsNullOrEmpty(info.Group) && trackedRules.Contains(info.Group))
            {
                matched = info.Group;
                return true;
            }
            foreach (var tag in info.Tags)
            {
                if (!trackedRules.Contains(tag)) continue;
                matched = tag;
                return true;
            }
        }

        return false;
    }

    private static bool AtlasRouteEntryMatches(in Poe2Atlas.AtlasNodeLive node, string match)
    {
        var parts = match.Split(':', 2);
        var kind = parts.Length == 2 ? parts[0] : "map";
        var value = parts.Length == 2 ? parts[1] : match;
        if (value.Length == 0) return false;

        var map = !string.IsNullOrEmpty(node.MapCode) ? AtlasCatalog.Shared.Map(node.MapCode) : null;
        return kind.ToLowerInvariant() switch
        {
            "id" => string.Equals(node.MapCode, value, StringComparison.OrdinalIgnoreCase),
            "map" or "name" => !string.IsNullOrEmpty(node.MapName) && string.Equals(node.MapName, value, StringComparison.OrdinalIgnoreCase),
            "tag" => (map?.Tags.Any(t => string.Equals(t, value, StringComparison.OrdinalIgnoreCase)) ?? false)
                || (node.Tags is { Count: > 0 } && node.Tags.Any(t => t.Contains(value, StringComparison.OrdinalIgnoreCase))),
            "type" => string.Equals(map?.Type, value, StringComparison.OrdinalIgnoreCase),
            "content" => ContentLabelMatches(node, value),
            _ => !string.IsNullOrEmpty(node.MapName) && node.MapName.Contains(value, StringComparison.OrdinalIgnoreCase),
        };
    }

    private static bool NodeHasContentKey(in Poe2Atlas.AtlasNodeLive node, string contentKey)
    {
        if (string.IsNullOrWhiteSpace(contentKey)) return false;
        if (ContentLabelMatches(node, contentKey)) return true;
        if (AtlasCatalog.Shared.ContentInfoFor(contentKey) is { } ci && ContentLabelMatches(node, ci.Label))
            return true;
        return AtlasCatalog.Shared.MapContentInfoFor(contentKey) is not null
            && ContentLabelMatches(node, contentKey);
    }

    private static bool ContentLabelMatches(in Poe2Atlas.AtlasNodeLive node, string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        // Known content by its whole name: "Abyss" is not "Abyssal Depths".
        if (AtlasCatalog.Shared.MapContentInfoFor(label) is not null)
            return node.Tags is { Count: > 0 } && node.Tags.Contains(label, StringComparer.OrdinalIgnoreCase);
        if (node.Tags is { Count: > 0 })
            foreach (var t in node.Tags)
                if (t.Contains(label, StringComparison.OrdinalIgnoreCase)) return true;
        if (node.Badges is { Count: > 0 })
            foreach (var b in node.Badges)
                if (b.Contains(label, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Resolve the F10 START/END grid coords to canvas-space (relPos) points for the markers, and —
    /// when both are set — A* through the connection graph for the route polyline. All keyed by grid coord,
    /// so the markers + route survive pan/zoom and tiles going off-screen (every canvas child is in
    /// <paramref name="nodes"/>, so its relPos is available even when off-screen). Sets <see cref="_atlasStartPt"/>,
    /// <see cref="_atlasEndPt"/>, <see cref="_atlasRoute"/>. Logs once when a freshly-set END produces (or
    /// fails to produce) a path, so we can see whether the graph connected the two.</summary>
    private void BuildAtlasRoute(IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes, IReadOnlyList<AtlasRouteTarget> routeTargets)
    {
        _atlasRoute = new(); _atlasStartPt = null; _atlasEndPt = null;
        if (nodes.Count == 0) return;

        var gridToScreen = new Dictionary<(int, int), NumVec2>(nodes.Count);
        foreach (var n in nodes)
        {
            var c = n.ScreenCenter;
            if (float.IsFinite(c.X) && float.IsFinite(c.Y))
                gridToScreen[n.Grid] = new NumVec2(c.X, c.Y);
        }

        var startGrid = _atlasStartGrid;
        if (startGrid is null && _settings.AtlasUseCurrentStart)
            startGrid = _atlas.CurrentNodeGrid();
        _atlasCurrentPt = null;
        if (_atlas.CurrentMarkerCenter(OverlayWidth, OverlayHeight) is { } markerCenter)
            _atlasCurrentPt = new NumVec2(markerCenter.X, markerCenter.Y);
        else if (_atlas.CurrentNodeGrid() is { } cur && gridToScreen.TryGetValue(cur, out var cp))
            _atlasCurrentPt = cp;

        if (startGrid is { } s && gridToScreen.TryGetValue(s, out var sp)) _atlasStartPt = sp;
        if (_atlasGoalGrid is { } g && gridToScreen.TryGetValue(g, out var gp)) _atlasEndPt = gp;

        if (_atlasGoalGrid is { } goal)
        {
            List<(int X, int Y)>? path;
            if (_atlasStartGrid is { } explicitStart)
                path = _atlas.FindPath(explicitStart, goal);
            else
            {
                var noPass = nodes
                    .Where(n => string.Equals(n.MapCode, "MapUniqueReactor_04", StringComparison.OrdinalIgnoreCase))
                    .Select(n => n.Grid)
                    .ToHashSet();
                var accessible = nodes.Where(n => n.AccessibleNow).Select(n => n.Grid).ToList();
                var paths = _atlas.FindPathsFromAccessible(accessible, [goal], noPass);
                path = paths.TryGetValue(goal, out var nearestPath) ? nearestPath : null;
                if (path is { Count: > 0 })
                {
                    startGrid = path[0];
                    if (gridToScreen.TryGetValue(path[0], out var asp)) _atlasStartPt = asp;
                }
            }
            if (path != null)
            {
                var pts = new List<NumVec2>(path.Count);
                var allResolved = true;
                foreach (var p in path)
                {
                    if (gridToScreen.TryGetValue(p, out var rp)) pts.Add(rp);
                    else { allResolved = false; break; }
                }
                if (allResolved && pts.Count >= 2) _atlasRoute = pts;
            }
            // Log once per (start,goal) pair so we can see graph connectivity (or the lack of it).
            var logStart = startGrid ?? _atlasStartGrid ?? goal;
            if (_loggedRoute != (logStart, goal))
            {
                _loggedRoute = (logStart, goal);
                Console.WriteLine($"[atlas route] {logStart}→{goal}: {(path == null ? $"NO graph path (graph has {_atlas.GraphNodeCount} nodes; start in graph={_atlas.GraphHas(logStart)}, goal in graph={_atlas.GraphHas(goal)})" : $"{path.Count} hops")}");
            }
        }
        else _loggedRoute = null;
    }
    private (( int, int) s, (int, int) g)? _loggedRoute;

    /// <summary>API: set the dashboard-selected atlas nodes (by element address) to highlight in-game.
    /// Draw-only — never sends input to the game. Safe to call from the API thread.</summary>
    public void SetAtlasSelection(IReadOnlyList<long> els)
    {
        lock (_atlasLock) { _atlasSel.Clear(); foreach (var e in els) _atlasSel.Add((nint)e); }
    }

    /// <summary>API: set the active atlas highlight rules (tag + ring colour). Only nodes whose content
    /// tags or map name match one of these are drawn in-game, in the rule's colour. Persisted; applied on
    /// the next world tick. Draw-only.</summary>
    public void SetAtlasHighlight(IReadOnlyList<(string tag, string color, bool track, bool arrow)> rules)
    {
        var tags = new List<string>(); var arrows = new List<string>();
        var colors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tag, color, track, arrow) in rules)
        {
            if (string.IsNullOrWhiteSpace(tag) || !seen.Add(tag)) continue;
            if (track) tags.Add(tag);
            if (arrow) arrows.Add(tag);
            if (!string.IsNullOrWhiteSpace(color)) colors[tag] = color;
        }
        _settings.AtlasHighlightTags = tags;
        _settings.AtlasArrowTags = arrows;
        _settings.AtlasHighlightColors = colors;
        _settings.AtlasRulesInitialized = true;   // any explicit edit locks out the Citadel default-seed
        _settings.Save();
    }

    /// <summary>Open the web dashboard in the user's default browser (F12). Launches a browser only —
    /// nothing is sent to the game.</summary>
    private void OpenDashboard()
    {
        var url = $"http://localhost:{_settings.ApiPort}/";
        try
        {
            Console.WriteLine($"Opening dashboard — {url}");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { Console.Error.WriteLine($"Open dashboard failed: {ex.Message}"); }
    }

    private bool IsGameFocused()
        => OverlayNative.IsGameFocused(_gameHwnd, _process.ProcessId);

    internal static bool ShouldDrawOverlay(
        bool renderingEnabled,
        bool gameFocused,
        bool overlayFocused = false)
        => renderingEnabled && (gameFocused || overlayFocused);

    internal static bool ShouldShowOverlayWindow(
        bool inGame,
        bool gameFocused,
        bool overlayFocused)
        => inGame && (gameFocused || overlayFocused);

    private void ResolveGameClientSize(out int width, out int height)
    {
        width = OverlayWidth;
        height = OverlayHeight;
        if (width > 0 && height > 0) return;
        if (_gameHwnd == 0 || !OverlayNative.GetClientRect(_gameHwnd, out var client)) return;
        width = client.Right - client.Left;
        height = client.Bottom - client.Top;
    }

    [StructLayout(LayoutKind.Sequential)] private struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint p);

    private sealed class PerfAccumulator
    {
        private const double Alpha = 0.08;
        private long _lastStamp = Stopwatch.GetTimestamp();
        private long _lastMainReadCount;
        private long _lastMainReadBytes;
        private long _lastWorldReadCount;
        private long _lastWorldReadBytes;
        private long _lastFailedReads;
        private bool _initialized;
        private double _fps;
        private double _tickMs;
        private double _worldMs;
        private double _entitiesMs;
        private double _hpBarsMs;
        private double _drawMs;
        private double _presentMs;
        private double _nameplatesMs;
        private double _mapMs;
        private double _pathsMs;
        private double _navMenuMs;
        private double _atlasMs;
        private double _readsPerSec;
        private double _mibPerSec;
        private double _failedReadsPerSec;
        private double _mainReadsPerSec;
        private double _worldReadsPerSec;
        private double _mainMibPerSec;
        private double _worldMibPerSec;

        public void RecordRender(
            double drawMs,
            double presentMs,
            double nameplatesMs,
            double mapMs,
            double pathsMs,
            double navMenuMs,
            double atlasMs)
        {
            _drawMs = Smooth(_drawMs, drawMs);
            _presentMs = Smooth(_presentMs, presentMs);
            _nameplatesMs = Smooth(_nameplatesMs, nameplatesMs);
            _mapMs = Smooth(_mapMs, mapMs);
            _pathsMs = Smooth(_pathsMs, pathsMs);
            _navMenuMs = Smooth(_navMenuMs, navMenuMs);
            _atlasMs = Smooth(_atlasMs, atlasMs);
        }

        public PerfSnapshot RecordFrame(
            double tickMs,
            double worldMs,
            double entitiesMs,
            double hpBarsMs,
            long mainReadCount,
            long mainReadBytes,
            long worldReadCount,
            long worldReadBytes,
            long failedReads,
            int entityCount,
            int hpBarCount,
            int selectedPathCount,
            float renderFps,
            float renderMs,
            float processCpuPct,
            float workingSetMb,
            float gpuPercent,
            float gpuMemoryMb)
        {
            var now = Stopwatch.GetTimestamp();
            var seconds = Math.Max(0.001, (now - _lastStamp) / (double)Stopwatch.Frequency);

            if (!_initialized)
            {
                _lastMainReadCount = mainReadCount;
                _lastMainReadBytes = mainReadBytes;
                _lastWorldReadCount = worldReadCount;
                _lastWorldReadBytes = worldReadBytes;
                _lastFailedReads = failedReads;
                _initialized = true;
            }

            _fps = Smooth(_fps, 1.0 / seconds);
            _tickMs = Smooth(_tickMs, tickMs);
            if (worldMs > 0) _worldMs = Smooth(_worldMs, worldMs);
            if (entitiesMs > 0) _entitiesMs = Smooth(_entitiesMs, entitiesMs);
            _hpBarsMs = Smooth(_hpBarsMs, hpBarsMs);
            var mainReadsPerSec = Math.Max(0, mainReadCount - _lastMainReadCount) / seconds;
            var worldReadsPerSec = Math.Max(0, worldReadCount - _lastWorldReadCount) / seconds;
            var mainMibPerSec = Math.Max(0, mainReadBytes - _lastMainReadBytes) / seconds / (1024.0 * 1024.0);
            var worldMibPerSec = Math.Max(0, worldReadBytes - _lastWorldReadBytes) / seconds / (1024.0 * 1024.0);
            _mainReadsPerSec = Smooth(_mainReadsPerSec, mainReadsPerSec);
            _worldReadsPerSec = Smooth(_worldReadsPerSec, worldReadsPerSec);
            _mainMibPerSec = Smooth(_mainMibPerSec, mainMibPerSec);
            _worldMibPerSec = Smooth(_worldMibPerSec, worldMibPerSec);
            _readsPerSec = _mainReadsPerSec + _worldReadsPerSec;
            _mibPerSec = _mainMibPerSec + _worldMibPerSec;
            _failedReadsPerSec = Smooth(_failedReadsPerSec, Math.Max(0, failedReads - _lastFailedReads) / seconds);

            _lastStamp = now;
            _lastMainReadCount = mainReadCount;
            _lastMainReadBytes = mainReadBytes;
            _lastWorldReadCount = worldReadCount;
            _lastWorldReadBytes = worldReadBytes;
            _lastFailedReads = failedReads;

            return new PerfSnapshot(
                (float)_fps,
                (float)_tickMs,
                (float)_worldMs,
                (float)_entitiesMs,
                (float)_hpBarsMs,
                (float)_drawMs,
                (float)_presentMs,
                (float)_nameplatesMs,
                (float)_mapMs,
                (float)_pathsMs,
                (float)_navMenuMs,
                (float)_atlasMs,
                (float)_readsPerSec,
                (float)_mibPerSec,
                (float)_failedReadsPerSec,
                (float)_mainReadsPerSec,
                (float)_worldReadsPerSec,
                (float)_readsPerSec,
                (float)_mainMibPerSec,
                (float)_worldMibPerSec,
                (float)_mibPerSec,
                entityCount,
                hpBarCount,
                selectedPathCount,
                renderFps,
                renderMs,
                processCpuPct,
                workingSetMb,
                gpuPercent,
                gpuMemoryMb);
        }

        private static double Smooth(double current, double sample)
            => current <= 0 ? sample : current + (sample - current) * Alpha;
    }

    public void Dispose()
    {
        _shutdown = true;
        try { _worldThread?.Join(2000); } catch { }
        PauseLootTracker(); // keeps the map that is being played in the history
        _replanner.Dispose();
        _api.Dispose();
        _processMetrics.Dispose();
        _settingsUi?.Dispose();
        var overlay = _imguiOverlay;
        overlay?.RequestClose();
        try { _imguiThread?.Join(1000); } catch { }
        try { overlay?.Dispose(); }
        catch (Exception ex) { CrashLog.Write("ImGuiDx backend shutdown cleanup warning", ex); }
    }
}
