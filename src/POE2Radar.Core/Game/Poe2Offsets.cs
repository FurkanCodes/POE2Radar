namespace POE2Radar.Core.Game;

/// <summary>
/// PoE2 memory offsets — the going-forward source of truth, sourced from the GameHelper2
/// <c>GameOffsets/</c> dump and validated against the live client where marked ✓.
///
/// <para>This is separate from the legacy PoE1-shaped <see cref="KnownOffsets"/> (which the
/// overlay still references and which is being migrated). As each PoE2 structure is validated
/// here, the corresponding overlay reader is rechained to use it.</para>
///
/// Unofficial cross-ref after patches: https://github.com/imkk000/poe2-offsets (validate via Research, do not copy blindly).
///
/// Markers: ✓ = confirmed against live PoE2; (GH2) = from GameHelper2, not yet live-checked;
/// ✗ = transcribed from a third-party IDA dump (a private fork), NOT yet validated against our
/// live client and NOT yet wired into any read path. Validate via the Research probes before using
/// any ✗ offset — patch drift means these may be wrong for the current build.
/// </summary>
public static class Poe2
{
    /// <summary>Client build this table was validated on (<see cref="OffsetOverrides.ReadGameBuild"/>).</summary>
    public const string ValidatedGameBuild = "6B2C4E60-05406000";

    /// <summary>Tile→world = 250, tile→grid = 23 ⇒ world/grid ratio ≈ 10.8696. ✓</summary>
    public const float WorldToGridRatio = 250f / 23f;

    /// <summary>Conservative network-bubble radius in grid units (GH2 uses 150). </summary>
    public const int NetworkBubbleGrid = 150;

    /// <summary>
    /// GameState root — found via the "Game States" AOB pattern (<see cref="AobPatterns"/>).
    /// Holds the array of game-state slots; one of them is InGameState.
    /// </summary>
    public static class GameState
    {
        public static int CurrentStatePtr = 0x08;  // (GH2) StdVector — current state
        public static int States          = 0x48;  // (GH2) inline array of 12 × StdTuple2D<IntPtr> (16 bytes each)
        public static int StateSlotStride = 0x10;   // each slot is StdTuple2D<IntPtr> (ptr + extra)
        public const int StateSlotCount  = 12;
    }

    /// <summary>
    /// InGameState. Resolve it from <c>GameState.CurrentStatePtr</c> (StdVector @ +0x08): the
    /// vector's first element is the active state pointer when in-game. ✓ (matches States[] slot).
    /// </summary>
    public static class InGameState
    {
        public static int AreaInstanceData = 0x2A0; // ✓ → AreaInstance (2026-09-04 drift: was 0x290)
        /// <summary>Keyboard/mouse <see cref="UiRootStruct"/> manager — atlas fingerprint walk starts here
        /// (GameHelper <c>GameUi.Address</c>). Dereference <see cref="UiRootStruct.UiRootPtr"/> for the
        /// outer UiElement tree.</summary>
        public static int KeyboardUiRootStructPtr = 0x318; // ✓ 2026-12-23 drift: was 0x300; self-ref UiRoot/GameUi manager (MapParent hangs off it)
        public static int GamepadUiRootStructPtr  = 0x320; // 2026-12-23: was 0x328; self-ref element, empty on KBM — controller role unconfirmed
        public static int MouseOverHostPtr        = 0x300; // ✓ 2026-12-23: was 0x310; read monsters, a dropped item and a monolith while hovering them
        public static int UiRoot => KeyboardUiRootStructPtr; // legacy alias — prefer <see cref="UiRootResolver"/>
        public static int UiRootStructPtr => KeyboardUiRootStructPtr; // legacy name
        public static int Camera           = 0x338; // ✓ 2026-12-23 drift: was 0x378; → Camera object (projects player to screen center)
        public const int WorldData        = 0x320; // ⚠ STALE 2026-12-23 (unused; slot is now a UiElement) — TBD
    }

    public static class UiRootStruct
    {
        public static int UiRootPtr           = 0x340; // ✓ live 0.5.x (was GH2 0x5A8)
        public static int GameUiPtr           = 0xBE0; // (GH2) inner HUD branch inside the manager
        public static int GameUiControllerPtr = 0xBE8; // (GH2) controller HUD branch
        public static int LeftPanelPtr        = 0x710; // ✓ 2026-12-23: was 0x6D8; pointed at the open stash, zero while closed
        public static int RightPanelPtr       = 0x718; // ✓ 2026-12-23: was 0x6E0; pointed at the open inventory, zero while closed
        public static int SekhemaMapPtr       = 0x988; // ✓ 2026-12-23: parent of the Trial of the Sekhemas map panel (child 0)
        public static int WorldMapPanelPtr    = 0x7C8; // ✓ 2026-12-24: the world map window (acts, Atlas), also while it is closed
        public static int WorldMapPagesChild  = 0;     // ✓ 2026-12-24: its pages
        public static int WorldMapAtlasPage   = 6;     // ✓ 2026-12-24: the page holding the Atlas nodes; the others are the acts
        public static int ArmyPanelPtr        = 0xA10; // (GameHelper) the army window of the Conquerors battles, also while it is closed
        public static int RitualWindowChild   = 80; // ✓ 2026-12-23: was 76; child index of the ritual reward window
        public static int RitualGridChild     = 13; // reward grid inside the ritual window
    }

    /// <summary>Conquerors battles on the world map (GameHelper's Conquerors plugin). The rows of game tables have no padding.</summary>
    public static class Conquerors
    {
        public static int PortraitTroop = 0x2D8;        // ✓ troop card -> its row in ConquerorsTroopTypes
        public static int PortraitCount = 0x2E8;        // ✓ int, how many
        public static int SelectedMission = 0x3F0;      // mission window -> its row in ConquerorsMissions
        public static int TooltipChild = 20;            // ✓ child of the world map window: tooltip of a mission icon
        public static int TooltipMissionChild = 2;
        public static int TooltipAtlasChild = 1;        // ✓ details of a map on the Atlas, with the battle in it

        public static int MissionName = 0x18;
        public static int MissionRequiresSiege = 0x28;  // byte
        public static int MissionRequiredPower = 0x29;
        public static int MissionRows = 0x41;
        public static int MissionColumns = 0x45;

        public static int TroopName = 0x1D;             // ✓
        public static int TroopProperties = 0x2D;       // ✓ list of rows; so are the tags and resistances
        public static int TroopUnit = 0x3D;             // ✓ -> ConquerorsUnitTypes
        public static int TroopPower = 0x4D;            // ✓
        public static int TroopTags = 0xDD;             // ✓
        public static int TroopResistances = 0x101;     // ✓

