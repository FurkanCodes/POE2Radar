# POE2Radar — Contributor Guide

External memory-reading **map/radar overlay for Path of Exile 2**. .NET 10, Windows, x64 only.
Reads game state out of process (no injection) and draws an overlay; an opt-in auto-flask feature
sends keystrokes. Forked from a PoE1 framework, since rewritten around the live PoE2 layout.

## Non-negotiable rules

**PoE2, not PoE1.** Offsets are PoE2-specific and drift with patches. Validated values live in
`Game/Poe2Offsets.cs` (marked `✓` when confirmed live); re-discover via the `POE2Radar.Research` probes.

**Stay external.** Memory access via `OpenProcess` + `ReadProcessMemory`. **Never** inject into the
PoE2 process — no DLL injection, no function hooking, no packet manipulation.

**Input/automation (opt-in).** The overlay may send keystrokes via `SendInput`
(`Input/SendInputNative`) for auto-flask only. Rules: foreground-gated (only when PoE2 is focused),
in-game-gated, per-action cooldowns, master kill-switch hotkey (F8). Keep automation minimal and
clearly gated — a personal QoL tool, not a headless bot.

**Offset discovery lives in Research.** The overlay just reads; reverse-engineering/probes live in
`POE2Radar.Research`. When a patch breaks reads, run the Research probes, re-validate, commit.

**Runtime offsets.** Every offset a feature uses is a `static int` in `Poe2Offsets.cs`, not a `const`, so
`Game/OffsetOverrides.cs` can load `config/offsets.json` over it (only for the exact game build it was
made on). This includes the stat ids (`Poe2.GameStatIds`). A new offset goes in that table as `static int`,
never as a number in the code, and gets a signature in the finder. The Offset Finder (`Research/OffsetFinder/`,
shipped as `OffsetFinder.exe`) scans, saves the file and merges scans of the same build; `OffsetFileWatcher`
loads it into the running overlay. Anything cached that was found with offsets must be dropped when
`OffsetOverrides.Version` changes. `--offset-finder --simulate-patch` checks the finder against the live
game. Update `ValidatedGameBuild` when re-validating the table (`--write-source` does it).

**Releases.** `release.ps1` tests, packages, and starts both apps from the finished zip. Never modify a
published exe: the single-file bundle finds its assemblies by name.

**Three-pillar layout.** Exactly three projects:
- `src/POE2Radar.Core` — memory plumbing + the PoE2 offset table + the live read layer. Read-side.
- `src/POE2Radar.Overlay` — tick loop, Direct2D overlay, HTTP API, opt-in input. The deliverable `.exe`.
- `src/POE2Radar.Research` — dev-time discovery/validation tooling. Never linked into the overlay.

## Architecture

**Entry point:** `src/POE2Radar.Overlay/Program.cs` — attach (`ProcessHandle.AttachToPoE`) →
`Bootstrap.ResolveGameStateSlot` (AOB scan for the GameState pointer, validated by a working chain)
→ `RadarApp.Run`.

**Core read layer:**
- `MemoryReader.cs`, `ProcessHandle.cs`, `Native/` — Win32 + typed reads. `AttachToPoE` lists the
  PoE2 client process names.
- `Game/Poe2Offsets.cs` — **single source of truth for all PoE2 offsets** (validated + GameHelper2-
  sourced; markers `✓` = confirmed live).
- `Game/Poe2Live.cs` — the live reader: resolves GameState → InGameState → AreaInstance →
  LocalPlayer each tick; reads player vitals, walks the entity std::maps into categorized dots
  (rarity, reaction/hostility, POI via MinimapIcon, HP), reads the walkable terrain grid, the map
  UI element (visibility/shift/zoom), tile landmarks, and area/character info. Caches per-entity
  component addresses; cache key is the AreaInstance address (invalidates on zone change).
- `Game/GameStructs.cs` — blittable structs (`StdVector`, `Vector2/3`, `VitalStruct`).
- `Game/AobScanner.cs` + `AobPatterns.cs` — pattern scan for the GameState global slot.
- `Game/LifeValidator.cs` — value-scan to find the Life component by HP (Research `--hp`).
- `Pathfinding/MapProjection.cs` + `GridConstants.cs` — isometric grid→screen projection and the
  grid↔world scale (250/23 ≈ 10.87).

