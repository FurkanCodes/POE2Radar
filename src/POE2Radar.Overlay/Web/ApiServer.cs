using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;

namespace POE2Radar.Overlay.Web;

/// <summary>
/// Tiny read-only HTTP API for live troubleshooting (the PoE2 stand-in for POEMCP). Serves the
/// latest <see cref="RadarState"/> published by <see cref="RadarApp"/> each world tick.
///
/// Endpoints (localhost:7777, read-only — no CORS header, so only the same-origin dashboard can read them):
///   GET /                         — the web dashboard (see <see cref="DashboardHtml"/>)
///   GET /health                   — liveness probe
///   GET /state                    — player, area, map visibility, entity counts by category
///   GET /entities                 — all entities (id, category, metadata, pos, hp, dist)
///       ?category=Monster         — filter by category (case-insensitive)
///       &amp;alive=true               — only entities with HP &gt; 0
///       &amp;radius=80                — only within N grid units of the player
///       &amp;limit=50                 — cap results (default 500)
///   GET  /api/icons               — the icon library (name + viewBox + paths) for the dashboard pickers
///   GET  /api/settings            — current radar/visual settings (+ read-only flask mirror)
///   POST /api/settings            — write whitelisted radar/visual settings only (flags + calibration);
///                                   loopback-Host-gated; never exposes flask/automation writes
///   GET  /api/nav                 — current navigation-target selection (ids + color slots)
///   POST /api/nav                 — toggle/clear a navigation target (draw-only; never sends input to
///                                   the game); loopback-Host-gated like POST /api/settings
///   GET  /api/ritual              — Ritual pricing status/settings diagnostics
///   POST /api/ritual              — write Ritual pricing/display settings; loopback-Host-gated
///   GET  /api/hidden              — user cull patterns (entities matching these are hidden everywhere)
///   POST /api/hidden              — add/remove/clear a cull pattern ({add|remove|clear}); loopback-Host-gated
///   GET  /api/watched             — user highlight rules (pattern/label/color/shape/size/enabled)
///   POST /api/watched             — add/update/remove a highlight rule; loopback-Host-gated
///   GET  /api/zone                — static zone reference: friendly name, act/level, flags, leveling notes
///   GET  /api/landmark-patterns   — user tile-path patterns surfaced as landmarks (pattern/label/enabled)
///   POST /api/landmark-patterns   — add/update/remove a landmark pattern; loopback-Host-gated
/// </summary>
public sealed class ApiServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Func<RadarState> _state;
    private readonly RadarSettings _settings;
    // Navigation selection controller, supplied by RadarApp. These only mutate the draw-only path
    // selection — they NEVER send input to the game.
    private readonly Func<IReadOnlyList<NavSelectionInfo>> _navGet;
    private readonly Action<string> _navToggle;
    private readonly Action _navClear;
    private readonly HiddenEntities _hidden;
    private readonly DisplayRules _displayRules;
    private readonly ZoneEntityOverrides _zoneOverrides;
    private readonly DisplayRuleEngine _ruleEngine;
    private readonly LandmarkStore _landmarkStore;
    private readonly Func<IReadOnlyList<string>> _tiles;
    // Atlas map-data provider (catalog + current-region map set). Read-only, computed on demand (it
    // scans memory + caches), returns a JSON-ready object. Null when atlas reading is unavailable.
    private readonly Func<object>? _atlas;
    // Atlas node selection (element addresses) to highlight in-game; draw-only, loopback-gated.
    private readonly Action<IReadOnlyList<long>>? _atlasSelect;
    // Atlas highlight rules (tag + colour + track/arrow) — only matching nodes draw in-game; loopback-gated.
    private readonly Action<IReadOnlyList<(string tag, string color, bool track, bool arrow)>>? _atlasHighlight;
    private readonly Func<object>? _ritual;
    private readonly Action<string>? _ritualApply;
    private readonly Func<object>? _runecraft;
    private readonly Action<string>? _runecraftApply;
    // Version/update info provider ({current, latest, updateAvailable, url}) for the dashboard banner.
    private readonly Func<object>? _version;
    private volatile bool _running;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public ApiServer(
        Func<RadarState> state,
        RadarSettings settings,
        Func<IReadOnlyList<NavSelectionInfo>> navGet,
        Action<string> navToggle,
        Action navClear,
        HiddenEntities hidden,
        DisplayRules displayRules,
        ZoneEntityOverrides zoneOverrides,
        DisplayRuleEngine ruleEngine,
        LandmarkStore landmarkStore,
        Func<IReadOnlyList<string>> tilesProvider,
        Func<object>? atlasProvider = null,
        Action<IReadOnlyList<long>>? atlasSelect = null,
        Action<IReadOnlyList<(string tag, string color, bool track, bool arrow)>>? atlasHighlight = null,
        Func<object>? ritualProvider = null,
        Action<string>? ritualApply = null,
        Func<object>? runecraftProvider = null,
        Action<string>? runecraftApply = null,
        Func<object>? versionProvider = null,
        int port = 7777)
    {
        _state = state;
        _atlas = atlasProvider;
        _atlasSelect = atlasSelect;
        _atlasHighlight = atlasHighlight;
        _ritual = ritualProvider;
        _ritualApply = ritualApply;
        _runecraft = runecraftProvider;
        _runecraftApply = runecraftApply;
        _version = versionProvider;
        _settings = settings;
        _navGet = navGet;
        _navToggle = navToggle;
        _navClear = navClear;
        _hidden = hidden;
        _displayRules = displayRules;
        _zoneOverrides = zoneOverrides;
        _ruleEngine = ruleEngine;
        _landmarkStore = landmarkStore;
        _tiles = tilesProvider;
        _listener.Prefixes.Add($"http://localhost:{port}/");
    }

    public void Start()
    {
        _listener.Start();
        _running = true;
        var t = new Thread(Loop) { IsBackground = true, Name = "Api" };
        t.Start();
    }

    private void Loop()
    {
        while (_running)
        {
            HttpListenerContext ctx;
            try { ctx = _listener.GetContext(); }
            catch { return; } // listener stopped
            try { Handle(ctx); }
            catch (Exception ex) { TryWrite(ctx, 500, JsonSerializer.Serialize(new { error = ex.Message }, Json)); }
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        var path = ctx.Request.Url?.AbsolutePath ?? "/";
        var q = ctx.Request.QueryString;
        var s = _state();

        switch (path)
        {
            case "/":
                WriteHtml(ctx, DashboardHtml.Page);
                break;

            case "/health":
                Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, inGame = s.InGame }, Json));
                break;

            case "/state":
            {
                var counts = s.Entities.GroupBy(e => e.Category)
                    .ToDictionary(g => g.Key.ToString(), g => g.Count());
                Write(ctx, 200, JsonSerializer.Serialize(new
                {
                    // Character name intentionally omitted (privacy).
                    s.InGame, areaCode = s.AreaCode, areaHash = s.AreaHash, areaLevel = s.AreaLevel,
                    areaName = ZoneGuide.Shared.FriendlyName(s.AreaCode),
                    areaAct = ZoneGuide.Shared.Area(s.AreaCode)?.Act ?? 0,
                    charLevel = s.CharLevel,
                    mapVisible = s.MapVisible, zoom = s.Zoom,
                    miniMapVisible = s.MiniMapVisible, miniMapRect = s.MiniMapRect,
                    miniMapW = s.MiniMapW, miniMapH = s.MiniMapH,
                    mapDiag = s.MapDiag,
                    pathTargetCount = s.PathTargetCount,
                    pathLayersEnabled = s.PathLayersEnabled,
                    cameraMatrixOk = s.CameraMatrixOk,
                    pathDiag = s.PathDiag,
                    atlasOpen = s.AtlasOpen,
                    atlasRitualLineActive = s.AtlasRitualLineActive,
                    atlasRitualChoiceCount = s.AtlasRitualChoiceCount,
                    atlasRitualCompleteLineCount = s.AtlasRitualCompleteLineCount,
                    atlasRitualDiagnostic = s.AtlasRitualDiagnostic,
                    gameFocused = s.GameFocused, overlayActive = s.OverlayActive,
                    overlayW = s.OverlayW, overlayH = s.OverlayH, gameHwnd = s.GameHwnd.ToInt64(),
                    hpPct = s.HpPct, manaPct = s.ManaPct, esPct = s.EsPct, autoFlask = s.AutoFlask, flask = s.FlaskNote,
                    player = new { x = s.Player.X, y = s.Player.Y },
                    entityCount = s.Entities.Count,
                    poiCount = s.Entities.Count(e => e.Poi),
                    landmarkCount = s.Landmarks.Count,
                    perf = s.Perf,
                    counts,
                }, Json));
                break;
            }

            case "/api/icons":
            {
                // Read-only icon library for the dashboard's icon picker previews (name + viewBox + paths).
                var icons = IconLibrary.Ordered.Select(d => new { name = d.Name, viewBox = d.ViewBox, paths = d.Paths });
                Write(ctx, 200, JsonSerializer.Serialize(icons, Json));
                break;
            }

            case "/api/sprite-sheet":
            {
                var iconsPath = Path.Combine(AppContext.BaseDirectory, "Overlay", "icons.png");
                if (!File.Exists(iconsPath)) { Write(ctx, 404, JsonSerializer.Serialize(new { error = "icons.png not found" }, Json)); break; }
                WriteBytes(ctx, 200, "image/png", File.ReadAllBytes(iconsPath));
                break;
            }

            case "/api/sprite-meta":
            {
                var iconsPath = Path.Combine(AppContext.BaseDirectory, "Overlay", "icons.png");
                int w = 0, h = 0;
                if (File.Exists(iconsPath))
                {
                    using var img = SixLabors.ImageSharp.Image.Load(iconsPath);
                    w = img.Width;
                    h = img.Height;
                }
                var shapes = SpriteCatalog.ShapeSpritesMap.ToDictionary(
                    kv => kv.Key,
                    kv => new { col = kv.Value.Col, row = kv.Value.Row },
                    StringComparer.OrdinalIgnoreCase);
                Write(ctx, 200, JsonSerializer.Serialize(new
                {
                    sheet = "/api/sprite-sheet",
                    cellSize = IconAtlas.IconSize,
                    width = w,
                    height = h,
                    shapes,
                }, Json));
                break;
            }

            case "/landmarks":
            {
                var list = s.Landmarks
                    .OrderBy(l => Dist(l.Center, s.Player))
                    .Select(l => new
                    {
                        name = l.Name, curatedName = l.CuratedName, path = l.Path, tiles = l.TileCount,
                        x = l.Center.X, y = l.Center.Y, dist = (int)Dist(l.Center, s.Player),
                    });
                Write(ctx, 200, JsonSerializer.Serialize(list, Json));
                break;
            }

            case "/entities":
            {
                var category = q["category"];
                var aliveOnly = string.Equals(q["alive"], "true", StringComparison.OrdinalIgnoreCase);
                _ = float.TryParse(q["radius"], out var radius);
                _ = int.TryParse(q["limit"], out var limit);
                if (limit <= 0) limit = 500;

                IEnumerable<Poe2Live.EntityDot> q2 = s.Entities;
                if (!string.IsNullOrEmpty(category))
                    q2 = q2.Where(e => string.Equals(e.Category.ToString(), category, StringComparison.OrdinalIgnoreCase));
                if (aliveOnly) q2 = q2.Where(e => e.HpCur > 0);
                if (radius > 0) q2 = q2.Where(e => Dist(e.Grid, s.Player) <= radius);

                var list = q2
                    .OrderBy(e => Dist(e.Grid, s.Player))
                    .Take(limit)
                    .Select(e => new
                    {
                        id = e.Id, addr = $"0x{e.Address:X}", category = e.Category.ToString(), metadata = e.Metadata,
                        name = EntityNameResolver.Shared.ResolveOrShorten(e.Metadata),
                        poi = e.Poi, gameIcon = e.GameIcon, iconComplete = e.IconComplete, opened = e.Opened, reaction = e.Reaction, friendly = e.IsFriendly, rarity = e.Rarity.ToString(),
                        itemArt = e.ItemArt, itemName = e.ItemName, itemIdentified = e.ItemIdentified,
                        x = e.Grid.X, y = e.Grid.Y, hpCur = e.HpCur, hpMax = e.HpMax,
                        alive = e.HpMax <= 0 || e.HpCur > 0,
                        dist = (int)Dist(e.Grid, s.Player),
                    });
                Write(ctx, 200, JsonSerializer.Serialize(list, Json));
                break;
            }

            case "/api/settings":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(ReadSettings(), Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    // CSRF / DNS-rebinding guard: only honor writes whose Host header is the loopback
                    // name we bind to. A page on another origin that rebinds DNS to 127.0.0.1 still
                    // sends its own hostname in Host, so this rejects drive-by writes. (Reads are
                    // already unreadable cross-origin since we emit no Access-Control-Allow-Origin.)
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    var applied = ApplySettings(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, applied, settings = ReadSettings() }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/nav":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(new { selected = NavSelection() }, Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    // Same CSRF / DNS-rebinding guard as POST /api/settings: only honor writes whose
                    // Host header is our loopback name. (This is draw-only selection — it never sends
                    // input to the game — but we still gate it so a cross-origin page can't drive it.)
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    ApplyNav(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, selected = NavSelection() }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/ritual":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(_ritual?.Invoke() ?? new { enabled = false, note = "ritual reader unavailable" }, Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    _ritualApply?.Invoke(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, ritual = _ritual?.Invoke() }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/runecraft":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(_runecraft?.Invoke() ?? new { enabled = false, note = "runecraft reader unavailable" }, Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    _runecraftApply?.Invoke(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, runecraft = _runecraft?.Invoke() }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/hidden":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(new { patterns = _hidden.All }, Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    // Same CSRF / DNS-rebinding guard as the other writes: loopback Host only.
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    ApplyHidden(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, patterns = _hidden.All }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/zone":
            {
                // Static zone reference for the current area: friendly name, act/level, flags, and
                // optional leveling notes (zone-specific, else act fallback). Read-only.
                var area = ZoneGuide.Shared.Area(s.AreaCode);
                var notes = ZoneGuide.Shared.Notes(s.AreaCode);
                Write(ctx, 200, JsonSerializer.Serialize(new
                {
                    code = s.AreaCode,
                    name = ZoneGuide.Shared.FriendlyName(s.AreaCode),
                    act = area?.Act ?? 0,
                    level = area?.Level ?? s.AreaLevel,
                    waypoint = area?.Waypoint ?? false,
                    town = area?.Town ?? false,
                    title = notes?.Title ?? "",
                    notes = notes?.Notes ?? "",
                }, Json));
                break;
            }

            case "/api/tiles":
                // Distinct terrain-tile paths in the current area — the add-rule picker browses these
                // so a Tile rule can target any tile. Read-only.
                Write(ctx, 200, JsonSerializer.Serialize(new { tiles = _tiles() }, Json));
                break;

            case "/api/version":
                // This build's version + latest known on GitHub + download URL (for the update banner).
                Write(ctx, 200, JsonSerializer.Serialize(_version?.Invoke() ?? new { current = "?", latest = (string?)null, updateAvailable = false, url = "" }, Json));
                break;

            case "/api/atlas":
                // Inspection view of the atlas map-data we can read (catalog + current-region map set).
                // Read-only; the provider scans + caches, so the first call after entering the atlas
                // may take a moment. Returns {located:false,...} when the catalog can't be found.
                Write(ctx, 200, JsonSerializer.Serialize(_atlas?.Invoke() ?? new { located = false, note = "atlas reader unavailable" }, Json));
                break;

            case "/api/atlas-select":
            {
                // Set which atlas nodes (by element address) to highlight in-game. Draw-only; loopback-gated.
                if (ctx.Request.HttpMethod != "POST") { Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json)); break; }
                if (!IsLoopbackHost(ctx.Request)) { Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json)); break; }
                var els = new List<long>();
                try
                {
                    using var doc = JsonDocument.Parse(ReadBody(ctx));
                    if (doc.RootElement.TryGetProperty("els", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        foreach (var e in arr.EnumerateArray())
                            if (e.ValueKind == JsonValueKind.String && long.TryParse(e.GetString(), out var v)) els.Add(v);
                            else if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n)) els.Add(n);
                }
                catch (JsonException) { }
                _atlasSelect?.Invoke(els);
                Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, count = els.Count }, Json));
                break;
            }

            case "/api/atlas-highlight":
            {
                // Set the active atlas highlight rules (content tags). Only matching nodes draw in-game.
                if (ctx.Request.HttpMethod != "POST") { Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json)); break; }
                if (!IsLoopbackHost(ctx.Request)) { Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json)); break; }
                var rules = new List<(string tag, string color, bool track, bool arrow)>();
                try
                {
                    using var doc = JsonDocument.Parse(ReadBody(ctx));
                    // "rules":[{ "tag":"…", "color":"#RRGGBB", "track":true, "arrow":false }].
                    if (doc.RootElement.TryGetProperty("rules", out var rs) && rs.ValueKind == JsonValueKind.Array)
                        foreach (var r in rs.EnumerateArray())
                        {
                            var tg = r.TryGetProperty("tag", out var tv) ? tv.GetString() : null;
                            var col = r.TryGetProperty("color", out var cv) ? cv.GetString() : null;
                            var track = !r.TryGetProperty("track", out var tk) || tk.ValueKind != JsonValueKind.False; // default true
                            var arrow = r.TryGetProperty("arrow", out var aw) && aw.ValueKind == JsonValueKind.True;
                            if (!string.IsNullOrEmpty(tg)) rules.Add((tg!, col ?? "", track, arrow));
                        }
                    else if (doc.RootElement.TryGetProperty("tags", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        foreach (var t in arr.EnumerateArray())
                            if (t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } tg) rules.Add((tg, "", true, false));
                }
                catch (JsonException) { }
                _atlasHighlight?.Invoke(rules);
                Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, count = rules.Count }, Json));
                break;
            }

            case "/api/landmarks":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    // ?export=1 → the effective merged table as a clean JSON (for download / submission).
                    if (ctx.Request.QueryString["export"] != null)
                        Write(ctx, 200, _landmarkStore.ExportJson());
                    else
                        Write(ctx, 200, JsonSerializer.Serialize(new { entries = _landmarkStore.All() }, Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    ApplyLandmarks(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, entries = _landmarkStore.All() }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/database":
                Write(ctx, 200, JsonSerializer.Serialize(LoadEntityDatabase(), Json));
                break;

            case "/api/display-rules":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(new { rules = _displayRules.All }, Json));
                }
                else if (ctx.Request.HttpMethod == "POST")
                {
                    if (!IsLoopbackHost(ctx.Request))
                    {
                        Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                        break;
                    }
                    ApplyDisplayRules(ReadBody(ctx));
                    Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, rules = _displayRules.All }, Json));
                }
                else
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                }
                break;
            }

            case "/api/zone-types":
            {
                if (ctx.Request.HttpMethod == "GET")
                {
                    Write(ctx, 200, JsonSerializer.Serialize(BuildZoneTypes(s), Json));
                    break;
                }
                if (ctx.Request.HttpMethod != "POST")
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                    break;
                }
                if (!IsLoopbackHost(ctx.Request))
                {
                    Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                    break;
                }
                ApplyZoneTypeToggle(s, ReadBody(ctx));
                Write(ctx, 200, JsonSerializer.Serialize(BuildZoneTypes(s), Json));
                break;
            }

            case "/api/zone-types/tier":
            {
                if (ctx.Request.HttpMethod != "POST")
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                    break;
                }
                if (!IsLoopbackHost(ctx.Request))
                {
                    Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                    break;
                }
                ApplyZoneTierToggle(ReadBody(ctx));
                Write(ctx, 200, JsonSerializer.Serialize(new { ok = true, rules = _displayRules.All }, Json));
                break;
            }

            case "/api/zone-types/promote":
            {
                if (ctx.Request.HttpMethod != "POST")
                {
                    Write(ctx, 405, JsonSerializer.Serialize(new { error = "method not allowed" }, Json));
                    break;
                }
                if (!IsLoopbackHost(ctx.Request))
                {
                    Write(ctx, 403, JsonSerializer.Serialize(new { error = "forbidden host" }, Json));
                    break;
                }
                var promoted = ApplyZoneTypePromote(s, ReadBody(ctx));
                if (promoted is null)
                {
                    Write(ctx, 400, JsonSerializer.Serialize(new { error = "unknown token or no sample entity" }, Json));
                    break;
                }
                Write(ctx, 200, JsonSerializer.Serialize(promoted, Json));
                break;
            }

            default:
                Write(ctx, 404, JsonSerializer.Serialize(new { error = "not found", path }, Json));
                break;
        }
    }

    /// <summary>
    /// The settings the dashboard may read AND write. Covers radar/visual options plus auto-flask
    /// tuning (thresholds, cooldowns, keys). All writes are loopback-Host-gated (see Handle), so a
    /// cross-origin site can't reach them. The API port is read-only here (changing it needs a
    /// restart). This object also doubles as the GET payload.
    /// </summary>
    private object ReadSettings() => new
    {
        showPath = _settings.ShowPath,
        showPathWorld = _settings.ShowPathWorld,
        showGroundWaypoints = _settings.ShowGroundWaypoints,
        showPathMap = _settings.ShowPathMap,
        showPathMinimap = _settings.ShowPathMinimap,
        autoPathNavigable = _settings.AutoPathNavigable,
        autoPathCount = _settings.AutoPathCount,
        pathContents = PathContent.List(_displayRules.All, _settings.PathColors),
        useGameIcons = _settings.UseGameIcons,
        importantOnly = _settings.ImportantOnly,
        entityDrawRadiusGrid = _settings.EntityDrawRadiusGrid,
        globalIconScale = _settings.GlobalIconScale,
        navMenuCorner = _settings.NavMenuCorner,
        useCuratedLandmarks = _settings.UseCuratedLandmarks,
        landmarkClusterGap = _settings.LandmarkClusterGap,
        showMonsters = _settings.ShowMonsters,
        showNormalMonsters = _settings.ShowNormalMonsters,
        showMagicMonsters = _settings.ShowMagicMonsters,
        showRareMonsters = _settings.ShowRareMonsters,
        showUniqueMonsters = _settings.ShowUniqueMonsters,
        rememberMonsters = _settings.RememberMonsters,
        hideRadarInTown = _settings.HideRadarInTown,
        showMapNames = _settings.ShowMapNames,
        showTerrain = _settings.ShowTerrain,
        showPlayerBlip = _settings.ShowPlayerBlip,
        lowImpactMode = _settings.LowImpactMode,
        fpsCap = _settings.FpsCap,
        liveRefreshHz = _settings.LiveRefreshHz,
        worldRefreshHz = _settings.WorldRefreshHz,
        inactiveRefreshHz = _settings.InactiveRefreshHz,
        hpBarRefreshHz = _settings.HpBarRefreshHz,
        maxLiveHpBars = _settings.MaxLiveHpBars,
        metricsRefreshHz = _settings.MetricsRefreshHz,
        smoothOverlayMotion = _settings.SmoothOverlayMotion,
        overlaySmoothingMs = _settings.OverlaySmoothingMs,
        overlayVSync = _settings.OverlayVSync,
        showPerfStats = _settings.ShowPerfStats,
        showFpsOverlay = _settings.ShowFpsOverlay,
        showCpuUsage = _settings.ShowCpuUsage,
        showGpuUsage = _settings.ShowGpuUsage,
        hideFromScreenCapture = _settings.HideFromScreenCapture,
        atlasShowOnScreenNodes = _settings.AtlasShowOnScreenNodes,
        atlasShowNames = _settings.AtlasShowNames,
        atlasRevealFog = _settings.AtlasRevealFog,
        atlasOffScreenArrows = _settings.AtlasOffScreenArrows,
        atlasUseCurrentStart = _settings.AtlasUseCurrentStart,
        atlasIconScale = _settings.AtlasIconScale,
        atlasLabelScale = _settings.AtlasLabelScale,
        atlasLanguage = _settings.AtlasLanguage,
        atlasSearchQuery = _settings.AtlasSearchQuery,
        atlasHideCompletedMaps = _settings.AtlasHideCompletedMaps,
        atlasHideNotAccessibleMaps = _settings.AtlasHideNotAccessibleMaps,
        atlasHideAvailableMaps = _settings.AtlasHideAvailableMaps,
        atlasShowBiomeBorders = _settings.AtlasShowBiomeBorders,
        atlasShowContentBadges = _settings.AtlasShowContentBadges,
        atlasShowContentCount = _settings.AtlasShowContentCount,
        atlasShowContentTokens = _settings.AtlasShowContentTokens,
        atlasShowShipsInFog = _settings.AtlasShowShipsInFog,
        atlasShipIconSize = _settings.AtlasShipIconSize,
        atlasShowUnchartedLeylines = _settings.AtlasShowUnchartedLeylines,
        atlasUnchartedLeylineColor = _settings.AtlasUnchartedLeylineColor,
        atlasUnchartedLeylineThickness = _settings.AtlasUnchartedLeylineThickness,
        atlasShowIslandRumours = _settings.AtlasShowIslandRumours,
        atlasShowIslandRumourBadges = _settings.AtlasShowIslandRumourBadges,
        atlasIslandRumourPriorityFilter = _settings.AtlasIslandRumourPriorityFilter,
        atlasIslandRumourPriorityColor = _settings.AtlasIslandRumourPriorityColor,
        atlasShowRouteChevrons = _settings.AtlasShowRouteChevrons,
        atlasRouteLineThickness = _settings.AtlasRouteLineThickness,
        atlasRouteChevronSpacing = _settings.AtlasRouteChevronSpacing,
        atlasManualRouteColor = _settings.AtlasManualRouteColor,
        atlasSearchRouteColor = _settings.AtlasSearchRouteColor,
        atlasRouteOpacity = _settings.AtlasRouteOpacity,
        atlasLabelOffsetX = _settings.AtlasLabelOffsetX,
        atlasLabelOffsetY = _settings.AtlasLabelOffsetY,
        atlasAnchorNudgeY = _settings.AtlasAnchorNudgeY,
        atlasBaseWidth = _settings.AtlasBaseWidth,
        atlasBaseHeight = _settings.AtlasBaseHeight,
        atlasScaleMultiplier = _settings.AtlasScaleMultiplier,
        atlasBiomeBorderThickness = _settings.AtlasBiomeBorderThickness,
        atlasShowNodeSprites = _settings.AtlasShowNodeSprites,
        atlasDrawLinesSearchQuery = _settings.AtlasDrawLinesSearchQuery,
        atlasShowContentIcons = _settings.AtlasShowContentIcons,
        atlasContentIconSize = _settings.AtlasContentIconSize,
        atlasUseUniversalFont = _settings.AtlasUseUniversalFont,
        atlasRouteGroups = _settings.AtlasRouteGroups,
        hideEntityHotkey = _settings.HideEntityHotkey,
        trackEntityHotkey = _settings.TrackEntityHotkey,
        toggleRenderingHotkey = _settings.ToggleRenderingHotkey,
        autoPathToggleHotkey = _settings.AutoPathToggleHotkey,
        addNearestPathHotkey = _settings.AddNearestPathHotkey,
        clearPathsHotkey = _settings.ClearPathsHotkey,
        autoFlaskToggleHotkey = _settings.AutoFlaskToggleHotkey,
        quitHotkey = _settings.QuitHotkey,
        atlasPickHotkey = _settings.AtlasPickHotkey,
        toggleSettingsHotkey = _settings.ToggleSettingsHotkey,
        openDashboardHotkey = _settings.OpenDashboardHotkey,
        gamepadHotkeysEnabled = _settings.GamepadHotkeysEnabled,
        gamepadUserIndex = _settings.GamepadUserIndex,
        hpBarNormal = _settings.HpBarNormal,
        hpBarMagic = _settings.HpBarMagic,
        hpBarRare = _settings.HpBarRare,
        hpBarUnique = _settings.HpBarUnique,
        largeMapScaleMultiplier = _settings.LargeMapScaleMultiplier,
        scaleMul = _settings.ScaleMul,
        offX = _settings.OffX,
        offY = _settings.OffY,
        lifeFlaskMode = _settings.LifeFlaskMode,
        lifeThresholdPct = _settings.LifeThresholdPct,
        esThresholdPct = _settings.EsThresholdPct,
        manaThresholdPct = _settings.ManaThresholdPct,
        lifeCooldownMs = _settings.LifeCooldownMs,
        manaCooldownMs = _settings.ManaCooldownMs,
        lifeKey = _settings.LifeKey,
        manaKey = _settings.ManaKey,
        apiPort = _settings.ApiPort, // display only — changing it needs a restart
        styles = _settings.Styles,   // per-item icon shapes/colors/sizes + mechanic overrides
        hpBars = _settings.HpBars,   // monster HP-bar geometry (width/height/offset)
        terrain = _settings.Terrain, // walkable-terrain bitmap colors/transparency
    };

    /// <summary>Apply only whitelisted radar/visual keys from a posted JSON object; persists on change.</summary>
    private string[] ApplySettings(string body)
    {
        var applied = new List<string>();
        if (string.IsNullOrWhiteSpace(body)) return applied.ToArray();

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return applied.ToArray();

        foreach (var p in root.EnumerateObject())
        {
            switch (p.Name)
            {
                case "showPath" when TryBool(p.Value, out var b):
                    _settings.SetAllPathLayers(b);
                    applied.Add(p.Name);
                    break;
                case "showPathWorld" when TryBool(p.Value, out var b): _settings.ShowPathWorld = b; applied.Add(p.Name); break;
                case "showPathGround" when TryBool(p.Value, out var b):
                    _settings.SetPathGroundEnabled(b);
                    applied.Add(p.Name);
                    break;
                case "showGroundWaypoints" when TryBool(p.Value, out var b): _settings.ShowGroundWaypoints = b; applied.Add(p.Name); break;
                case "showPathMap" when TryBool(p.Value, out var b): _settings.ShowPathMap = b; applied.Add(p.Name); break;
            case "showPathMinimap" when TryBool(p.Value, out var b): _settings.ShowPathMinimap = b; applied.Add(p.Name); break;
            case "autoPathCount" when TryInt(p.Value, out var pc): _settings.AutoPathCount = Math.Clamp(pc, 1, 8); applied.Add(p.Name); break;
            case "useGameIcons" when TryBool(p.Value, out var b): _settings.UseGameIcons = b; applied.Add(p.Name); break;
            case "autoPathNavigable" when TryBool(p.Value, out var b):
                    _settings.AutoPathNavigable = b;
                    applied.Add(p.Name);
                    break;
                case "importantOnly" when TryBool(p.Value, out var b): _settings.ImportantOnly = b; applied.Add(p.Name); break;
                case "entityDrawRadiusGrid" when TryInt(p.Value, out var er):
                    _settings.EntityDrawRadiusGrid = Math.Clamp(er, 0, 2000);
                    applied.Add(p.Name);
                    break;
                case "globalIconScale" when TryFloat(p.Value, out var gis):
                    _settings.GlobalIconScale = Math.Clamp(gis, 0.25f, 4f);
                    applied.Add(p.Name);
                    break;
                case "navMenuCorner" when p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { } nc
                    && nc is "TopLeft" or "TopRight" or "BottomLeft" or "BottomRight":
                    _settings.NavMenuCorner = nc;
                    applied.Add(p.Name);
                    break;
                case "useCuratedLandmarks" when TryBool(p.Value, out var b): _settings.UseCuratedLandmarks = b; applied.Add(p.Name); break;
                case "landmarkClusterGap" when TryInt(p.Value, out var n): _settings.LandmarkClusterGap = Math.Clamp(n, 0, 64); applied.Add(p.Name); break;
                case "largeMapScaleMultiplier" when TryFloat(p.Value, out var f): _settings.LargeMapScaleMultiplier = Math.Clamp(f, 0.01f, 2f); applied.Add(p.Name); break;
                case "scaleMul" when TryFloat(p.Value, out var f): _settings.ScaleMul = f; applied.Add(p.Name); break;
                case "offX" when TryFloat(p.Value, out var f): _settings.OffX = f; applied.Add(p.Name); break;
                case "offY" when TryFloat(p.Value, out var f): _settings.OffY = f; applied.Add(p.Name); break;
                case "showMonsters" when TryBool(p.Value, out var b): _settings.ShowMonsters = b; applied.Add(p.Name); break;
                case "showNormalMonsters" when TryBool(p.Value, out var b): _settings.ShowNormalMonsters = b; applied.Add(p.Name); break;
                case "showMagicMonsters" when TryBool(p.Value, out var b): _settings.ShowMagicMonsters = b; applied.Add(p.Name); break;
                case "showRareMonsters" when TryBool(p.Value, out var b): _settings.ShowRareMonsters = b; applied.Add(p.Name); break;
                case "showUniqueMonsters" when TryBool(p.Value, out var b): _settings.ShowUniqueMonsters = b; applied.Add(p.Name); break;
                case "hideRadarInTown" when TryBool(p.Value, out var b): _settings.HideRadarInTown = b; applied.Add(p.Name); break;
                case "showMapNames" when TryBool(p.Value, out var b): _settings.ShowMapNames = b; applied.Add(p.Name); break;
                case "rememberMonsters" when TryBool(p.Value, out var b): _settings.RememberMonsters = b; applied.Add(p.Name); break;
                case "showTerrain" when TryBool(p.Value, out var b): _settings.ShowTerrain = b; applied.Add(p.Name); break;
                case "showPlayerBlip" when TryBool(p.Value, out var b): _settings.ShowPlayerBlip = b; applied.Add(p.Name); break;
                case "lowImpactMode" when TryBool(p.Value, out var b): _settings.LowImpactMode = b; applied.Add(p.Name); break;
                case "fpsCap" when TryInt(p.Value, out var n): _settings.FpsCap = Math.Clamp(n, 15, 360); applied.Add(p.Name); break;
                case "liveRefreshHz" when TryInt(p.Value, out var n): _settings.LiveRefreshHz = Math.Clamp(n, 5, 120); applied.Add(p.Name); break;
                case "worldRefreshHz" when TryInt(p.Value, out var n): _settings.WorldRefreshHz = Math.Clamp(n, 1, 60); applied.Add(p.Name); break;
                case "inactiveRefreshHz" when TryInt(p.Value, out var n): _settings.InactiveRefreshHz = Math.Clamp(n, 1, 10); applied.Add(p.Name); break;
                case "hpBarRefreshHz" when TryInt(p.Value, out var n): _settings.HpBarRefreshHz = Math.Clamp(n, 1, 30); applied.Add(p.Name); break;
                case "maxLiveHpBars" when TryInt(p.Value, out var n): _settings.MaxLiveHpBars = Math.Clamp(n, 0, 256); applied.Add(p.Name); break;
                case "metricsRefreshHz" when TryInt(p.Value, out var n): _settings.MetricsRefreshHz = Math.Clamp(n, 1, 10); applied.Add(p.Name); break;
                case "smoothOverlayMotion" when TryBool(p.Value, out var b): _settings.SmoothOverlayMotion = b; applied.Add(p.Name); break;
                case "overlaySmoothingMs" when TryInt(p.Value, out var n): _settings.OverlaySmoothingMs = Math.Clamp(n, 0, 150); applied.Add(p.Name); break;
                case "overlayVSync" when TryBool(p.Value, out var b): _settings.OverlayVSync = b; applied.Add(p.Name); break;
                case "showPerfStats" when TryBool(p.Value, out var b): _settings.ShowPerfStats = b; applied.Add(p.Name); break;
                case "showFpsOverlay" when TryBool(p.Value, out var b): _settings.ShowFpsOverlay = b; applied.Add(p.Name); break;
                case "showCpuUsage" when TryBool(p.Value, out var b): _settings.ShowCpuUsage = b; applied.Add(p.Name); break;
                case "showGpuUsage" when TryBool(p.Value, out var b): _settings.ShowGpuUsage = b; applied.Add(p.Name); break;
                case "hideFromScreenCapture" when TryBool(p.Value, out var b): _settings.HideFromScreenCapture = b; applied.Add(p.Name); break;
                case "atlasShowOnScreenNodes" when TryBool(p.Value, out var b): _settings.AtlasShowOnScreenNodes = b; applied.Add(p.Name); break;
                case "atlasShowNames" when TryBool(p.Value, out var b): _settings.AtlasShowNames = b; applied.Add(p.Name); break;
                case "atlasRevealFog" when TryBool(p.Value, out var b): _settings.AtlasRevealFog = b; applied.Add(p.Name); break;
                case "atlasOffScreenArrows" when TryBool(p.Value, out var b): _settings.AtlasOffScreenArrows = b; applied.Add(p.Name); break;
                case "atlasUseCurrentStart" when TryBool(p.Value, out var b): _settings.AtlasUseCurrentStart = b; applied.Add(p.Name); break;
                case "atlasLanguage" when p.Value.ValueKind == JsonValueKind.String:
                    _settings.AtlasLanguage = p.Value.GetString() ?? "english"; applied.Add(p.Name); break;
                case "atlasSearchQuery" when p.Value.ValueKind == JsonValueKind.String:
                    _settings.AtlasSearchQuery = p.Value.GetString() ?? ""; applied.Add(p.Name); break;
                case "atlasHideCompletedMaps" when TryBool(p.Value, out var b): _settings.AtlasHideCompletedMaps = b; applied.Add(p.Name); break;
                case "atlasHideNotAccessibleMaps" when TryBool(p.Value, out var b): _settings.AtlasHideNotAccessibleMaps = b; applied.Add(p.Name); break;
                case "atlasHideAvailableMaps" when TryBool(p.Value, out var b): _settings.AtlasHideAvailableMaps = b; applied.Add(p.Name); break;
                case "atlasShowBiomeBorders" when TryBool(p.Value, out var b): _settings.AtlasShowBiomeBorders = b; applied.Add(p.Name); break;
                case "atlasShowContentBadges" when TryBool(p.Value, out var b): _settings.AtlasShowContentBadges = b; applied.Add(p.Name); break;
                case "atlasShowContentCount" when TryBool(p.Value, out var b): _settings.AtlasShowContentCount = b; applied.Add(p.Name); break;
                case "atlasShowContentTokens" when TryBool(p.Value, out var b): _settings.AtlasShowContentTokens = b; applied.Add(p.Name); break;
                case "atlasShowShipsInFog" when TryBool(p.Value, out var b): _settings.AtlasShowShipsInFog = b; applied.Add(p.Name); break;
                case "atlasShipIconSize" when TryFloat(p.Value, out var ass):
                    _settings.AtlasShipIconSize = Math.Clamp(ass, 8f, 128f); applied.Add(p.Name); break;
                case "atlasShowUnchartedLeylines" when TryBool(p.Value, out var b): _settings.AtlasShowUnchartedLeylines = b; applied.Add(p.Name); break;
                case "atlasUnchartedLeylineColor" when p.Value.ValueKind == JsonValueKind.String:
                    _settings.AtlasUnchartedLeylineColor = ValidHexOr(p.Value.GetString(), "#33D9E6"); applied.Add(p.Name); break;
                case "atlasUnchartedLeylineThickness" when TryFloat(p.Value, out var ault):
                    _settings.AtlasUnchartedLeylineThickness = Math.Clamp(ault, 1f, 32f); applied.Add(p.Name); break;
                case "atlasShowIslandRumours" when TryBool(p.Value, out var b): _settings.AtlasShowIslandRumours = b; applied.Add(p.Name); break;
                case "atlasShowIslandRumourBadges" when TryBool(p.Value, out var b): _settings.AtlasShowIslandRumourBadges = b; applied.Add(p.Name); break;
                case "atlasIslandRumourPriorityFilter" when p.Value.ValueKind == JsonValueKind.String:
                    _settings.AtlasIslandRumourPriorityFilter = p.Value.GetString() ?? ""; applied.Add(p.Name); break;
                case "atlasIslandRumourPriorityColor" when p.Value.ValueKind == JsonValueKind.String:
                    _settings.AtlasIslandRumourPriorityColor = ValidHexOr(p.Value.GetString(), "#FFD166"); applied.Add(p.Name); break;
                case "atlasShowRouteChevrons" when TryBool(p.Value, out var b): _settings.AtlasShowRouteChevrons = b; applied.Add(p.Name); break;
                case "atlasRouteLineThickness" when TryFloat(p.Value, out var art):
                    _settings.AtlasRouteLineThickness = Math.Clamp(art, 1f, 8f); applied.Add(p.Name); break;
                case "atlasRouteChevronSpacing" when TryFloat(p.Value, out var arcs):
                    _settings.AtlasRouteChevronSpacing = Math.Clamp(arcs, 8f, 80f); applied.Add(p.Name); break;
                case "atlasManualRouteColor" when p.Value.ValueKind == JsonValueKind.String:
                    _settings.AtlasManualRouteColor = ValidHexOr(p.Value.GetString(), "#3BDBFF"); applied.Add(p.Name); break;
                case "atlasSearchRouteColor" when p.Value.ValueKind == JsonValueKind.String:
                    _settings.AtlasSearchRouteColor = ValidHexOr(p.Value.GetString(), "#FFFFFF"); applied.Add(p.Name); break;
                case "atlasRouteOpacity" when TryFloat(p.Value, out var aro):
                    _settings.AtlasRouteOpacity = Math.Clamp(aro, 0.1f, 1f); applied.Add(p.Name); break;
                case "atlasRouteGroups" when p.Value.ValueKind == JsonValueKind.Array:
                    if (TryParseAtlasRouteGroups(p.Value, out var routeGroups))
                    {
                        _settings.AtlasRouteGroups = routeGroups;
                        applied.Add(p.Name);
                    }
                    break;
                case "atlasLabelOffsetX" when TryFloat(p.Value, out var alox):
                    _settings.AtlasLabelOffsetX = Math.Clamp(alox, -80f, 80f); applied.Add(p.Name); break;
                case "atlasLabelOffsetY" when TryFloat(p.Value, out var aloy):
                    _settings.AtlasLabelOffsetY = Math.Clamp(aloy, -80f, 80f); applied.Add(p.Name); break;
                case "atlasAnchorNudgeY" when TryFloat(p.Value, out var aan):
                    _settings.AtlasAnchorNudgeY = Math.Clamp(aan, -80f, 120f); applied.Add(p.Name); break;
                case "atlasScaleMultiplier" when TryFloat(p.Value, out var asm):
                    _settings.AtlasScaleMultiplier = Math.Clamp(asm, 0.5f, 4f); applied.Add(p.Name); break;
                case "atlasBiomeBorderThickness" when TryFloat(p.Value, out var abt):
                    _settings.AtlasBiomeBorderThickness = Math.Clamp(abt, 1f, 6f); applied.Add(p.Name); break;
                case "atlasShowNodeSprites" when TryBool(p.Value, out var ans): _settings.AtlasShowNodeSprites = ans; applied.Add(p.Name); break;
                case "atlasDrawLinesSearchQuery" when TryBool(p.Value, out var adls): _settings.AtlasDrawLinesSearchQuery = adls; applied.Add(p.Name); break;
                case "atlasShowContentIcons" when TryBool(p.Value, out var asci): _settings.AtlasShowContentIcons = asci; applied.Add(p.Name); break;
                case "atlasContentIconSize" when TryFloat(p.Value, out var acis):
                    _settings.AtlasContentIconSize = Math.Clamp(acis, 16f, 64f); applied.Add(p.Name); break;
                case "atlasUseUniversalFont" when TryBool(p.Value, out var auf): _settings.AtlasUseUniversalFont = auf; applied.Add(p.Name); break;
                case "atlasIconScale" when TryFloat(p.Value, out var ais):
                    _settings.AtlasIconScale = Math.Clamp(ais, 0.25f, 4f);
                    applied.Add(p.Name);
                    break;
                case "atlasLabelScale" when TryFloat(p.Value, out var als):
                    _settings.AtlasLabelScale = Math.Clamp(als, 0.5f, 3f);
                    applied.Add(p.Name);
                    break;
                case "hideEntityHotkey" when TryInt(p.Value, out var hk):
                    _settings.HideEntityHotkey = ClampHotkey(hk);
                    applied.Add(p.Name);
                    break;
                case "trackEntityHotkey" when TryInt(p.Value, out var tk):
                    _settings.TrackEntityHotkey = ClampHotkey(tk);
                    applied.Add(p.Name);
                    break;
                case "toggleRenderingHotkey" when TryInt(p.Value, out var tr):
                    _settings.ToggleRenderingHotkey = ClampHotkey(tr);
                    applied.Add(p.Name);
                    break;
                case "autoPathToggleHotkey" when TryInt(p.Value, out var apk):
                    _settings.AutoPathToggleHotkey = ClampHotkey(apk);
                    applied.Add(p.Name);
                    break;
                case "addNearestPathHotkey" when TryInt(p.Value, out var an):
                    _settings.AddNearestPathHotkey = ClampHotkey(an);
                    applied.Add(p.Name);
                    break;
                case "clearPathsHotkey" when TryInt(p.Value, out var cp):
                    _settings.ClearPathsHotkey = ClampHotkey(cp);
                    applied.Add(p.Name);
                    break;
                case "autoFlaskToggleHotkey" when TryInt(p.Value, out var af):
                    _settings.AutoFlaskToggleHotkey = ClampHotkey(af);
                    applied.Add(p.Name);
                    break;
                case "quitHotkey" when TryInt(p.Value, out var qk):
                    _settings.QuitHotkey = ClampHotkey(qk);
                    applied.Add(p.Name);
                    break;
                case "atlasPickHotkey" when TryInt(p.Value, out var ap):
                    _settings.AtlasPickHotkey = ClampHotkey(ap);
                    applied.Add(p.Name);
                    break;
                case "toggleSettingsHotkey" when TryInt(p.Value, out var ts):
                    _settings.ToggleSettingsHotkey = ClampHotkey(ts);
                    applied.Add(p.Name);
                    break;
                case "openDashboardHotkey" when TryInt(p.Value, out var od):
                    _settings.OpenDashboardHotkey = ClampHotkey(od);
                    applied.Add(p.Name);
                    break;
                case "gamepadHotkeysEnabled" when TryBool(p.Value, out var gpe):
                    _settings.GamepadHotkeysEnabled = gpe;
                    applied.Add(p.Name);
                    break;
                case "gamepadUserIndex" when TryInt(p.Value, out var gi):
                    _settings.GamepadUserIndex = Math.Clamp(gi, 0, 3);
                    applied.Add(p.Name);
                    break;
                case "hpBarNormal" when TryBool(p.Value, out var b): _settings.HpBarNormal = b; applied.Add(p.Name); break;
                case "hpBarMagic" when TryBool(p.Value, out var b): _settings.HpBarMagic = b; applied.Add(p.Name); break;
                case "hpBarRare" when TryBool(p.Value, out var b): _settings.HpBarRare = b; applied.Add(p.Name); break;
                case "hpBarUnique" when TryBool(p.Value, out var b): _settings.HpBarUnique = b; applied.Add(p.Name); break;
                case "lifeFlaskMode" when p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { } m
                    && (m is "Health" or "EnergyShield" or "Either"): _settings.LifeFlaskMode = m; applied.Add(p.Name); break;
                case "lifeThresholdPct" when TryFloat(p.Value, out var f): _settings.LifeThresholdPct = Math.Clamp(f, 0f, 100f); applied.Add(p.Name); break;
                case "esThresholdPct" when TryFloat(p.Value, out var f): _settings.EsThresholdPct = Math.Clamp(f, 0f, 100f); applied.Add(p.Name); break;
                case "manaThresholdPct" when TryFloat(p.Value, out var f): _settings.ManaThresholdPct = Math.Clamp(f, 0f, 100f); applied.Add(p.Name); break;
                case "lifeCooldownMs" when TryInt(p.Value, out var n): _settings.LifeCooldownMs = Math.Clamp(n, 0, 60000); applied.Add(p.Name); break;
                case "manaCooldownMs" when TryInt(p.Value, out var n): _settings.ManaCooldownMs = Math.Clamp(n, 0, 60000); applied.Add(p.Name); break;
                case "lifeKey" when TryInt(p.Value, out var n): _settings.LifeKey = Math.Clamp(n, 1, 255); applied.Add(p.Name); break;
                case "manaKey" when TryInt(p.Value, out var n): _settings.ManaKey = Math.Clamp(n, 1, 255); applied.Add(p.Name); break;
                // Whole-object writes (the dashboard re-POSTs the full sub-object on edit). Parsed,
                // sanitized/clamped, then swapped in. A malformed sub-object is skipped, not fatal.
                // {"name":"Ritual","color":"#FF4D4D"|null} and/or {"name":"Ritual","showPath":true}
                case "pathContent" when p.Value.ValueKind == JsonValueKind.Object:
                    if (!p.Value.TryGetProperty("name", out var pcName) || pcName.ValueKind != JsonValueKind.String) break;
                    var known = PathContent.List(_displayRules.All, _settings.PathColors);
                    if (known.FirstOrDefault(c => c.Name == pcName.GetString()).Name is not { } content) break;
                    if (p.Value.TryGetProperty("color", out var pcColor))
                        _settings.PathColors = PathContent.WithColor(_settings.PathColors, content,
                            pcColor.ValueKind == JsonValueKind.String ? pcColor.GetString() : null);
                    if (p.Value.TryGetProperty("showPath", out var pcShow) && TryBool(pcShow, out var show))
                        PathContent.SetPath(_displayRules, content, show);
                    applied.Add(p.Name);
                    break;
                case "styles" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParseStyles(p.Value, out var styles)) { _settings.Styles = styles; applied.Add(p.Name); }
                    break;
                case "hpBars" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParseHpBars(p.Value, out var hpBars)) { _settings.HpBars = hpBars; applied.Add(p.Name); }
                    break;
                case "terrain" when p.Value.ValueKind == JsonValueKind.Object:
                    if (TryParseTerrain(p.Value, out var terrain)) { _settings.Terrain = terrain; applied.Add(p.Name); }
                    break;
                // Anything else (apiPort, unknown keys) is ignored by design.
            }
        }

        if (applied.Count > 0) _settings.Save();
        return applied.ToArray();
    }

    private static readonly Regex HexColor = new("^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

    /// <summary>Deserialize + sanitize a full <see cref="RadarStyles"/> from posted JSON. Returns false
    /// (and leaves settings untouched) if the JSON can't be parsed.</summary>
    private static bool TryParseStyles(JsonElement el, out RadarStyles styles)
    {
        styles = new RadarStyles();
        try
        {
            var parsed = JsonSerializer.Deserialize<RadarStyles>(el.GetRawText(), Json);
            if (parsed == null) return false;
            foreach (var ic in new[] { parsed.MonsterNormal, parsed.MonsterMagic, parsed.MonsterRare, parsed.MonsterUnique,
                                       parsed.Player, parsed.Npc, parsed.ChestRare, parsed.ChestUnique, parsed.Transition, parsed.Poi, parsed.Landmark })
                SanitizeIcon(ic);
            parsed.Mechanics ??= new List<MechanicStyle>();
            if (parsed.Mechanics.Count > 24) parsed.Mechanics = parsed.Mechanics.Take(24).ToList();
            foreach (var m in parsed.Mechanics)
            {
                m.Shape = IconLibrary.Canonical(m.Shape) ?? "Circle";
                m.Color = m.Color != null && HexColor.IsMatch(m.Color) ? m.Color.ToUpperInvariant() : "#FFFFFF";
                m.Opacity = Math.Clamp(m.Opacity, 0f, 1f);
                m.Size = Math.Clamp(m.Size, 0.5f, 40f);
                m.Sprite = SanitizeSprite(m.Sprite);
                m.Name = (m.Name ?? "").Trim();
                if (m.Name.Length > 40) m.Name = m.Name[..40];
                m.Match ??= new List<string>();
                m.Match = m.Match.Where(x => !string.IsNullOrWhiteSpace(x))
                                 .Select(x => x.Trim() is var t && t.Length > 64 ? t[..64] : x.Trim())
                                 .Take(8).ToList();
                // Keep only valid EntityCategory names (canonicalized), deduped. Empty = applies to all.
                m.Categories ??= new List<string>();
                m.Categories = m.Categories
                    .Select(x => Enum.TryParse<Poe2Live.EntityCategory>(x, ignoreCase: true, out var c) ? c.ToString() : null)
                    .Where(x => x != null).Distinct().ToList()!;
            }
            styles = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static void SanitizeIcon(IconStyle s)
    {
        s.Shape = IconLibrary.Canonical(s.Shape) ?? "Circle";
        s.Color = s.Color != null && HexColor.IsMatch(s.Color) ? s.Color.ToUpperInvariant() : "#FFFFFF";
        s.Opacity = Math.Clamp(s.Opacity, 0f, 1f);
        s.Size = Math.Clamp(s.Size, 0.5f, 40f);
        s.Sprite = SanitizeSprite(s.Sprite);
    }

    private static SpriteIconRef? SanitizeSprite(SpriteIconRef? sprite)
    {
        if (sprite is null) return null;
        if (!string.Equals(sprite.Sheet, "icons.png", StringComparison.OrdinalIgnoreCase)) sprite.Sheet = "icons.png";
        sprite.CellSize = Math.Clamp(sprite.CellSize <= 0 ? 64 : sprite.CellSize, 16, 128);
        sprite.Col = Math.Clamp(sprite.Col, 0, 63);
        sprite.Row = Math.Clamp(sprite.Row, 0, 127);
        sprite.Scale = Math.Clamp(sprite.Scale <= 0f ? 1f : sprite.Scale, 0.2f, 4f);
        return sprite;
    }

    /// <summary>Return <paramref name="c"/> upper-cased if it's a valid #RRGGBB, else <paramref name="fallback"/>.</summary>
    private static string ValidHexOr(string? c, string fallback)
        => c != null && HexColor.IsMatch(c) ? c.ToUpperInvariant() : fallback;

    internal static bool TryParseAtlasRouteGroups(
        JsonElement element,
        out List<AtlasRouteGroupSettings> groups)
    {
        groups = new List<AtlasRouteGroupSettings>();
        try
        {
            var parsed = JsonSerializer.Deserialize<List<AtlasRouteGroupSettings>>(
                element.GetRawText(),
                Json);
            if (parsed is null) return false;

            foreach (var group in parsed.Take(64))
            {
                group.Name = Limit(group.Name, 80);
                group.BuiltInKey = Limit(group.BuiltInKey, 80);
                group.ContentRule = Limit(group.ContentRule, 128);
                group.Color = ValidHexOr(group.Color, "#58A6FF");
                group.LineThickness = Math.Clamp(group.LineThickness, 1f, 8f);
                group.MaxHops = Math.Clamp(group.MaxHops, 0, 500);
                group.Entries ??= new List<AtlasRouteEntrySettings>();
                group.Entries = group.Entries.Take(256).ToList();
                foreach (var entry in group.Entries)
                {
                    entry.Name = Limit(entry.Name, 128);
                    entry.Match = Limit(entry.Match, 256);
                    entry.Color = ValidHexOr(entry.Color, group.Color);
                    entry.MaxHops = Math.Clamp(entry.MaxHops, 0, 500);
                }
                groups.Add(group);
            }

            return true;
        }
        catch (JsonException)
        {
            groups = new List<AtlasRouteGroupSettings>();
            return false;
        }

        static string Limit(string? value, int max)
        {
            var trimmed = (value ?? "").Trim();
            return trimmed.Length <= max ? trimmed : trimmed[..max];
        }
    }

    /// <summary>Deserialize + clamp a full <see cref="HpBarSettings"/> from posted JSON.</summary>
    private static bool TryParseHpBars(JsonElement el, out HpBarSettings hp)
    {
        hp = new HpBarSettings();
        try
        {
            var parsed = JsonSerializer.Deserialize<HpBarSettings>(el.GetRawText(), Json);
            if (parsed == null) return false;
            parsed.Height = Math.Clamp(parsed.Height, 1f, 30f);
            parsed.HeightMagic = Math.Clamp(parsed.HeightMagic, 1f, 30f);
            parsed.HeightRare = Math.Clamp(parsed.HeightRare, 1f, 30f);
            parsed.HeightUnique = Math.Clamp(parsed.HeightUnique, 1f, 30f);
            parsed.ColorNormal = ValidHexOr(parsed.ColorNormal, "#800000");
            parsed.ColorMagic = ValidHexOr(parsed.ColorMagic, "#0080FF");
            parsed.ColorRare = ValidHexOr(parsed.ColorRare, "#FFFF00");
            parsed.ColorUnique = ValidHexOr(parsed.ColorUnique, "#FF8000");
            parsed.OffsetX = Math.Clamp(parsed.OffsetX, -200f, 200f);
            parsed.OffsetY = Math.Clamp(parsed.OffsetY, -200f, 200f);
            parsed.WidthNormal = Math.Clamp(parsed.WidthNormal, 4f, 400f);
            parsed.WidthMagic = Math.Clamp(parsed.WidthMagic, 4f, 400f);
            parsed.WidthRare = Math.Clamp(parsed.WidthRare, 4f, 400f);
            parsed.WidthUnique = Math.Clamp(parsed.WidthUnique, 4f, 400f);
            parsed.BorderNormal = Math.Clamp(parsed.BorderNormal, 0f, 20f);
            parsed.BorderMagic = Math.Clamp(parsed.BorderMagic, 0f, 20f);
            parsed.BorderRare = Math.Clamp(parsed.BorderRare, 0f, 20f);
            parsed.BorderUnique = Math.Clamp(parsed.BorderUnique, 0f, 20f);
            parsed.BorderColorNormal = ValidHexOr(parsed.BorderColorNormal, "#FF3333");
            parsed.BorderColorMagic = ValidHexOr(parsed.BorderColorMagic, "#73A6FF");
            parsed.BorderColorRare = ValidHexOr(parsed.BorderColorRare, "#FFD926");
            parsed.BorderColorUnique = ValidHexOr(parsed.BorderColorUnique, "#FF7300");
            parsed.EnergyShieldColor = ValidHexOr(parsed.EnergyShieldColor, "#00FFFF");
            parsed.CullColor = ValidHexOr(parsed.CullColor, "#FFFFFF");
            parsed.CullPercentNormal = Math.Clamp(parsed.CullPercentNormal, 0f, 100f);
            parsed.CullPercentMagic = Math.Clamp(parsed.CullPercentMagic, 0f, 100f);
            parsed.CullPercentRare = Math.Clamp(parsed.CullPercentRare, 0f, 100f);
            parsed.CullPercentUnique = Math.Clamp(parsed.CullPercentUnique, 0f, 100f);
            hp = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Deserialize + sanitize a full <see cref="TerrainSettings"/> from posted JSON. Colors are
    /// validated as #RRGGBB (falling back to the defaults) and opacities clamped to 0..1.</summary>
    private static bool TryParseTerrain(JsonElement el, out TerrainSettings t)
    {
        t = new TerrainSettings();
        try
        {
            var parsed = JsonSerializer.Deserialize<TerrainSettings>(el.GetRawText(), Json);
            if (parsed == null) return false;
            parsed.InteriorColor = parsed.InteriorColor != null && HexColor.IsMatch(parsed.InteriorColor) ? parsed.InteriorColor.ToUpperInvariant() : TerrainSettings.DefaultInteriorColor;
            parsed.EdgeColor = parsed.EdgeColor != null && HexColor.IsMatch(parsed.EdgeColor) ? parsed.EdgeColor.ToUpperInvariant() : TerrainSettings.DefaultEdgeColor;
            parsed.InteriorOpacity = Math.Clamp(parsed.InteriorOpacity, 0f, 1f);
            parsed.EdgeOpacity = Math.Clamp(parsed.EdgeOpacity, 0f, 1f);
            parsed.EdgeThickness = Math.Clamp(parsed.EdgeThickness, TerrainSettings.MinEdgeThickness, TerrainSettings.MaxEdgeThickness);
            t = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>The navigation selection as a list of {id, slot} objects (for the GET/POST payloads).</summary>
    private object[] NavSelection()
        => _navGet().Select(s => (object)new
        {
            id = s.Id,
            slot = s.Slot,
            routeStatus = s.RouteStatus.ToString(),
            waypointCount = s.WaypointCount,
            resolvedGoal = s.ResolvedGoal is { } g ? new { x = g.x, y = g.y } : null,
            failureReason = s.FailureReason,
            lastPlanMs = s.LastPlanMilliseconds,
        }).ToArray();

    /// <summary>Apply a posted nav command: {"toggle":"&lt;id&gt;"} toggles that target; {"clear":true}
    /// clears the whole selection. Anything else is ignored. Draw-only — sends nothing to the game.</summary>
    private void ApplyNav(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("clear", out var clear) && clear.ValueKind == JsonValueKind.True)
        {
            _navClear();
            return;
        }
        if (root.TryGetProperty("toggle", out var toggle) && toggle.ValueKind == JsonValueKind.String)
        {
            var id = toggle.GetString();
            if (!string.IsNullOrEmpty(id)) _navToggle(id);
        }
    }

    /// <summary>Apply a posted hidden-list command: {"add":"&lt;pattern&gt;"} adds a cull pattern,
    /// {"remove":"&lt;pattern&gt;"} removes one, {"clear":true} clears all. A pattern may be a literal
    /// substring or a <c>*</c>/<c>?</c> glob. Affects only what the overlay draws/serves — never the game.</summary>
    private void ApplyHidden(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("clear", out var clear) && clear.ValueKind == JsonValueKind.True)
        {
            _hidden.Clear();
            return;
        }
        if (root.TryGetProperty("add", out var add) && add.ValueKind == JsonValueKind.String)
        {
            var p = add.GetString();
            if (!string.IsNullOrWhiteSpace(p)) _hidden.Add(p);
        }
        if (root.TryGetProperty("remove", out var remove) && remove.ValueKind == JsonValueKind.String)
        {
            var p = remove.GetString();
            if (!string.IsNullOrWhiteSpace(p)) _hidden.Remove(p);
        }
    }

    private static string? Str(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string SanitizeColor(string? c)
        => c != null && HexColor.IsMatch(c) ? c.ToUpperInvariant() : "#FFFFFF";

    private static string SanitizeShape(string? s)
        => IconLibrary.Canonical(s ?? "") ?? "Diamond";

    private static float SanitizeSize(JsonElement o, float fallback)
        => o.TryGetProperty("size", out var v) && TryFloat(v, out var f) ? Math.Clamp(f, 0.5f, 40f) : fallback;

    /// <summary>Replace the entire ordered display ruleset from a POST <c>{"rules":[...]}</c> — the
    /// dashboard owns the array and re-posts it on every edit (add / remove / reorder / toggle / field
    /// change), the same whole-object pattern <c>styles</c> uses. Each rule is sanitized. Also accepts
    /// <c>{"clear":true}</c>. Render-only — never touches the game.</summary>
    private void ApplyDisplayRules(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("clear", out var cl) && TryBool(cl, out var c) && c)
        {
            _displayRules.Replace(Array.Empty<DisplayRule>());
            return;
        }
        if (!root.TryGetProperty("rules", out var arr) || arr.ValueKind != JsonValueKind.Array) return;

        var list = JsonSerializer.Deserialize<List<DisplayRule>>(arr.GetRawText(), Json) ?? new();
        if (list.Count > 300) list = list.GetRange(0, 300); // sanity cap
        foreach (var r in list) SanitizeRule(r);
        _displayRules.Replace(list);
    }

    private object BuildZoneTypes(RadarState s)
    {
        var areaCode = s.AreaCode;
        var importantOnly = _settings.ImportantOnly;
        var entities = s.Entities;
        if (entities.Count == 0)
            return new { areaCode, importantOnly, empty = true, tiers = Array.Empty<object>() };

        var byTier = new Dictionary<EntityImportance, Dictionary<string, (string label, int count, Poe2Live.EntityDot sample)>>();
        foreach (var e in entities)
        {
            var globalRule = _ruleEngine.ResolveGlobal(e, entities);
            var tier = EntityImportanceHelper.Classify(e, _settings.Styles, globalRule);
            if (importantOnly && EntityImportanceHelper.IsTrash(tier)) continue;

            var token = EntityDisplayHelper.TypeToken(e.Metadata);
            if (token.Length == 0) continue;

            if (!byTier.TryGetValue(tier, out var bucket))
                byTier[tier] = bucket = new Dictionary<string, (string, int, Poe2Live.EntityDot)>(StringComparer.Ordinal);
            var label = EntityDisplayHelper.FormatEntityLabel(e, globalRule, entities, areaCode);
            if (label.Length == 0) label = token;

            if (bucket.TryGetValue(token, out var g))
                bucket[token] = (g.label, g.count + 1, g.sample);
            else
                bucket[token] = (label, 1, e);
        }

        var tiers = new List<object>();
        foreach (var tier in EntityImportanceHelper.DisplayOrder)
        {
            if (importantOnly && EntityImportanceHelper.IsTrash(tier)) continue;
            if (!byTier.TryGetValue(tier, out var bucket) || bucket.Count == 0) continue;

            var ruleNames = EntityImportanceHelper.RuleNamesForTier(tier);
            var (groupShow, groupNav) = GroupRuleState(ruleNames);
            var tierCount = bucket.Values.Sum(v => v.count);

            var types = bucket
                .Select(kv =>
                {
                    var token = kv.Key;
                    var (label, count, sample) = kv.Value;
                    var merged = _ruleEngine.Resolve(sample, areaCode, importantOnly, entities);
                    var rawHide = merged is { Hide: true };
                    var rawNav = merged?.Navigable ?? false;
                    var hasDisplayRule = TypeDisplayRulePromoter.FindRuleIndex(_displayRules.All, token) >= 0;
                    return new
                    {
                        token,
                        label,
                        count,
                        show = !rawHide,
                        nav = !rawHide && rawNav,
                        hasZoneOverride = _zoneOverrides.HasOverride(areaCode, token),
                        hasDisplayRule,
                    };
                })
                .OrderByDescending(t => t.count)
                .ThenBy(t => t.label, StringComparer.OrdinalIgnoreCase)
                .ToList();

            tiers.Add(new
            {
                tier = tier.ToString(),
                label = EntityImportanceHelper.TierLabel(tier),
                count = tierCount,
                ruleNames,
                groupShow,
                groupNav,
                types,
            });
        }

        return new { areaCode, importantOnly, empty = false, tiers };
    }

    private (bool shown, bool nav) GroupRuleState(IReadOnlyList<string> names)
    {
        if (names.Count == 0) return (true, false);

        var matched = _displayRules.All.Where(r => names.Contains(r.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        if (matched.Count == 0)
            return (true, EntityImportanceHelper.IsNavDefault(EntityImportance.Mechanic));

        return (matched.All(r => !r.Hide), matched.All(r => r.Navigable));
    }

    private void ApplyZoneTypeToggle(RadarState s, string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        var token = root.TryGetProperty("token", out var tv) ? tv.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(token)) return;

        var areaCode = s.AreaCode;
        if (string.IsNullOrEmpty(areaCode)) return;

        Poe2Live.EntityDot? sample = null;
        foreach (var e in s.Entities)
        {
            if (string.Equals(EntityDisplayHelper.TypeToken(e.Metadata), token, StringComparison.Ordinal))
            {
                sample = e;
                break;
            }
        }
        if (sample is null) return;
        var ent = sample.Value;

        var globalRule = _ruleEngine.ResolveGlobal(ent, s.Entities);
        var merged = _ruleEngine.Resolve(ent, areaCode, _settings.ImportantOnly, s.Entities);
        var rawHide = merged is { Hide: true };
        var rawNav = merged?.Navigable ?? false;

        var hide = rawHide;
        var navigable = rawNav;
        if (root.TryGetProperty("show", out var sv) && TryBool(sv, out var show))
            hide = !show;
        else if (root.TryGetProperty("hide", out var hv) && TryBool(hv, out var h))
            hide = h;

        if (root.TryGetProperty("nav", out var nv) && TryBool(nv, out var nav))
            navigable = nav;
        else if (root.TryGetProperty("navigable", out var ngv) && TryBool(ngv, out var ng))
            navigable = ng;

        ApplyZoneOverride(areaCode, token, hide, navigable, globalRule);
    }

    private void ApplyZoneOverride(string areaCode, string token, bool hide, bool navigable, DisplayRule? globalRule)
    {
        var globalHide = globalRule is { Hide: true };
        var globalNav = globalRule?.Navigable ?? false;
        if (hide == globalHide && navigable == globalNav)
            _zoneOverrides.ClearOverride(areaCode, token);
        else
            _zoneOverrides.SetOverride(areaCode, token, hide, navigable);
    }

    private object? ApplyZoneTypePromote(RadarState s, string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        var token = root.TryGetProperty("token", out var tv) ? tv.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(token)) return null;

        Poe2Live.EntityDot? sample = null;
        foreach (var e in s.Entities)
        {
            if (string.Equals(EntityDisplayHelper.TypeToken(e.Metadata), token, StringComparison.Ordinal))
            {
                sample = e;
                break;
            }
        }
        if (sample is null) return null;
        var ent = sample.Value;

        var areaCode = s.AreaCode;
        var merged = _ruleEngine.Resolve(ent, areaCode, _settings.ImportantOnly, s.Entities);
        var label = EntityDisplayHelper.FormatEntityLabel(ent, merged, s.Entities, areaCode);
        if (label.Length == 0) label = token;

        var (index, created) = TypeDisplayRulePromoter.Promote(
            _displayRules,
            _zoneOverrides,
            areaCode,
            token,
            ent,
            merged,
            _settings.Styles,
            label);

        return new
        {
            ok = true,
            token,
            index,
            created,
            ruleName = TypeDisplayRulePromoter.RuleNameFor(token),
            rules = _displayRules.All,
        };
    }

    private void ApplyZoneTierToggle(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        var tierName = root.TryGetProperty("tier", out var tv) ? tv.GetString() : null;
        if (string.IsNullOrEmpty(tierName) || !Enum.TryParse<EntityImportance>(tierName, ignoreCase: true, out var tier))
            return;

        var ruleNames = EntityImportanceHelper.RuleNamesForTier(tier);
        if (ruleNames.Length == 0) return;

        var (shown, nav) = GroupRuleState(ruleNames);
        var hide = !shown;
        if (root.TryGetProperty("show", out var sv) && TryBool(sv, out var show))
            hide = !show;
        else if (root.TryGetProperty("hide", out var hv) && TryBool(hv, out var h))
            hide = h;

        var navigable = nav;
        if (root.TryGetProperty("nav", out var nv) && TryBool(nv, out var n))
            navigable = n;
        else if (root.TryGetProperty("navigable", out var ngv) && TryBool(ngv, out var ng))
            navigable = ng;

        ApplyToRulesByNames(ruleNames, hide, navigable);
    }

    private void ApplyToRulesByNames(IReadOnlyList<string> names, bool hide, bool navigable)
    {
        if (names.Count == 0) return;

        var all = _displayRules.All.ToList();
        var nameSet = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var changed = false;
        for (var i = 0; i < all.Count; i++)
        {
            if (!nameSet.Contains(all[i].Name)) continue;
            all[i].Hide = hide;
            all[i].Navigable = navigable;
            changed = true;
        }
        if (changed) _displayRules.Replace(all);
    }

    // Valid rule categories: the entity categories plus the pseudo-category "Tile" (matches terrain
    // tiles by path instead of an entity).
    private static readonly string[] CategoryNames = Enum.GetNames<Poe2Live.EntityCategory>().Append("Tile").ToArray();

    /// <summary>Clamp/validate a posted rule in place: known icon shape, #RRGGBB color, 0..1 opacity,
    /// size 0.5..40, valid category names, valid condition enums (else null = "any"), trimmed text.</summary>
    private static void SanitizeRule(DisplayRule r)
    {
        r.Name = (r.Name ?? "").Trim();
        if (r.Name.Length > 60) r.Name = r.Name[..60];
        r.Categories = (r.Categories ?? new())
            .Select(c => CategoryNames.FirstOrDefault(n => string.Equals(n, c, StringComparison.OrdinalIgnoreCase)))
            .Where(c => c != null).Select(c => c!).Distinct().ToList();
        r.Match = (r.Match ?? new()).Select(m => (m ?? "").Trim()).Where(m => m.Length > 0).Take(32).ToList();
        r.Rarity    = OneOf(r.Rarity, "Normal", "Magic", "Rare", "Unique");
        r.Reaction  = OneOf(r.Reaction, "Hostile", "Friendly");
        r.Life      = OneOf(r.Life, "Alive", "Dead");
        r.Chest     = OneOf(r.Chest, "Opened", "Unopened");
        r.Poi       = OneOf(r.Poi, "Yes", "No");
        r.Shape = SanitizeShape(r.Shape);
        r.Color = SanitizeColor(r.Color);
        r.Opacity = Math.Clamp(r.Opacity, 0f, 1f);
        r.Size = Math.Clamp(r.Size, 0.5f, 40f);
        r.Sprite = SanitizeSprite(r.Sprite);
        r.Label = string.IsNullOrWhiteSpace(r.Label) ? null : r.Label.Trim();
        if (r.Label is { Length: > 60 }) r.Label = r.Label[..60];
    }

    private static string? OneOf(string? v, params string[] allowed)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        foreach (var a in allowed) if (string.Equals(v, a, StringComparison.OrdinalIgnoreCase)) return a;
        return null;
    }

    /// <summary>Apply a Landmarks-tab command to the curated-label overlay:
    /// <list type="bullet">
    /// <item>{"set":{area,pattern,label}} — add / rename (string label) or suppress (null/blank label)</item>
    /// <item>{"remove":{area,pattern}} — delete the user entry (reverts to the baked label, if any)</item>
    /// <item>{"import":{area:{pattern:label|null}}} — replace the whole user overlay</item>
    /// </list>
    /// Edits curated labels only — never the game.</summary>
    private void ApplyLandmarks(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("import", out var imp) && imp.ValueKind == JsonValueKind.Object)
        {
            try { _landmarkStore.Import(JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string?>>>(imp.GetRawText())); }
            catch { /* ignore malformed import */ }
            return;
        }
        if (root.TryGetProperty("set", out var set) && set.ValueKind == JsonValueKind.Object)
        {
            var area = Str(set, "area"); var pattern = Str(set, "pattern");
            var label = set.TryGetProperty("label", out var lv) && lv.ValueKind == JsonValueKind.String ? lv.GetString() : null;
            label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();   // blank → suppress
            if (!string.IsNullOrWhiteSpace(area) && !string.IsNullOrWhiteSpace(pattern))
                _landmarkStore.Set(area!.Trim(), pattern!.Trim(), label);
        }
        if (root.TryGetProperty("remove", out var rem) && rem.ValueKind == JsonValueKind.Object)
        {
            var area = Str(rem, "area"); var pattern = Str(rem, "pattern");
            if (!string.IsNullOrWhiteSpace(area) && !string.IsNullOrWhiteSpace(pattern))
                _landmarkStore.Remove(area!.Trim(), pattern!.Trim());
        }
    }

    private static bool TryBool(JsonElement e, out bool v)
    {
        if (e.ValueKind == JsonValueKind.True) { v = true; return true; }
        if (e.ValueKind == JsonValueKind.False) { v = false; return true; }
        v = false; return false;
    }

    private static bool TryFloat(JsonElement e, out float v)
    {
        if (e.ValueKind == JsonValueKind.Number && e.TryGetSingle(out v)) return true;
        v = 0f; return false;
    }

    private static int ClampHotkey(int code) => Math.Clamp(code, 0, 0x1FFFF);

    private static bool TryInt(JsonElement e, out int v)
    {
        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out v)) return true;
        v = 0; return false;
    }


    private static bool IsLoopbackHost(HttpListenerRequest req)
    {
        var host = req.UserHostName; // includes port, e.g. "localhost:7777"
        if (string.IsNullOrEmpty(host)) return false;
        var name = host.Split(':')[0];
        return name is "localhost" or "127.0.0.1" or "[::1]" or "::1";
    }

    private static string ReadBody(HttpListenerContext ctx)
    {
        using var r = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
        return r.ReadToEnd();
    }

    private static float Dist(System.Numerics.Vector2 a, System.Numerics.Vector2 b)
        => (a - b).Length();

    private static void Write(HttpListenerContext ctx, int status, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        // Read-only API: no Access-Control-Allow-Origin header, so a browser on another origin
        // cannot read these responses. The dashboard is served same-origin from "/".
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Close();
    }

    private static void WriteHtml(HttpListenerContext ctx, string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Close();
    }

    private static void WriteBytes(HttpListenerContext ctx, int status, string contentType, byte[] bytes)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Close();
    }

    private static void TryWrite(HttpListenerContext ctx, int status, string body)
    {
        try { Write(ctx, status, body); } catch { /* client gone */ }
    }

    private static string[]? _dbCache;

    private static string[] LoadEntityDatabase()
    {
        if (_dbCache != null) return _dbCache;
        try
        {
            var asm = typeof(ApiServer).Assembly;
            var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.Contains("entity_database"));
            if (name == null) return _dbCache = [];
            using var stream = asm.GetManifestResourceStream(name)!;
            _dbCache = JsonSerializer.Deserialize<string[]>(stream) ?? [];
        }
        catch { _dbCache = []; }
        return _dbCache;
    }

    public void Dispose()
    {
        _running = false;
        try { _listener.Stop(); } catch { }
        _listener.Close();
    }
}