        public static int UnitMonster = 0x08;           // ✓ -> MonsterVarieties
        public static int UnitPower = 0x18;             // ✓
        public static int UnitLife = 0x1C;              // ✓
        public static int UnitDamage = 0x20;            // ✓
        public static int MonsterAttackDuration = 0x120; // ✓ int, milliseconds
    }

    public static class MouseOver
    {
        public static int HostSubPtr = 0x3F0; // ✓ GameHelper PoE2 v0.5.4
        public static int SubEntityPtr = 0xA8; // ✓ 0 when nothing is hovered
    }

    /// <summary>
    /// The big per-area container: area metadata, player, entity maps, terrain.
    /// <para>⚠ GameHelper2's internal offsets are DRIFTED in this build — confirmed by the live
    /// probe (PlayerInfo moved from GH2's 0xA00 to ~0x5A0; LocalPlayer at 0x5C0). The values
    /// marked (GH2-drift) below must be re-discovered (see <c>--find-entities</c> / <c>--find-terrain</c>).</para>
    /// </summary>
    public static class AreaInstance
    {
        public static int AreaInfoPtr      = 0x0A8; // ✓ → WorldAreas row; *row → UTF-16 code (2026-12-23: was 0x98; validated 'HideoutLimestone')
        public static int LocalPlayer      = 0x5E8; // ✓ → player Entity (2026-12-23 drift: was 0x5D0)
        public static int ServerDataPtr    = 0x5C8; // ✓ PlayerInfo base; +0x00 -> ServerData object, +0x20 -> LocalPlayer (2026-12-23: was 0x5B0)
        public static int AwakeEntities    = 0x750; // ✓ StdMap of live entities (2026-12-23: was 0x6F0; validated size=59)
        public static int SleepingEntities = 0x760; // ✓ StdMap (2026-12-23: was 0x700; validated size=38)
        public static int TerrainMetadata  = 0x940; // ✓ TerrainStruct base (2026-12-23: was 0x8D0; 39x39 tiles, 449 bytes/row)
        public static int CurrentAreaLevel = 0x0D0; // ✓ int (2026-12-24: was 0xCC; matches WorldAreas row level 65; the hash after it did not move)
        public static int CurrentAreaHash  = 0x12C; // uint — per-area random hash, paired seed @ +0x130 (2026-12-23: was 0x11C; one area seen, confirm it changes on zoning)
        /// <summary>Inline StdVector&lt;StatArrayStruct&gt; with every stat of the area: its modifiers, and what the Atlas put in it.</summary>
        public static int AreaStats        = 0x148; // ✓ 2026-12-24: hideout reads map_conquerors_league=1, map_area_level=65
        /// <summary>Inline StdVector&lt;StatArrayStruct&gt; containing current area modifiers.</summary>
        public static int MapStats         = 0x168; // 2026-12-23: was 0x158; derived from the hash shift, holds a valid vector — confirm in a modded map
    }

    /// <summary>Expedition encounter controller reached through ServerData.</summary>
    public static class ExpeditionController
    {
        public static int ServerDataPointer = 0x2618;
        public static int PlacedExplosives  = 0x220; // StdVector&lt;pointer&gt;
        public static int TotalExplosives   = 0x2B0; // low byte is the usable count
    }

    /// <summary>Server-side minimap icons stored inside ServerData (scanned dynamically).</summary>
    public static class ServerIcon
    {
        public static int Stride    = 0xC0;    // ✓ inline array element size
        public static int RowPtr    = 0x00;    // ✓ -> row; *(row+0x00) -> UTF-16 name
        public static int ID        = 0x10;    // ✓
        public static int GridX     = 0x14;    // ✓
        public static int GridY     = 0x18;    // ✓
        public const int ScanSpan  = 0x28000; // ✓ scan range within ServerData for the vector
        public const int GridLimit = 5000;    // ✓ plausible grid upper bound
    }

    /// <summary>Entity StdMap conventions. Maps live at AreaInstance+0x750 (Awake) / +0x760 (Sleeping).</summary>
    public static class EntityList
    {
        public const int StdMapSize = 0x10; // each StdMap is {Head ptr, int Size, pad} = 16 bytes
        /// <summary>Entity ids below this are real entities; above are visuals/decorations (GH2 filter). ✓ confirmed live.</summary>
        public const uint VisualIdThreshold = 0x40000000;
    }

    /// <summary>std::map node: Left/Parent/Right ptrs, Color, IsNil byte, then Data{Key,Value} @ +0x20.</summary>
    public static class StdMapNode
    {
        public const int Left   = 0x00;
        public const int Parent = 0x08;
        public const int Right  = 0x10;
        public const int IsNil  = 0x19; // bool
        public const int Data   = 0x20; // Key (EntityNodeKey: uint id + pad = 8 bytes), then Value (IntPtr EntityPtr)
        public const int KeyId  = 0x20; // uint entity id
        public const int ValueEntityPtr = 0x28; // IntPtr
    }

    /// <summary>An Entity object.</summary>
    public static class Entity
    {
        public static int EntityDetailsPtr = 0x08; // ✓ → EntityDetails
        public static int ComponentList    = 0x10; // ✓ StdVector of component pointers (8-byte elems)
        public static int Id               = 0x088; // ✓ 2026-12-24 Offset Finder: was 0x80; same id as in the entity list
        public const int IsValid          = 0x84; // (GH2) byte; valid when bit0 clear
    }

    public static class EntityDetails
    {
        public static int Name              = 0x08; // ✓ StdWString — metadata path (e.g. Metadata/Characters/<Class>/<Variant>)
        public static int ComponentLookUpPtr = 0x28; // ✓ → ComponentLookUp
    }

    /// <summary>ComponentLookUp: a StdBucket of (NamePtr, Index) at +0x28; index → ComponentList[index].</summary>
    public static class ComponentLookUp
    {
        public static int NameAndIndexBucket = 0x28; // ✓ StdBucket; its Data StdVector starts here
        public static int EntryStride        = 0x10; // ✓ {IntPtr NamePtr; int Index; int pad}
    }

    // ── Components (offsets from the component object base) ───────────────────

    /// <summary>Life — ✓ re-validated live 2026-06-04 after the patch (980/980 HP, 427 mana, 274 ES).
    /// The vital blocks slid (each grew ~8 bytes): Health 0x1A8→0x1B0, Mana 0x1F8→0x208, ES 0x230→0x248.
    /// The VitalStruct's internal layout (Max@+0x2C, Current@+0x30) was UNCHANGED — only these
    /// per-vital offsets moved. (Prior build: 442/442 HP, 271 mana, 186/186 ES at 0x1A8/0x1F8/0x230.)</summary>
    public static class Life
    {
        public static int Owner        = 0x008; // ComponentHeader.EntityPtr (back-pointer to entity)
        public static int Health       = 0x1B0; // ✓ VitalStruct (was 0x1A8 pre-patch)
        public static int Mana         = 0x208; // ✓ VitalStruct (was 0x1F8 pre-patch)
        public static int EnergyShield = 0x248; // ✓ VitalStruct (was 0x230 pre-patch)
    }

