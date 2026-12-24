# POE2Radar

An external, mostly read-only **map/radar overlay for Path of Exile 2**.

It attaches to the PoE2 client, reads game state directly out of process memory (no injection, no
hooks), and draws a terrain + entity overlay on top of the game's map — plus an optional auto-flask
quality-of-life feature.

> ⚠️ **Use at your own risk.** This reads another process's memory and can send keystrokes to the
> game. Automating input may violate Path of Exile's Terms of Service and could put your account at
> risk. This is a personal/educational tool — you are responsible for how you use it.

## Features

- **Map overlay** — when the in-game map is open, draws the walkable-terrain mask + entity dots,
  projected player-centered onto the game's map.
- **Entity radar** — alive enemies (red), NPCs, chests, area transitions, other players, and
  **POIs** (anything the game flags with a minimap icon) shown with a ring.
- **Tile landmarks** — static features pulled from terrain tile data (boss arenas, area
  transitions, …), shown the moment you enter an area, with community-curated friendly names.
- **Navigation** — pick any landmark, POI, or entity as a destination and the overlay draws a
  smoothed A* route to it: on the in-game map when it's open, or as waypoints on the world ground
  when it's closed. Multi-select (each route its own color). Auto-nav patterns (e.g. the expedition
  encounter) re-acquire their target automatically in each new zone.
- **Campaign Helper (Acts I–IV + Interludes)** — all 333 source checklist rows are normalized into
  atomic objectives. The compact draggable widget mirrors the source guide's readable zone checklist,
  with OPTIONAL and reward tags, while its full guide browser covers every act, repeated town visit,
  interlude, note, reward summary, and objective. Switch between Required Only and Full Clear, mark a
  zone's required steps, check/undo individual steps, reset an act or the entire character, and
  import the source website's export codes or use POE2Radar's identity-free export. Progress remains
  private per character. Conservative automatic checkmarks and a dedicated gold A* route do not
  consume the eight normal navigation slots. Interludes default to 5.3 → 5.1 → 5.2, adapt to the
  branch entered, and resume the remainder. Exact live-validated targets receive markers; unvalidated
  spatial steps deliberately remain text guidance until captured by the campaign survey tool.
- **Sekhema Helper** — scores the Trial's layered room graph with tunable Default/No-Hit profiles,
  live defence/resource-aware weights, and highlights the best route on the floor map. It also marks
  active portals/levers, prioritizes final-room chests against the live key budget, and draws an
  optional walkable A* collection route through active death crystals.
- **Auto-flask** (opt-in input) — presses the life/mana flask key below a HP/mana threshold.
  Hard-gated: only when PoE2 is the foreground window, with cooldowns and an **F8 kill-switch**.
- **Pickup Helper** (opt-in input) — assist, hover-and-hold, nearby-and-hold, and press-once automatic
  modes driven by labels that the active in-game loot filter actually shows. Supports keyboard or
  XInput activation, blocks on game panels/focus loss/controller disconnect, and confirms each pickup
  before continuing. Automatic mode reacquires moving labels after harmless misses and applies bounded
  per-item backoff instead of stopping or click-spamming loot left behind. Optional allow, deny, and
  ordered-priority fragments further narrow visible loot; equippable gear remains blocked by default.
- **Waystone Alchemy** — controller-aware crafting guidance for Alchemy, Identification, Regal,
  Exalted, Corruption, and Distilled Paranoia workflows. Optional AUTO mode applies supported currency
  actions with foreground/UI gates and validates game state after every action; MANUAL mode only guides.
- **Amanamu Void Alert** — detects rare/unique Lightless Well monsters in Abyss content, marks
  inside-cloud immunity in purple and outside-cloud vulnerability in green, and draws optional map
  markers, world labels, circles, and off-screen arrows. Discovery reads are Abyss-gated and bounded.
- **Map content** — icons for what a map holds as soon as you enter it (Breach, Abyss, Ritual, Runestones,
  Essences, Azmeri spirits, supplies), and the Breach and Abyss pits on the map with paths before you are near.
- **Monster health bars** — above each monster's head, updated every frame, with the life left as a number on rare and
  unique monsters. Sizes and colors can be changed.
- **Ritual wisp range and culling** — a circle on the ground around each ritual wisp, and marked health bars on
  monsters that a Culling Strike would kill.