/// <summary>Immutable snapshot published by the tick loop for the API to serve.</summary>
public sealed record RadarState(
    bool InGame,
    uint AreaHash,
    int AreaLevel,
    bool MapVisible,
    float Zoom,
    System.Numerics.Vector2 Player,
    IReadOnlyList<Poe2Live.EntityDot> Entities,
    IReadOnlyList<Poe2Live.Landmark> Landmarks,
    float HpPct,
    float ManaPct,
    float EsPct,
    bool AutoFlask,
    string FlaskNote,
    string AreaCode,
    int CharLevel,
    PerfSnapshot Perf,
    string MapDiag = "",
    bool MiniMapVisible = false,
    bool MiniMapRect = false,
    float MiniMapW = 0f,
    float MiniMapH = 0f,
    bool GameFocused = false,
    bool OverlayActive = false,
    int OverlayW = 0,
    int OverlayH = 0,
    nint GameHwnd = 0,
    int PathTargetCount = 0,
    bool PathLayersEnabled = false,
    bool CameraMatrixOk = false,
    string PathDiag = "",
    bool AtlasOpen = false,
    bool AtlasRitualLineActive = false,
    int AtlasRitualChoiceCount = 0,
    int AtlasRitualCompleteLineCount = 0,
    string AtlasRitualDiagnostic = "atlas closed")
{
    public static readonly RadarState Empty =
        new(false, 0, 0, false, 0, System.Numerics.Vector2.Zero,
            Array.Empty<Poe2Live.EntityDot>(), Array.Empty<Poe2Live.Landmark>(), 100, 100, 100, false, "", "", 0,
            PerfSnapshot.Empty);
}
