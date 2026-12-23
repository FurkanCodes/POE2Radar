using POE2Radar.Overlay.Config;

namespace POE2Radar.Overlay;

/// <summary>Named presets for cells on <c>Overlay/icons.png</c> (the game's own map icon sheet, 64×64 each).</summary>
public static class SpriteCatalog
{
    private const float DefaultScale = 1.25f;

    public static SpriteIconRef Boss() => GameIcons.Get("UniqueMonsterAlive");
    public static SpriteIconRef RareMonster() => GameIcons.Get("RareMonsterAlive");
    public static SpriteIconRef MagicMonster() => Cell(6, 3);
    public static SpriteIconRef NormalMonster() => Cell(0, 14);
    public static SpriteIconRef Player() => GameIcons.Get("OtherPlayer");
    public static SpriteIconRef Npc() => GameIcons.Get("NPC");
    public static SpriteIconRef ChestRare() => GameIcons.Get("RewardGenericItems");
    public static SpriteIconRef ChestUnique() => GameIcons.Get("RewardChestUnique");
    public static SpriteIconRef Transition() => GameIcons.Get("Entrance");
    public static SpriteIconRef Waypoint() => GameIcons.Get("Waypoint");
    public static SpriteIconRef Checkpoint() => GameIcons.Get("Checkpoint");
    public static SpriteIconRef MapMarker() => Cell(7, 22);
    public static SpriteIconRef QuestObject() => GameIcons.Get("QuestObject");
    public static SpriteIconRef QuestMarker() => GameIcons.Get("QuestObject");
    public static SpriteIconRef Portal() => GameIcons.Get("Portal");
    public static SpriteIconRef TownPortal() => GameIcons.Get("Portal");
    public static SpriteIconRef Stash() => GameIcons.Get("StashPlayer");
    public static SpriteIconRef Bridge() => Cell(8, 1);
    public static SpriteIconRef Landmark() => Cell(8, 29);
    public static SpriteIconRef Expedition() => GameIcons.Get("Expedition2RemnantActive");
    public static SpriteIconRef Ritual() => GameIcons.Get("RitualRune");
    public static SpriteIconRef Breach() => GameIcons.Get("Breach");
    public static SpriteIconRef Strongbox() => GameIcons.Get("Strongbox");
    public static SpriteIconRef Essence() => GameIcons.Get("Essence");
    public static SpriteIconRef Shrine() => GameIcons.Get("ShrineActive");
    public static SpriteIconRef Delirium() => GameIcons.Get("DeliriumMirror");
    public static SpriteIconRef Abyss() => GameIcons.Get("AbyssPitActive");
    public static SpriteIconRef SummoningCircle() => GameIcons.Get("BossSummoningLocationActive");
    public static SpriteIconRef Wisp() => GameIcons.Get("SpiritActivated");
    public static SpriteIconRef Ultimatum() => GameIcons.Get("UltimatumAltar");
    public static SpriteIconRef Corruption() => GameIcons.Get("CorruptionAltarActive");
    public static SpriteIconRef Lever() => GameIcons.Get("WaterwaysLever");
    public static SpriteIconRef Self() => GameIcons.Get("MyPlayer");
    public static SpriteIconRef RogueExile() => GameIcons.Get("RogueExile");
    public static SpriteIconRef Supplies() => GameIcons.Get("ConquerorsEncounter");

    /// <summary>Atlas node marker from biome / content icon type (GameHelper2 sheet).</summary>
    public static SpriteIconRef AtlasNode(int iconType, int biome)
    {
        if (iconType is > 0 and < 256)
        {
            var col = iconType % 16;
            var row = iconType / 16;
            if (col < 16 && row < 64) return Cell(col, row);
        }
        return biome switch
        {
            1 => Cell(1, 37),
            2 => Cell(4, 48),
            3 => Cell(8, 38),
            4 => Cell(6, 57),
            5 => Cell(12, 44),
            >= 6 => Cell(10, 44),
            _ => Cell(12, 44),
        };
    }

    public static SpriteIconRef Cell(int col, int row, float scale = DefaultScale)
        => SpriteIconRef.Cell(col, row, scale);

    /// <summary>Map a display-rule shape name to its icons.png cell (fallback when Sprite is unset).</summary>
    public static SpriteIconRef? ForShape(string? shape)
    {
        if (string.IsNullOrEmpty(shape)) return null;
        return ShapeSprites.TryGetValue(shape, out var spr) ? spr : null;
    }

    /// <summary>Shape names → icons.png cell (for dashboard sprite previews).</summary>
    public static IReadOnlyDictionary<string, SpriteIconRef> ShapeSpritesMap => ShapeSprites;

    private static readonly Dictionary<string, SpriteIconRef> ShapeSprites = new(StringComparer.OrdinalIgnoreCase)
    {
        // Plain white shapes, so the chosen color shows as is.
        ["Circle"] = Cell(3, 4),
        ["Diamond"] = Cell(8, 29),
        ["Star"] = Cell(5, 9),
        ["Square"] = Cell(1, 8),
        ["Plus"] = Cell(7, 22),
        ["Triangle"] = Cell(9, 10),
        ["Hexagon"] = Cell(11, 6),
        ["Pentagon"] = Cell(13, 31),
        ["Cross"] = Cell(7, 22),
        ["Ring"] = Cell(13, 31),
        ["Heart"] = Cell(9, 1),
        ["Shield"] = Cell(4, 34),
        ["Gem"] = Cell(6, 5),
        ["ArrowUp"] = Cell(9, 10),
        ["TriangleDown"] = Cell(4, 34),
        ["Exclamation"] = QuestMarker(),
        ["Droplet"] = Cell(3, 27),
        ["Waypoint"] = Waypoint(),
        ["Checkpoint"] = Checkpoint(),
        ["MapMarker"] = MapMarker(),
        ["QuestMarker"] = QuestMarker(),
        ["Portal"] = Portal(),
        ["TownPortal"] = TownPortal(),
        ["Stash"] = Stash(),
        ["Bridge"] = Bridge(),
    };
}