- **Web dashboard** (`http://localhost:7777`, or **F12** in-game) — a local control panel: a
  searchable list of every entity/landmark you can click to navigate to, plus a settings tab
  (radar display toggles, monster HP-bar visibility, map calibration, auto-flask tuning). Served
  same-origin only; setting/navigation writes are loopback-gated. Read endpoints: `GET /state`,
  `/entities`, `/landmarks`.

## Download (no build required)

Grab the latest **`POE2Radar-vX.Y.Z-win-x64.zip`** from the
[Releases page](https://github.com/FurkanCodes/POE2Radar/releases), unzip, and run `AppHost.exe`
**as Administrator** (reading another process's memory requires it) with PoE2 already running.
The build is self-contained — no .NET install needed.

### After a game patch

If the radar stops working after PoE2 updates, you usually don't need to wait for a new release:

1. Load into a zone or your hideout.
2. Run **`OffsetFinder.exe`** (in the same folder, as Administrator). It scans by itself, saves the
   result, and a running overlay uses it within a second. No restart needed.
3. Some offsets can only be checked while the thing is on screen: the Atlas, a ritual reward window, a
   Sekhema trial, a monolith, monsters. The window lists what is still missing. Tick **Keep scanning
   while I play** and it adds them as you come across them.

This writes `config/offsets.json`, which holds the offsets of every feature. The overlay only uses it
for the exact game build it was made on, so an old file does no harm after the next patch. Delete it to
go back to the built-in offsets.

Notes:
- Windows SmartScreen may warn about an unsigned exe (expected for a community tool) — "More info →
  Run anyway".
- Antivirus may flag it because it reads game memory and (optionally) sends keystrokes; that's
  inherent to what the tool does.

## Build from source

Requires the **.NET 10 SDK**, Windows x64.

**Development** (fast iteration while coding):

```
dotnet build POE2Radar.slnx
# launch with PoE2 already running and you in a zone:
src\POE2Radar.Overlay\bin\Debug\net10.0-windows\POE2Radar.Overlay.exe
```

Use `-c Release` for a local optimized build in `bin\Release\...`. Dev output is for testing only — it does not bundle the full release asset layout.

**Shipping a release** (self-contained distributable with textures, icons, and docs):

```
./release.ps1
# or pin an explicit version:
./release.ps1 -Version 0.16.3
```

On Windows, double-click **`release.bat`** instead of `release.ps1` — the console stays open so you can read errors. From a terminal, either command works.

It runs the tests, builds both apps, writes the folder `release/POE2Radar-vX.Y.Z-win-x64/` with a zip
and SHA-256 file beside it, then unpacks that zip and starts both apps. Any failure stops the release.
`AppHost.exe --self-test report.txt` runs the same start check by hand.

```
AppHost.exe
OffsetFinder.exe
Overlay/icons.png
Overlay/Textures/full_bar.png, hollow_bar.png
icons/*.svg
config/          (shipped defaults: settings, display rules, watched/hidden entities)
README.md, LICENSE, VERSION.txt
```

`cache/` and `logs/` are created at runtime on first use. Shipped `config/` comes from
`src/POE2Radar.Overlay/Config/Defaults/` — edit those files (or re-copy from a tuned local build)
when you want new installs to start with different defaults. `publish.ps1` is a thin wrapper around
`release.ps1` for backward compatibility.

To publish: set `<Version>` in `POE2Radar.Overlay.csproj`, commit, and push the matching tag
(`v0.16.3` for version `0.16.3`). GitHub Actions runs the same script and creates the release only if
the tag matches and every check passes. Pushes to `main` and pull requests get the same checks.

Reading another process generally requires running the overlay **as Administrator**.

To **exit**: right-click the **POE2Radar system-tray icon → Exit**, or press **F9** (or close the
console window).

Hotkeys: **F8** toggles auto-flask; **F9** quits; **F11** opens the classic Windows settings
console; **F12** opens the web dashboard; **F6** routes to the nearest landmark/POI and **F7**
clears routes. The WinForms console groups each plugin into collapsible, explained sections, saves
live edits automatically, and keeps the prior advanced ImGui editor available as a compatibility
fallback for specialist controls.

## Architecture

Three projects:

- `src/POE2Radar.Core` — memory plumbing (`OpenProcess` + `ReadProcessMemory`), the PoE2 offset
  table (`Game/Poe2Offsets.cs`), and the live read layer (`Game/Poe2Live.cs`).
- `src/POE2Radar.Overlay` — the radar `.exe`: attaches, AOB-resolves the game roots, runs the tick
  loop, renders the Direct2D overlay, serves the API, and (opt-in) drives auto-flask input.
- `src/POE2Radar.Research` — dev-time offset discovery/validation tools (AOB scan, HP value-scan,
  entity/tile/UI probes, an area-change watcher). Never linked into the overlay binary.

Campaign development uses `--campaign-validate`, `--campaign-import <guide.html>`, and
`--campaign-survey [--objective <stable-id>] [--save <capture.json>]`. The survey reads the same raw
entity/icon/landmark snapshots as the overlay and never uses fuzzy runtime names.

## Offsets & patches

PoE2 memory offsets drift with game patches. Validated offsets live in `Game/Poe2Offsets.cs`
(each marked `✓` when confirmed live). After a patch that breaks reads, run the Offset Finder: start
`POE2Radar.Research` without arguments for the window, or use the console:

```
POE2Radar.Research --offset-finder                      # scan and report
POE2Radar.Research --offset-finder --write-source src/POE2Radar.Core/Game/Poe2Offsets.cs
POE2Radar.Research --offset-finder --simulate-patch     # check the finder itself on a known-good build
```

It recognises each offset by what the data looks like, and says so when a value is only assumed
("likely"). It covers every offset in the table; what is not on screen or nearby during the scan is listed
as unchecked and keeps its built-in value.

## Credits

Originally forked from [Sikaka/POE2Radar](https://github.com/Sikaka/POE2Radar); this repository
is maintained independently at [FurkanCodes/POE2Radar](https://github.com/FurkanCodes/POE2Radar).

Memory-layout research and the AOB approach draw heavily on the open-source **GameHelper2** project
(its `GameOffsets` were the starting reference for PoE2's struct shapes). GameHelper2 is not
redistributed here; only independently re-validated offset values are recorded in this repo.

The Sekhema Helper behavior is derived from
[MordWraith/Gamehelper's SekhemaHelper](https://github.com/MordWraith/Gamehelper/tree/main/Plugins/SekhemaHelper)
under GPL-3.0. The source snapshot and license notice are bundled with the overlay output.

The Runecraft pricing and Expedition spine-planner behavior is derived from
[MordWraith/Gamehelper's RunecraftHelper](https://github.com/MordWraith/Gamehelper/tree/main/Plugins/RunecraftHelper)
under GPL-3.0, pinned to commit `7e7a23571c494090cbc6a7faafa633e17762a78d`. Its license notice is bundled
with the overlay output under `Runecraft/`.

The map projection and viewport behavior is ported from
[MordWraith/Gamehelper's Radar](https://github.com/MordWraith/Gamehelper/tree/main/Plugins/Radar)
under GPL-3.0, pinned to commit `554e8123d4997c4a5acbc8a4b19e1b585fe8b2d0`. Its license notice is bundled
with the overlay output under `Radar/`.

The map content bar, the early Breach and Abyss locations and the ritual wisp range are ported from the Radar
and RitualWispAlert plugins of the same project under GPL-3.0, commit `45aa181`. The notice under `Radar/` covers them. So does it for the Conquerors battle planner, ported from the
Conquerors plugin at the same commit; much of its look comes from Arsenic's plugin for OriathHub.

The Amanamu identifiers and user-facing behavior are informed by
[MordWraith/AmanamuVoidAlert](https://github.com/MordWraith/AmanamuVoidAlert), originally by
[1k4ru5g3](https://github.com/1k4ru5g3/AmanamuVoidAlertPlugin). POE2Radar uses an independent,
performance-gated implementation on its own external read layer.

Campaign checklist order, instructions, reward notes, and source-row provenance are adapted from
[domistae/poe2-leveling](https://github.com/domistae/poe2-leveling), pinned to commit `90739c2`,
under the MIT License (Copyright (c) 2026 domistae). POE2Radar supplies its own area-code mapping,
exact entity/icon/landmark target rules, completion safety rules, routing, and private per-character
progress engine. The upstream copyright and license notice is bundled under `Campaign/`.

## License

Original POE2Radar code is MIT — see [LICENSE](LICENSE). The integrated Sekhema Helper and Runecraft
Helper behavior is derived from GPL-3.0 source; distributions containing it must also comply with
GPL-3.0. Pinned source notices and license information are included under `SekhemaHelper/` and
`Runecraft/` in the overlay output.

The Radar map-projection and map-content ports are likewise GPL-3.0-derived; its pinned source notice is included under
`Radar/` in the overlay output.

The campaign guide content is MIT-licensed by domistae; its pinned notice is included under
`Campaign/` in the overlay output.