    /// <summary>VitalStruct — ✓ (Max/Current confirmed). Reuse <see cref="VitalStruct"/> for reads.</summary>
    public static class Vital
    {
        public static int LifePtr     = 0x08; // ✓ back-pointer to the Life component, in every block
        public const int ReservedFlat = 0x10;
        public const int Regen        = 0x28;
        public static int Max          = 0x2C; // ✓
        public static int Current      = 0x30; // ✓
    }

    /// <summary>Render component.</summary>
    public static class Render
    {
        public static int Owner                 = 0x008; // ComponentHeader.EntityPtr (back-pointer to entity)
        public static int TerrainHeight        = 0x1B0; // ✓ float; live ground Z, also while walking (0x150 is only the height where the object appeared)
        public static int CurrentWorldPosition = 0x138; // ✓ Vector3 (X,Y,Z); grid = XY / WorldToGridRatio
        public static int ModelBounds          = 0x144; // ✓ Vector3, half the size of the model; world Z is its middle, so the head is at Z - ModelBounds.Z
    }

    /// <summary>Player component — character name + level. ✓ validated (name StdWString, level byte 27).</summary>
    public static class PlayerComponent
    {
        public static int Name  = 0x1B0; // ✓ StdWString
        public static int Level = 0x20C; // ✓ byte (2026-12-23: was 0x204, which now reads Intelligence; validated 91)
    }

    /// <summary>Camera object (at InGameState+0x338). Holds the WorldToScreen matrix.</summary>
    public static class Camera
    {
        // The matrix is stored duplicated (two identical 0x40-byte copies back-to-back); the first
        // copy is at +0x190. Row-major Matrix4x4; screen = project(world * M). Validated visually.
        public static int WorldToScreenMatrix = 0x190; // ✓ 2026-12-23: was 0x1A0
        public static int Zoom = 0x518; // float, == 1.0 (2026-12-23: was 0x528, same -0x10 shift as the matrix)
    }

    /// <summary>MinimapIcon component — present on entities the game marks as map POIs (waypoints,
    /// checkpoints, league encounters…). <see cref="CompletedState"/> is an int the game flips when a
    /// repeatable encounter is finished: it then FADES the icon rather than removing it. ✓ validated
    /// live on an Expedition2Encounter — 0 while not-started/ready/active/looting, 1 after the reward
    /// was claimed. Read it live (don't cache the value): the component stays put; only the flag flips.</summary>
    public static class MinimapIcon
    {
        public static int CompletedState = 0x10; // ✓ int — 0 = active/shown, non-zero = completed/faded
        public static int IconRow         = 0x20; // -> row; *(row) -> UTF-16 icon id
    }

    /// <summary>Animated component: which model an object shows. The only thing that tells decorations apart.</summary>
    public static class Animated
    {
        public static int Model     = 0x440; // ✓ -> loaded model
        public static int ModelFile = 0x18;  // ✓ model -> file record
        public static int FileName  = 0x08;  // ✓ file record -> StdWString path (.ao)
    }

    public static class TriggerableBlockage
    {
        public static int IsBlocked = 0x30;
    }

    /// <summary>ObjectMagicProperties component — monster/chest rarity.</summary>
    public static class ObjectMagicProperties
    {
        // ✓ validated live across 21 monsters (values 0 and 2 seen). Enum: 0=Normal,1=Magic,2=Rare,3=Unique.
        public static int Rarity = 0x144;
        public static int Mods = 0x150; // GH2: Details1.Mods vectors
    }

    /// <summary>Buffs component. GameHelper2-sourced; validate with a Research probe after patches.</summary>
    public static class Buffs
    {
        public static int StatusEffects = 0x160; // GH2 BuffsOffsets.StatusEffectPtr, vector&lt;nint&gt;
    }

    /// <summary>One active status-effect object and its BuffDefinitions.dat row.</summary>
    public static class StatusEffect
    {
        public static int BuffDefinition = 0x08; // GH2 StatusEffectStruct.BuffDefinationPtr
        public static int BuffDefinitionName = 0x00; // GH2 BuffDefinitionsOffset.Name -> UTF-16
        public const int PointerStride = 0x08;
        public const int MaxCount = 256;
    }

    /// <summary>Chest component. ✓ OpenState @ +0x168 — the offset is stable, but the 2026-06-06 patch
    /// INVERTED its polarity: now 0 = closed/openable, non-zero = opened/used (was 1=closed/0=opened,
    /// per the 2026-06-03 read). Re-validated live by diffing a rare chest closed-vs-opened (+0x168
    /// flipped 0→1). The fork's extra sub-offsets did NOT survive validation on our build.</summary>
    public static class ChestComponent
    {
        public static int OpenState       = 0x168; // ✓ 0 = closed/openable, non-zero = opened/used (polarity flipped 2026-06-06)
        // ⚠ INVALID on our build (live 2026-06-03, G3_3): 0x20/0x21/0x25 read 184/7/127 — identical
        // across a magic AND a normal chest, sitting inside pointer bytes (component header). The
        // fork's IDA offsets drifted; the real Locked/Large flags need rediscovery (--validate).
        public const int OpeningDestroys = 0x20;  // ⚠ INVALID — pointer-field garbage; do not use
        public const int Large           = 0x21;  // ⚠ INVALID — pointer-field garbage; do not use
        public const int Locked          = 0x25;  // ⚠ INVALID — pointer-field garbage; do not use
    }

    /// <summary>Monster component (name confirmed live: "Monster"). ⚠ The fork's IsBoss did NOT
    /// validate: a Unique boss ("Mighty Silverfist", QuadrillaBoss) still read 0 at +0x27 because the
    /// byte is the high byte of a pointer at +0x20 (2026-06-03). Use Rarity == Unique (✓ validated) to
    /// flag bosses/uniques instead — IsBoss here is both wrong and redundant.</summary>
    public static class MonsterComponent
    {
        public const int IsBoss = 0x27; // ⚠ INVALID — pointer high-byte, 0 even for a Unique boss; use Rarity
    }

    /// <summary>Targetable component (name confirmed live: "Targetable"). ⚠ The fork's field offsets
    /// did NOT validate: +0x18 read a constant 144 (0x90) across every monster (2026-06-03), so it is
    /// NOT the IsTargetable bool. Offsets need rediscovery.</summary>
    public static class Targetable
    {
        public const int Attackable   = 0x17; // ⚠ unconfirmed (read 0); likely wrong
        public const int IsTargetable = 0x18; // ⚠ INVALID — read constant 144, not a bool; rediscover
    }