**Overlay** (`src/POE2Radar.Overlay/`):
- `RadarApp.cs` — tick loop. Render rate (~144 Hz): live player + render. World rate (~30 Hz):
  refresh entities/terrain/landmarks. Publishes a `RadarState` for the API; runs auto-flask.
- `Overlay/OverlayWindow.cs` — per-pixel-alpha layered window (`UpdateLayeredWindow`), tracks the
  game window. `Overlay/OverlayRenderer.cs` — Direct2D: terrain bitmap + entity dots + landmark
  markers + world-space HP bars + player blip + HUD. Drawn only when PoE2 is focused. Icon
  shape/color/opacity/size per item, metadata-matched "mechanic" overrides, and HP-bar geometry are
  config-driven via `RadarSettings.Styles` / `.HpBars` (defaults mirror the old hardcoded look) and
  editable live in the Console Settings tab. HP-bar rarity is signaled by scaling border weight.
  Icon *shapes* are named SVGs from `Overlay/IconLibrary.cs` — built-in set materialized to an
  `icons/` folder next to the exe on first run (sibling of `config/`); any `*.svg` dropped there
  (single/multi `<path>`) overrides a built-in or adds a new icon. `Overlay/SvgPath.cs` parses each
  path `d` (M/L/H/V/C/S/Q/T/Z + A→cubic) into figures the renderer normalizes (viewBox→unit) and
  caches as an `ID2D1PathGeometry` per name.
- `Overlay/TerrainBitmap.cs` — bakes the walkable grid into a bitmap, rebuilt per area.
- `Web/ApiServer.cs` — read-only HTTP API on `localhost:7777` (`/state`, `/entities`, `/landmarks`,
  `/api/icons` — the icon library for the dashboard's SVG-preview shape pickers).
- `Input/SendInputNative.cs` — scancode `SendInput` for auto-flask.

**Research** (`src/POE2Radar.Research/Program.cs`) — probes: `--hp` (value-scan), `--vitals`
(dump the local player's Life component — what the configured Health/Mana/ES offsets read + every
valid VitalStruct in the component; the per-patch re-validation for the auto-flask pools), `--chain`,
`--entity`, `--find`/`--find-entities`/`--find-terrain`/`--find-map`, `--tiles`, `--rarity`,
`--info`, `--watch` (area-change logger), `--dump`, `--presence` (walk-stable before/after diff to
find a buffed scalar), `--devtree` (browser-based live memory/UI/entity explorer at
`localhost:7778` — `DevTree/DevTreeServer.cs` + `DevTreeHtml.cs`; the PoE2 stand-in for ExileApi's
DevTree), and `--atlas-probe` (one-shot ATLAS PROJECTION recovery/validation — run with the Atlas map
open after a patch: re-locates the node class + canvas, validates every offset (PASS/⚠DRIFT), and prints
the derived projection + paste-ready offsets; the `--atlas-{xform,canvas,nodes2,readnodes,corr}` probes
remain for deep re-discovery), and `--atlas-graph` (validates the node GRAPH — per-node grid coords
`AtlasNode.GridPos +0x348` + the connection-edge `StdVector` `AtlasGraph.ConnectionsVec` on the canvas
`+0x648`; brute-scans for both so it self-heals on drift — the basis for node-to-node atlas pathfinding).

**Atlas overlay projection** (✓ live, pan + zoom): atlas nodes are UiElements; a node's screen pos is
`screen = (UIscale × zoom) × relPos + offset` — relPos `+0x100` (read live; PAN is baked in), zoom =
node/canvas scale `+0x118` (read live), UIscale = winH/1600, offset calibrated once (F10/F11). NOT a
perspective homography. Calibration is a scale+translate RANSAC fit (`AtlasHomography`); the linear part
is rescaled by liveZoom/calibZoom each frame. See `resources/atlas-research-notes.md` "FULLY SOLVED".

## Key facts (validated live; re-verify per patch)

- Chain: AOB "Game States" → GameState → InGameState (active state) → `AreaInstance @ +0x2A0` →
  `LocalPlayer @ +0x5E8`.
- AreaInstance: AreaInfo `+0xA8` (code), AreaLevel `+0xD0`, AreaHash `+0x12C`, AwakeEntities std::map
  `+0x750` / Sleeping `+0x760`, TerrainStruct `+0x940` (walkable `+0xD0`, BytesPerRow `+0x130`).
- Entity: Details `+0x08`, ComponentList `+0x10`; component map via ComponentLookUp StdBucket.
  Rarity = ObjectMagicProperties `+0x144`; hostility = Positioned.Reaction `+0x1E0` (friendly = bit
  pattern `(b&0x7F)==1`); grid = Render world `+0x138` / 10.87; Life HP `+0x1B0` / Mana `+0x208` / ES
  `+0x248`; Player name `+0x1B0`, level `+0x20C`.
- Map UI: UiRoot `InGameState +0x318`; UiElement Self `+0x08`, Children `+0x10`, Flags `+0x168`
  (visible = bit `0x0B`); MapUiElement Shift `+0x350`, DefaultShift `+0x358` (= (0,-20)), Zoom `+0x394` (not `+0x390`).
- Ground height: `Game/TerrainHeights.cs` decodes it per grid cell from the terrain tiles. Use it for anything
  that has no object on it; objects and the player have a live `Render.TerrainHeight +0x1B0`. `TerrainTextureCache` bakes
  the height into the outline (bump `CacheFormatVersion` when the image changes).
- Map icons: `Overlay/icons.png` is the game's own sheet (`art/2dart/minimap/player.dds`), and `Overlay/icon-names.txt` is the
  `minimapicons` table in the same order (line number = cell). `EntityDot.GameIcon` is the id the game uses. Update both together.
- Conquerors supplies: `Game/SuppliesFinder.cs` finds them from the room's decorations in the sleeping entities (`Animated +0x440`).
- Map content: `Game/MapContentFinder.cs` tells what a map holds from the area's stats (`AreaInstance.AreaStats +0x148`) and estimates the Breach
  (3x3 block of `BreachTiles.txt` tiles) and Abyss pits (rings of rubble) before the game sends them. Ported from GameHelper's Radar (GPL-3.0).
- Decorations the game has not drawn yet have a Render position of 0,0; `Positioned.GridPosition +0x44C` is always right.
- Life, mana and shield blocks are recognized by their pointer back to the Life component (`Vital.LifePtr`), never by their numbers: life can
  overflow its maximum (4025 of 2707) and maximum mana can be 0. The loot picker and auto-flask depend on it.
- Radar paths: `Pathfinding/RouteField.cs` stores the cost to a target for every walkable cell once; a new line from any position is then a
  walk downhill (<1 ms). `PathPlanner` keeps up to 12 targets per area; cells near walls cost more. `AStar` is only used by Sekhema.
- Path colors and the path on/off list go by content, not by rule: `Config/PathContent.cs` (colors the user picked: `RadarSettings.PathColors`).
- Ground path: `Overlay/Navigation/GroundPath.cs` keeps the line fixed on the ground and replaces it only on a real change; never draw a fresh
  route per tick.
- Routes that share a way: `Navigation/PathLanes.cs` puts them side by side on map and minimap. On the ground a shared way is drawn once.
- No text on the ground path: names there visibly jittered while running and were removed (2026-12-23).
- Smooth motion: `ImGuiRadarOverlay.Motion.cs` reads camera and player right before each frame and paces frames to the screen's refresh rate
  while the view moves (own limiter; VSync fell to 40 fps next to the game). Place labels with `SteadyLabels`, draw their text with
  `AddTextExact`, and smooth positions on the ground or map, never on the screen.
- Stutter while the game uses the graphics card fully: any other program then gets a turn only about every 28 ms (measured with an empty window;
  swap chain type, VSync, frame latency and GPU priority made no difference). Only a frame limit in the game can leave room. `/state` `perf.late` counts late frames.
- Monsters: the server only sends those near the player, so `Overlay/MonsterMemory.cs` remembers the ones left behind (map and minimap
  only, never paths). Per-rarity switches: `RadarSettings.Show{Normal,Magic,Rare,Unique}Monsters`; `ImportantOnly` no longer hides enemies.
- Prices: one shared list for stash, loot, ritual and runecraft (`RadarSettings.Pricing`, `RadarApp.Pricing.cs`); the league comes from the
  game (`ServerData.League`). Never fall back to a hard-coded league: old leagues still return old prices.
- Stash/inventory item positions: `Game/ItemSlotGeometry.cs`. In special stash tabs the tile's own position is wrong (one slot width per item
  before it); its parent, the slot frame, is right. Scrolling tabs keep the scroll on the visible area (`UiElement.ScrollOffset`).