    /// <summary>Pathfinding component (name confirmed live: "Pathfinding"). BaseSpeed PLAUSIBLE —
    /// read varying values ~1183–1338 across monsters (2026-06-03), looks like a real per-monster int,
    /// but the "speed / 0 ⇒ immobile" semantics are unconfirmed. Flying suspect (read 4/5, not a bool).</summary>
    public static class PathfindingComponent
    {
        public const int BaseSpeed = 0xEC; // ✗ int — plausible (varies per monster); semantics unconfirmed
        public const int Flying    = 0xE5; // ⚠ suspect — read 4/5, not a clean bool
    }

    /// <summary>AreaTransition component. ✗ IDA-sourced, NOT yet validated (no transitions in the
    /// validation sample). Validate via <c>--validate</c> near a zone exit before use.</summary>
    public static class AreaTransitionComponent
    {
        public const int GracePeriod   = 0x18; // ✗ float — unvalidated
        public const int TeleportDelay = 0x1C; // ✗ float — unvalidated
    }

    /// <summary>Positioned component.</summary>
    public static class Positioned
    {
        // ✓ validated live: player (friendly) = 0x01, hostile MastodonBoss = 0x00.
        // GameHelper2 rule: IsFriendly = (Reaction & 0x7F) == 1.
        public static int Reaction = 0x1E0;

        // ✓ validated live (749 of 750 drawn decorations agree with Render): grid x and y, two ints.
        // Also filled for sleeping decorations the game has not drawn yet, whose Render position is 0,0.
        public static int GridPosition = 0x44C;

        // ✓ validated live (presence buff on/off sweep, Research --presence): the presence
        // area-of-effect scalar. Float, defaults to 1.0; a "+20% Presence AoE" buff drove it to
        // 1.0 from a ~0.92 base (≈ √1.2 radius scaling), and it tracked the buff on→off→on with
        // nothing else moving. Effective presence radius = base radius × this scalar.
        public const int PresenceAoeScale = 0x2A0;
    }

    /// <summary>
    /// TerrainStruct (base at AreaInstance+0x940). Validated live: TotalTiles (54,48) -> 2592 tiles
    /// (matches TileDetails count); walkable grid 685584 bytes; BytesPerRow 621 → cellsPerRow 1242;
    /// grid 1242×1104 = (54×23)×(48×23). PoE2 has FOUR grid layers (0xD0/0xE8/0x100/0x118), so
    /// BytesPerRow sits at 0x130 — not GH2's 0x100.
    /// </summary>
    public static class Terrain
    {
        public static int TotalTiles        = 0x18;  // ✓ StdTuple2D<long> (tilesX, tilesY)
        public static int TileDetailsPtr    = 0x28;  // ✓ StdVector of TileStructure (0x38 bytes)
        public static int GridWalkableData  = 0xD0;  // ✓ StdVector — packed walkable grid bytes
        public const int GridLandscapeData = 0xE8;  // ✓ StdVector
        public const int GridLayer3        = 0x100; // ✓ StdVector (extra PoE2 layer)
        public const int GridLayer4        = 0x118; // ✓ StdVector (extra PoE2 layer)
        public static int BytesPerRow       = 0x130; // ✓ int (621 live) — cellsPerRow = ×2
        public static int TileHeightMultiplier = 0x134; // ✓ short; scales TileStructure.TileHeight
        public const int TileGridCells     = 23;    // tile = 23×23 grid cells
    }

    /// <summary>One entry in Terrain.TileDetailsPtr (0x38 bytes). ✓ validated (TgtPath gives tile names).</summary>
    public const int TileStructureSize = 0x38;
    public static class TileStructure
    {
        public static int SubTileDetailsPtr = 0x00; // ✓ → StdVector of packed heights (see TerrainHeights)
        public static int TgtFilePtr        = 0x08; // ✓ → TgtFileStruct
        public static int TileHeight        = 0x30; // ✓ short
        public static int RotationSelector  = 0x36; // ✓ byte 0–7
    }

    public static class TgtFileStruct
    {
        public static int TgtPath = 0x08; // ✓ StdWString — full tile .tdt path (e.g. .../Feature/arena_01.tdt)
    }

    // ── Map UI — validated live against the standalone client ──
    public static class ImportantUi
    {
        public static int MapParentPtr = 0x808; // ✓ 2026-12-23: was 0x7C8, from GameUi manager
    }

    public static class MapParent
    {
        // The legacy names are retained for callers, but these are not two MapUiElements:
        // +0x28 is shared map content (Shift/Zoom + live anchor); +0x30 is the corner frame UiElement.
        public static int LargeMapPtr = 0x28; // ✓ shared map-content MapUiElement, live standalone 2026-07-23
        public static int MiniMapPtr  = 0x30; // ✓ 402x402 corner-minimap frame UiElement, live standalone 2026-07-23
    }

    /// <summary>
    /// MapUiElement (large map + minimap share this class/vtable). ✓ validated live: exactly two
    /// elements carry DefaultShift=(0,-20) with Zoom=0.5. Struct shape matches GH2 (shifted +0x70):
    /// Shift→DefaultShift = 8, DefaultShift→Zoom = 0x3C.
    /// </summary>
    public static class MapUiElement
    {
        public static int Shift        = 0x350; // ✓ StdTuple2D<float> (2026-09-04 drift: was 0x368)
        public static int DefaultShift = 0x358; // ✓ StdTuple2D<float> (0,-20; 2026-09-04: was 0x370)
        public static int Zoom         = 0x394; // ✓ float; the zoom the game draws with (2026-12-23, checked against a screenshot). 0x390 is a different zoom: using it drew the map 9% too large
    }

    /// <summary>StateMachine component — drives stateful devices (runeshape monoliths).</summary>
    public static class StateMachine
    {
        public static int ListenerVec = 0x20; // ✓ StdVector of listener-node ptrs
        public static int StatesPtr = 0x158; // ✓ ptr to state-name table
        public static int StatesTable = 0x10; // state-name table -> first state
        public static int StatesValues = 0x160; // ✓ StdVector<long> parallel to state names
        public static int Used = 0x10; // terminal-state byte: 0 active, non-zero finished
        public static int StateStructSize = 0xC0;
    }

    /// <summary>RuneStation heap object behind a runeshape monolith device. ✓ validated 2026-06-20.</summary>
    /// <summary>
    /// Trial of the Sekhemas room-map and HUD layout. Sourced from MordWraith/Gamehelper 1.4.8
    /// (snapshot 7e7a235, 2026-07-18), re-validated inside a trial on 2026-12-23; keep league-specific drift isolated here.
    /// </summary>
    public static class Sekhema
    {
        public static int GameUiPanelChild = 90; // ✓ 2026-12-23: was 84; only used when UiRootStruct.SekhemaMapPtr is empty
        public const int PanelChild = 0;