- Stat ids: `Poe2.GameStatIds` (row in the stats table + 1), found by name: an item modifier's row links to a stats row, and from there
  the whole table can be walked (0x6A bytes per row, first field = pointer to the name). They move with every patch that adds stats.
  `Resources/atlas2_ritualmods.json` holds the name next to each row (without the + 1); `offsets.json` `statRows` overrides the rows.
- Map and minimap show icons only; names are opt-in (`RadarSettings.ShowMapNames`). Monsters and players move at frame rate: the world
  reader hands over entity + Render address, `Poe2Live.ReadPosition` reads the place right before drawing. The world rate only decides who is listed.
- Settings window frame, page list and page icons: `Overlay/ImGuiRadarOverlay.SettingsLook.cs`. Atlas pictures are PNGs in `Overlay/AtlasContentIcons`.
- Radar icons: color `#FFFFFF` = the sprite's own art; any other color tints a grey copy of the sheet.
- Atlas page: `UiRootStruct.WorldMapPanelPtr` -> child 0 (pages) -> child 6. The nodes exist even while it is closed; act pages and an empty list
  have the same flags, so it only counts as open while that page itself is visible. Fog pieces (`Tower_Reveal`, more of them than nodes) also look
  like nodes: a node is what leads to a map code.
- Atlas content (`Poe2Atlas.ResolveTags`) joins `AtlasNode.ContentVec` (1-byte rows of the content table; icon id = row + 100), `StatVec`, the
  headline and the icons. Icons only exist for nodes on screen and corruption (icon id 1000) may show nowhere else, so seen icons are remembered.
  Names: `atlas_mapcontent.json` by the game's own `id`, else from the game's table. "Corrupted Nexus" is derived: corruption + strong boss.
- Every content has a switch in the built-in route group "Map content" (`RadarSettings.AddMissingAtlasContent` adds new ones to existing configs).
- Atlas Focus buttons (`RadarApp.AtlasFocus.cs`): the only way to move the Atlas from outside is a mouse drag. One click = one move, measured after each
  drag, game in front only, and it stops when the user moves the mouse or presses Escape. A press must never land on a map (`AtlasPan`).
- Loot Value (`RadarApp.LootValue.cs`): the price belongs to the game's own label on the ground, matched by name and place; labels sit in one shared
  list and hidden ones (loot filter) stay in it without the visible bit. The label's place is read right before each frame.
- Farming statistics (`Farming/FarmHistory.cs`, `RadarApp.FarmStats.cs`): one JSON line per endgame map in `config/farm_runs.jsonl`, written every 30 s and on
  leaving; the last line of an id counts. The zone list gives endgame maps an act number too, so campaign areas are told by their code (`G1_`, `C_G1_`, `P1_`).
- Conquerors battle planner: `Poe2Live.Conquerors.cs` reads the battle on the world map, `Game/Conquerors/` rates and searches formations (ported from
  GameHelper, GPL-3.0). Battles on the Atlas are read from the map's details panel (`ReadAtlasBattle`, not in GameHelper) and have no mission row. Front row is slots 0..3, back row 4..7. The reserves only load once the army window was opened.
- **Still TBD:** friendly area Name string.

## Dependencies
- `Vortice.Direct2D1` (overlay rendering). Targets `net10.0-windows`, x64.