        public static int PanelFloorObject = 0x3A8; // ✓ 2026-12-23: was 0x3B8; on the panel's parent, read 8 layers and 30 rooms in a trial
        public static int FloorObjectVariantFlag = 0x25A;
        public static int FloorDataActive = 0x1F8;
        public static int FloorDataAlternate = 0x1B0;

        public static int FloorLayers = 0x00;
        public static int FloorClassifications = 0x18;
        public static int FloorChoices = 0x38;
        public static int FloorCounter = 0x40;
        public static int LayerStride = 0x20;
        public static int RoomStride = 0x38;
        public static int ClassificationStride = 0x40;
        public const int WidgetContentForeignKey = 0x4D8;
        public static int ResourceText = 0x490; // ✓ 2026-12-23: was 0x4C0; reads the water text and "Honour: 0/0"

        // UI role fingerprints, with UiElement visible bit (0x800) masked before comparison.
        // These are the patch-resistant fallback when a child index moves.
        public const uint WaterFp0 = 0x00502EF1;
        public const uint WaterFp1 = 0x00502EF1;
        public const uint WaterFp2 = 0x00502EF3;
        public const uint WaterFp3 = 0x00502EE1;
        public const uint HonourFp0 = 0x005026F1;
        public const uint HonourFp1 = 0x00502EF1;
        public const uint HonourFp2 = 0x00502EF7;

        public static int StatsChangedByItemsPtr = 0x160;
        public static int StatsChangedByBuffsPtr = 0x1C8;
        public static int StatsVectorInContainer = 0xF8;
        public const int StatEntryStride = 0x08;
    }

    public static class RuneStation
    {
        public static int Owner = 0x10;
        public static int AnchorRef = 0x28;
        public static int AnchorHolder = 0x30;
        public static int HoleCount = 0x38;
        public static int AnchorPos = 0x3C;
        public static int SelectedRecipe = 0x60; // ✓ locked/selected recipe row ptr (sealed monolith)
        public static int PanelOpenListener = 0xB8; // ✓ in-module vtable while combinations panel open
        public static int ListenerSub = 0xA0; // ✓ listener node ptr = station + 0xA0 (2026-06-25 patch shifted +0x08, was 0x98; re-validated live: N=4 Tidal @ hole 3)
        public static int RuneStride = 0x68; // ✓ Expedition2Runes row stride (anchorIdx = (rowPtr-base)/stride). 2026-06-25 patch: 0x6C→0x68 (re-validated: delta 0x5B0/0x68 = 14 = Tidal)
        public static int AnchorTable = 0x28; // AnchorHolder -> {first row}
        public const int RuneCount = 34;
    }

    /// <summary>Row of the Expedition recipe list's item table (BaseItemTypes), used to match reward names to prices.</summary>
    public static class BaseItemRow
    {
        public static int TableRows = 0x28;  // table -> {first row, end}
        public static int Stride    = 0x16D; // ✓ 2026-12-24 Offset Finder: was 0x168; 5957 base items in a row
        public static int Metadata  = 0x00;  // -> UTF-16 metadata path
        public static int Name      = 0x20;  // -> UTF-16 name
        public static int Art       = 0x07C; // ✓ 2026-12-24 Offset Finder: was 0x78; base item art
        public static int ArtPath   = 0x08;  // art row -> UTF-16 .dds path
    }

    /// <summary>WorldItem component on dropped item containers.</summary>
    public static class WorldItemComponent
    {
        public static int ItemEntity = 0x28; // ⚠ → inner item entity
    }

    /// <summary>RenderItem component — 2D art path on the inner item entity.</summary>
    public static class RenderItemComponent
    {
        public static int ResourcePath = 0x28; // ⚠ → UTF-16 .dds art path
    }

    /// <summary>Base component — rendered display name for non-unique price lookup.</summary>
    public static class BaseComponent
    {
        public static int NameRow = 0x10;
        public static int RowDisplayName = 0x30;
    }

    /// <summary>Mods component on items — rarity/identified at different offsets than OMP.</summary>
    public static class ModsComponent
    {
        public static int Identified = 0x90;
        public static int Rarity = 0x94;
        public static int Mods = 0xA0; // GH2: Details0.Mods vectors
        public static int StatsFromMods = 0x148; // GH2: vector<StatArrayStruct>
    }

    public static class QualityComponent
    {
        public static int Value = 0x18; // GH2 QualityOffsets.ItemQuality
    }

    public static class StackComponent
    {
        public static int Count = 0x18; // GH2 StackOffsets.Count
    }

    /// <summary>Ritual Favours UI item slot.</summary>
    public static class RitualUi
    {
        public static int TileItemEntity = 0x4E0; // ✓ 2026-12-23: was 0x4F8; item entity pointer on item-tile UiElement (validated on equipped gear)
    }

    public static class ModVectors
    {
        public static int Implicit = 0x00;
        public static int Explicit = 0x18;
        public static int Enchant = 0x30;
        public static int Hellscape = 0x48;
        public static int Crucible = 0x60;
        public static int EntryStride = 0x40;
    }

    /// <summary>ServerData league name for price auto-detect. ✓ validated 2026-06-22.</summary>
    public static class ServerData
    {
        public static int PlayerDataVector = 0x48; // GH LootTracker: vector<IntPtr>, [0] -> local player server data
        public static int League = 0x22E0; // ✓ 2026-12-23: was 0x21E0
    }

    /// <summary>MainInventory1 chain used by LootTracker-style inventory diffs.</summary>
    public static class PlayerData
    {
        public static int Inventories = 0x320; // vector<InventoryArrayStruct>
    }

    public static class InventoryArrayEntry
    {
        public static int Stride = 0x18;
        public static int Id = 0x00;
        public static int InventoryPtr = 0x08;
        public const int MainInventory1Id = 1;
    }

    public static class InventoryStruct
    {
        public static int TotalBoxes = 0x150; // int X, int Y
        public static int ItemList = 0x170;   // vector<IntPtr invItem>
    }

    public static class InventoryItemStruct
    {
        public static int ItemEntity = 0x00;
    }

    /// <summary>UiElement base — ✓ validated live (GH2's offsets drifted: Self 0x30→0x8, Flags 0x1B8→0x180).
    /// Parent/Position/Size from the 2026-06-07 community offset dump (resources/additional offsets.txt);
    /// Position + Size confirmed live on the atlas-node class (size = 40×40 icons, positions vary per node).</summary>
    public static class UiElement
    {
        public static int Self           = 0x08;  // ✓ self pointer
        public static int Children       = 0x10;  // ✓ StdVector begin (child UiElement ptrs); End @ +0x18
        public static int ChildrenEnd    = 0x18;  // ✓ StdVector end
        public static int Parent         = 0xB8;  // (community) parent UiElement; true UI root = *(UiRoot+0xB8)
        public static int PositionModifier = 0x0E0; // (GH2) parent position modifier, used when flags bit 0x0A is set (map path)
        public static int UiPositionModifier = 0x0D8; // screen-rect path; derived from the -0x18 base shrink (0xF0 reads garbage), not observed non-zero
        public static int RelativePos    = 0x100; // ✓ StdTuple2D<float> (2026-09-04 drift: was 0x118)
        public static int ScrollOffset   = 0x108; // ✓ StdTuple2D<float> (2026-09-04 drift: was 0x120)
        public static int LocalScaleMultiplier => LocalScaleMul; // ✓ float (2026-09-04 drift: was 0x12C)
        public static int LocalScaleMul = 0x118; // ✓ float (2026-12-23: was 0x130); screen-rect path scale multiplier / atlas zoom
        public static int ScaleIndex      => LocalScaleMul; // low byte read by the map path (reads 0 for scale 1.0, as before; was 0x130)
        public static int UiScaleIndex = 0x172; // ✓ byte selecting UI scale row (2026-09-04 drift: was 0x18A)
        public static int Text = 0x358; // ✓ std::wstring displayed text (2026-12-23: was 0x390)
        public static int Flags          = 0x168; // ✓ uint; 2026-09-04 drift: was 0x180; visible = bit 0x0B
        public const int FlagModifyPositionBit = 0x0A; // (GH2) add parent PositionModifier while resolving position
        public const int FlagModifyPosBit = 0x0A;
        public const int FlagVisibleBit = 0x0B;  // ✓ visible bit (set when shown)
        public static int SizeW          = 0x270; // ✓ float unscaled width (2026-12-23: was 0x288; root 2560, minimap 402)
        public static int SizeH          = 0x274; // ✓ float unscaled height (2026-12-23: was 0x28C; root 1600, minimap 402)
        public const double BaseResW = 2560.0;
        public const double BaseResH = 1600.0;
        // Full visibility is hierarchical: an element is shown iff its own bit 0x0B AND every
        // ancestor's bit are set. Walk Parent (+0xB8) up to the root.
    }

    /// <summary>Atlas map-node UiElement (a subclass with its own vtable; ~1200+ instances live in the
    /// open Atlas). Fields from the 2026-06-07 community dump; structurally confirmed live: biome
    /// (+0x356) spread 0..15, per-node positions (UiElement.RelativePos), 40×40 size, scale (+0x118) =
    /// the atlas zoom. (+0x310 is a map-TYPE id shared by same-type nodes — NOT unique per node.)
    ///
    /// <para><b>PROJECTION (✓ live, pan + zoom):</b> a node's on-screen position is
    /// <c>screen = (UIscale × zoom) × relPos + offset</c>, where relPos = +0x100 (read live; the game
    /// rewrites it on PAN so pan is free), zoom = +0x118 (read live; ~0.85 max zoom-out → larger zoomed
    /// in), UIscale = winH/1600, offset ≈ factor×½icon ≈ (15,13) @ 1080p/zoom-0.85. NOT a perspective
    /// homography. The overlay derives the WHOLE projection live from the window height + live zoom
    /// (RadarApp.AtlasProjection) — resolution-correct with no calibration. <b>Recovery after a patch:</b> run
    /// <c>POE2Radar.Research --atlas-probe</c> (Atlas map open) — it re-locates the class + canvas,
    /// validates every offset, and prints the derived projection. Only the node-class vtable drifts.
    /// See resources/atlas-research-notes.md "FULLY SOLVED".</para></summary>
    public static class AtlasNode
    {
        public static int MapNodeId   = 0x310; // ✓ 2026-12-23: was 0x300; → EndgameMaps row (map-type id, shared by same-type nodes)
        public static int Content     = 0x338; // ✓ 2026-12-23: was 0x310; → EndgameMapAtlas row (0 = none); row+0x38 → content row, name @ +0x30
        public static int State       = 0x354; // 2026-12-23: was 0x32C; u8 state (same distance from GridPos)
        public static int Biome       = 0x356; // ✓ 2026-12-23: was 0x32E; u8 biome index (0..15 seen)
        public static int Flags       = 0x357; // ✓ 2026-12-23: was 0x32F; u8: bit0 unlocked/accessible, bit1 visited/completed
        public static int GridPos     = 0x348; // ✓ 2026-12-23: was 0x320; StdTuple2D<int> atlas grid coord (X,Y), 886/886 distinct. Key for node-graph pathfinding.
        public static int Completion  = 0x361; // 2026-12-23: was 0x339; derived from the GridPos shift, meaning unconfirmed
        public static int ContentVec  = 0x3A8; // ✓ 2026-12-24: was 0x3A0; vector of 1-byte rows of the content table (AtlasRow.ContentStride)
        public static int StatVec     = 0x390; // ✓ 2026-12-24: vector of {int stat id (GameStatIds), int value}, what the map holds
        public static int WorldArea   = 0x320; // ✓ 2026-12-24: -> world area row: map code, then its name at AtlasRow.AreaName
        public static int BadgeId     = 0x170; // ✓ 2026-12-23: was 0x188; on badge child elements — low 16 bits = EndgameMapContent id
        public const byte MaxBiome   = 15;    // ✓ 2026-12-23: was 12; highest biome index seen live (13-15 are new)

        /// <summary>Alternate node-DATA model (GameHelper2): <c>*(*(node+0x10)+0x20)</c> → a struct with
        /// biome <c>+0x2F6</c> / status byte <c>+0x2F7</c> (bit0 accessible, bit1 completed) / mapId at
        /// <c>+0x2B0</c> (ptr→ptr→ptr→UTF-16 "MapXxx"). Validated live 2026-06-08 (biome matches the
        /// element's own <see cref="Biome"/> 200/200). POE2Radar reads biome/mapId DIRECTLY off the
        /// element (<see cref="Biome"/>, <see cref="MapNodeId"/> + the +0x310 EndgameMaps row), so this
        /// deeper model is an alternate source, not required.</summary>
        public static int DataStorage = 0x10;   // *(node+0x10) → storage
        public static int DataModel   = 0x20;   // *(storage+0x20) → nodeData
        public static int DataBiome   = 0x2F6; // ✓ 2026-12-23: was 0x2CE; u8 within nodeData (nodeData == node + 0x60)
        public static int DataStatus  = 0x2F7; // ✓ 2026-12-23: was 0x2CF; u8 within nodeData: bit0 accessible, bit1 completed
        public static int DataMapId   = 0x2B0; // ✓ 2026-12-23: was 0x2A0; ptr chain → UTF-16 "MapXxx"
    }

    /// <summary>Rows behind a node: its rolled content (<see cref="AtlasNode.Content"/>) and its map type
    /// (<see cref="AtlasNode.MapNodeId"/>).</summary>
    public static class AtlasRow
    {
        public static int Headline     = 0x38; // content -> headline row
        public static int HeadlineName = 0x30; // headline row -> UTF-16 name
        public static int ContentId    = 0x00; // ✓ 2026-12-24: content table row -> the game's id for it, "PowerfulMapBoss"
        public static int ContentStride = 0x61; // ✓ 2026-12-24: size of a content table row; the headline row is one of them
        public static int AreaName     = 0x08; // ✓ 2026-12-24: world area row -> name shown to players
        public static int MapCategory  = 0x7C; // map type: int, non-zero = no ritual line through it
    }

    /// <summary>Atlas CONNECTION GRAPH (✓ live 2026-06-08, GameHelper2-sourced). The node canvas (the
    /// parent holding the most node-class children — POE2Radar's detected <c>_nodeCanvas</c>) carries a
    /// <c>StdVector</c> of edges at <c>+0x648</c>. Each edge is 20 bytes: <c>{ int unknown; StdTuple2D&lt;int&gt;
    /// source; StdTuple2D&lt;int&gt; target }</c> — source @ +0x04, target @ +0x0C, both in node grid
    /// coords (<see cref="AtlasNode.GridPos"/>). Live: 291 edges, 100% endpoints on real grid positions,
    /// avg degree 2.9 / max 5 (a real sparse atlas graph). This is what enables "route from the player's
    /// current node to a target node in the fewest hops" (A* over the graph, per GH2's FindShortestPathAStar).
    /// Re-discover after a patch with <c>POE2Radar.Research --atlas-graph</c>.</summary>
    public static class AtlasGraph
    {
        public static int ConnectionsVec = 0x648; // ✓ 2026-12-24: was 0x5F8; on the node canvas: StdVector<edge> (1259 edges); End @ +0x650
        public static int EdgeStride     = 20;
        public static int EdgeSourceOff  = 0x04;  // StdTuple2D<int>
        public static int EdgeTargetOff  = 0x0C;  // StdTuple2D<int>

        /// <summary>Current-location ("player icon") marker: the SINGLE non-node UiElement in the atlas
        /// UI subtree whose <c>+0x300</c> field points at a node-class element. That target node is the map
        /// the player is currently in (✓ live 2026-06-08 — held even while standing in a hideout). The
        /// accessor is structural, not vtable-keyed (the marker's class drifts per patch), so it's found by
        /// "the lone non-node element whose +0x300 ∈ node set". <c>currentNode = *(marker + 0x300)</c>, then
        /// read the node's <see cref="AtlasNode.GridPos"/>. Re-discover with <c>--atlas-marker</c>.</summary>
        public static int CurrentMarkerNodePtr = 0x300; // ⚠ STALE 2026-12-23: marker no longer holds a direct node ptr; CurrentMarkerCenter (screen position) is the live path

        // Ritual atlas line (Atlas2 / yokkenUA) — fields on the node-list / panel container.
        // Re-validate with Research after patches; values from GameHelper Atlas2 RitualFeatures.
        public static int RitualPanelLineMode = 0x6D7; // 2026-12-24: was 0x687; +0x50 canvas shift, reads 0 without a ritual line; confirm with an active one. u8 — zero=normal atlas, nonzero=ritual line
        public static int RitualPanelLineId = 0x6E0; // 2026-12-24: was 0x690; +0x50 canvas shift, confirm with an active ritual line. u32 TinyMT seed word 0
        public static int RitualPanelPendingVec = 0x6E8; // 2026-12-24: was 0x698; +0x50 canvas shift, confirm
        public static int RitualPanelCommittedVec = 0x700; // 2026-12-24: was 0x6B0; +0x50 canvas shift, confirm
        public static int RitualCandTableBegin = 0x630; // ✓ 2026-12-24: was 0x5E0; 897 entries, exact 0x44 stride
        public static int RitualCandTableEnd = 0x638; // ✓ 2026-12-24: was 0x5E8
        public static int RitualCandEntryStride = 0x44;
        public static int RitualStatsRoot = 0x310; // ✓ 2026-12-23: was 0x320; chain reads 207 ascending stat ids
        public static int RitualStatsRootNext = 0x1B0;
        public static int RitualStatsHolder = 0x3D28; // ✓ 2026-12-24: was 0x3CA8; leads to 209 ascending stat ids
        public static int RitualStatsVec = 0x418; // ✓ 2026-12-23: was 0x408
        public static int RitualStatsEntryStride = 0x28;
        public static int RitualStatsId = 0x00;
        public static int RitualStatsValue = 0x08;

        // Atlas region buttons (GameHelper ImportantUiElements). These are non-node children of the
        // node canvas. Ocean row 2 drives the Uncharted Waters ship/leyline overlay.
        public static int RegionButtonRowPtr = 0x310; // ✓ 2026-12-23: was 0x320; → region button row (e.g. "Tower_Reveal")
        public static int RegionButtonGrid = 0x320; // ✓ 2026-12-23: was 0x330
        public static int RegionButtonRowIndex = 0x308; // ✓ 2026-12-23: was 0x338; ocean buttons read 2 ("Ocean_Reveal")
        public const int OceanRegionButtonRow = 2;
    }

    /// <summary>Atlas screen panel — a PERSISTENT direct child of UiRoot (the element at
    /// <c>InGameState+0x318</c>, walked via its Children StdVector <c>+0x10</c>) at <see cref="UiRootChildIndex"/>.
    /// Present from a cold launch even when the atlas has NEVER been opened (✓ live 2026-06-08); its
    /// UiElement visible bit (Flags <c>+0x168</c> bit <c>0x0B</c>) is the only thing that toggles when the
    /// atlas opens/closes (closed flags 0x5626F5 → open 0x562EF5). This is the cheap atlas open-gate:
    /// reading this one element's visible bit is ~4 reads, versus BFS-walking the ~50k-element UI tree to
    /// (re)detect the node class — which while the atlas is closed can never succeed and so would burn that
    /// BFS every retry. <b>If a patch shifts UiRoot's children this index drifts</b> — re-discover by
    /// diffing the DevTree <c>/api/ui-flat</c> tree closed-vs-open (the direct child whose visible bit
    /// flips SHOWN when the Endgame Atlas MAP opens — DevTree 2026-06-13: <c>root/17</c>, ~8 children;
    /// do not confuse with <c>root/12</c> which is the Endgame shell visible when closed and hidden when
    /// the map opens). <see cref="ExpectedChildCount"/> is a secondary signature (~8 direct children).</summary>
    public static class AtlasPanel
    {
        public static int UiRootChildIndex  = 23; // ✓ 2026-12-23: was 17; visible bit toggles with the atlas
        public static int ExpectedChildCount = 21; // ✓ 2026-12-23: was 8
    }

    /// <summary>World hover tracker (community, 2026-06-07): <c>*(UiRoot+0x7D8)+0x630</c>; hovered entity
    /// at +0x18. Singletons share vtable (image+0x2D707D8). The capture anchor for "what am I pointing at".</summary>
    public static class HoverTracker
    {
        public const int FromUiRoot   = 0x7D8; // *(UiRoot + 0x7D8) → tracker container
        public const int WorldTracker = 0x630; // + 0x630 → world hover tracker
        public const int HoveredEntity = 0x18; // + 0x18 → hovered entity/element
    }

    /// <summary>
    /// Ids of the game's stats: the row in its stats table + 1. A patch that adds stats moves every id after them, so
    /// the Offset Finder looks them up by name (<see cref="Names"/>) in the table the game keeps in memory.
    /// </summary>
    public static class GameStatIds
    {
        public static int Armour = 236; // ✓ armour
        public static int MaximumLife = 240; // ✓ maximum_life
        public static int MaximumEnergyShield = 242; // ✓ maximum_energy_shield
        public static int EvasionRating = 277; // ✓ evasion_rating
        public static int MovementSpeedOnlyFromEvasion = 9338; // ✓ Queen of the Forest
        public static int ExpeditionExplosionRadiusPercent = 13235; // ✓ map_expedition_explosion_radius_+%
        public static int ExpeditionPlacementDistancePercent = 13449; // ✓ map_expedition_maximum_placement_distance_+%
        public static int RitualRiteAdditionalMaps = 26249; // ✓ map_ritual_rite_additional_maps
        public static int RitualRiteSecondModChancePercent = 26250; // ✓ map_ritual_rite_additional_modifier_chance_%

        // What a map holds (MapContentFinder), read from AreaInstance.AreaStats.
        public static int MapNoEssences = 2448; // ✓ map_no_essences
        public static int MapNoSpirits = 2675; // ✓ map_disable_torment_spirits
        public static int MapExtraSpirits = 2676; // ✓ map_spawn_extra_torment_spirits
        public static int MapHiddenExtraSpirits = 3116; // ✓ map_hidden_spawn_extra_torment_spirits
        public static int MapExtraEssences = 4613; // ✓ map_extra_monoliths
        public static int MapAdditionalBreaches = 5171; // ✓ map_contains_additional_breaches
        public static int MapSpawnAbysses = 6170; // ✓ map_spawn_abysses
        public static int MapExtraAbysses = 6171; // ✓ map_num_extra_abysses
        public static int MapContainsRituals = 12933; // ✓ map_area_contains_rituals
        public static int MapContainsBreach = 23839; // ✓ map_contains_breach
        public static int MapBreachStronghold = 24556; // ✓ map_brequel_force_established_encounter
        public static int MapSpawnRunestones = 24577; // ✓ map_spawn_expedition2_encounter
        public static int MapNodeHasAbyss = 26617; // ✓ map_atlas_node_has_abyss
        public static int MapNodeHasRitual = 26618; // ✓ map_atlas_node_has_ritual
        public static int MapNodeHasBreach = 26620; // ✓ map_atlas_node_has_breach

        // What an Atlas node holds (AtlasNode.StatVec).
        public static int MapIsCorrupted = 2445; // ✓ map_is_corrupted
        public static int MapHasPowerfulBoss = 19259; // ✓ map_contains_powerful_map_boss
        public static int MapHasAbyssBoss = 23279; // ✓ map_contains_abyss_boss
        public static int MapHasGrandMirror = 24717; // ✓ map_delirium_has_giga_mirror
        public static int MapGivesAtlasPoint = 25971; // ✓ map_spawn_atlas_point_doodad_after_boss_kill
        public static int MapIsGrandMirrorQuest = 26441; // ✓ map_is_deli_quest_giga_mirror
        public static int MapNodeHasDelirium = 26616; // ✓ map_atlas_node_has_delirium
        public static int MapNodeHasIncursion = 26619; // ✓ map_atlas_node_has_incursion

        /// <summary>The game's name for each id above.</summary>
        public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
        {
            [nameof(Armour)] = "armour",
            [nameof(MaximumLife)] = "maximum_life",
            [nameof(MaximumEnergyShield)] = "maximum_energy_shield",
            [nameof(EvasionRating)] = "evasion_rating",
            [nameof(MovementSpeedOnlyFromEvasion)] = "movement_speed_is_only_base_+1%_per_x_evasion_rating",
            [nameof(ExpeditionExplosionRadiusPercent)] = "map_expedition_explosion_radius_+%",
            [nameof(ExpeditionPlacementDistancePercent)] = "map_expedition_maximum_placement_distance_+%",
            [nameof(RitualRiteAdditionalMaps)] = "map_ritual_rite_additional_maps",
            [nameof(RitualRiteSecondModChancePercent)] = "map_ritual_rite_additional_modifier_chance_%",
            [nameof(MapNoEssences)] = "map_no_essences",
            [nameof(MapNoSpirits)] = "map_disable_torment_spirits",
            [nameof(MapExtraSpirits)] = "map_spawn_extra_torment_spirits",
            [nameof(MapHiddenExtraSpirits)] = "map_hidden_spawn_extra_torment_spirits",
            [nameof(MapExtraEssences)] = "map_extra_monoliths",
            [nameof(MapAdditionalBreaches)] = "map_contains_additional_breaches",
            [nameof(MapSpawnAbysses)] = "map_spawn_abysses",
            [nameof(MapExtraAbysses)] = "map_num_extra_abysses",
            [nameof(MapContainsRituals)] = "map_area_contains_rituals",
            [nameof(MapContainsBreach)] = "map_contains_breach",
            [nameof(MapBreachStronghold)] = "map_brequel_force_established_encounter",
            [nameof(MapSpawnRunestones)] = "map_spawn_expedition2_encounter",
            [nameof(MapNodeHasAbyss)] = "map_atlas_node_has_abyss",
            [nameof(MapNodeHasRitual)] = "map_atlas_node_has_ritual",
            [nameof(MapNodeHasBreach)] = "map_atlas_node_has_breach",
            [nameof(MapIsCorrupted)] = "map_is_corrupted",
            [nameof(MapHasPowerfulBoss)] = "map_contains_powerful_map_boss",
            [nameof(MapHasAbyssBoss)] = "map_contains_abyss_boss",
            [nameof(MapHasGrandMirror)] = "map_delirium_has_giga_mirror",
            [nameof(MapGivesAtlasPoint)] = "map_spawn_atlas_point_doodad_after_boss_kill",
            [nameof(MapIsGrandMirrorQuest)] = "map_is_deli_quest_giga_mirror",
            [nameof(MapNodeHasDelirium)] = "map_atlas_node_has_delirium",
            [nameof(MapNodeHasIncursion)] = "map_atlas_node_has_incursion",
        };
    }
}
