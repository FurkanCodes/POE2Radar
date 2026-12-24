using POE2Radar.Overlay.Web;

namespace POE2Radar.Overlay.Config;

/// <summary>
/// Moves an older config to the current radar look: the game's own icon for each kind, in its own colors.
/// Old defaults tinted icons that already had a color and reused a few icons for many things. Only values that still equal an old default change; anything picked
/// by the user stays.
/// </summary>
internal static class RadarLook
{
    /// <summary>Raise this when a default icon or color changes, so existing configs follow.</summary>
    public const int Version = 3;

    /// <summary>Icons were too small to recognize up to version 2; larger sizes picked by the user stay.</summary>
    public const float IconScale = 1.5f;

    /// <summary>White draws an icon in its own colors.</summary>
    private const string OwnColors = "#FFFFFF";

    // Icons the old defaults used. A rule showing anything else was edited by hand.
    private static readonly HashSet<(int Col, int Row)> OldIcons =
    [
        (0, 0), (2, 0), (3, 0), (5, 0), (6, 0), (7, 0), (5, 11), (0, 14), (1, 37), (5, 38), (8, 38),
        (10, 44), (11, 44), (12, 44), (7, 45), (4, 48), (4, 57), (6, 57),
        // Version 1
        (4, 0), (9, 0), (10, 0), (11, 0), (4, 1), (5, 1), (7, 1), (8, 1), (6, 2), (6, 3), (3, 11), (8, 11), (8, 12),
        (1, 13), (5, 14), (13, 14), (7, 22), (8, 29), (12, 35), (10, 37), (11, 37), (9, 38), (12, 38), (0, 39), (1, 39),
        (11, 39), (12, 39), (13, 39), (2, 40), (4, 40), (7, 40), (9, 40), (12, 40), (1, 41), (7, 41), (7, 44),
    ];

    private sealed record Look(SpriteIconRef Icon, string Color, params string[] OldColors);

    private static readonly Dictionary<string, Look> Rules = new(StringComparer.OrdinalIgnoreCase)
    {
        // Monsters and people
        ["Boss"] = new(SpriteCatalog.Boss(), OwnColors, "#FF7300"),
        ["Monster · Rare"] = new(SpriteCatalog.RareMonster(), OwnColors, "#FFD926"),
        ["Monster · Magic"] = new(SpriteCatalog.MagicMonster(), OwnColors, "#73A6FF"),
        ["Monster · Normal"] = new(SpriteCatalog.NormalMonster(), OwnColors, "#FF3333"),
        ["Rogue Exile"] = new(SpriteCatalog.RogueExile(), OwnColors, "#FF8866"),
        ["Player"] = new(SpriteCatalog.Player(), OwnColors, "#4DF2FF"),
        ["ServerIcon · PartyMember"] = new(GameIcons.Get("PartyMember"), OwnColors, "#4DF2FF"),
        ["NPC"] = new(SpriteCatalog.Npc(), OwnColors, "#FFD933", "#FFDD33"),

        // Places
        ["Waypoint"] = new(SpriteCatalog.Waypoint(), OwnColors, "#00FFFF", "#8CBFFF"),
        ["ServerIcon · Waypoint"] = new(SpriteCatalog.Waypoint(), OwnColors, "#00CCFF"),
        ["Checkpoint"] = new(SpriteCatalog.Checkpoint(), OwnColors, "#00CCFF"),
        ["Checkpoint_Endgame"] = new(SpriteCatalog.Checkpoint(), OwnColors, "#00CCFF"),
        ["Checkpoint_Endgame_Boss"] = new(GameIcons.Get("BossCheckpointActive"), OwnColors, "#00CCFF"),
        ["ServerIcon · Checkpoint"] = new(SpriteCatalog.Checkpoint(), OwnColors, "#FFD966"),
        ["Transition"] = new(SpriteCatalog.Transition(), OwnColors, "#66FF99"),
        ["ServerIcon · Entrance"] = new(SpriteCatalog.Transition(), OwnColors, "#66FF99"),
        ["Bridge"] = new(SpriteCatalog.Bridge(), OwnColors, "#66FF99"),
        ["Portal"] = new(SpriteCatalog.Portal(), OwnColors, "#CC99FF", "#B38CFF"),
        ["Town Portal"] = new(SpriteCatalog.TownPortal(), OwnColors, "#CC99FF"),
        ["ServerIcon · Portal"] = new(SpriteCatalog.Portal(), OwnColors, "#B38CFF"),
        ["Stash"] = new(SpriteCatalog.Stash(), OwnColors, "#FFCC00"),
        ["Quest object"] = new(SpriteCatalog.QuestObject(), OwnColors, "#FFD966", "#FFFF00"),
        ["Quest marker"] = new(SpriteCatalog.QuestMarker(), OwnColors, "#FFD966", "#FFFF33"),
        ["Map marker"] = new(SpriteCatalog.MapMarker(), "#8CBFFF"),
        ["Point of Interest"] = new(SpriteCatalog.MapMarker(), "#8CBFFF"),
        ["ServerIcon · Other"] = new(SpriteCatalog.MapMarker(), "#FFD700"),
        ["DoorLever"] = new(SpriteCatalog.Lever(), OwnColors, "#33E0FF"),

        // Chests
        ["chests"] = new(SpriteCatalog.Strongbox(), OwnColors, "#FFD926"),
        ["Chest · Unique"] = new(SpriteCatalog.ChestUnique(), OwnColors, "#FF7300"),
        ["Chest · Rare"] = new(SpriteCatalog.ChestRare(), OwnColors, "#FFD926", "#FFFF77"),
        ["ServerIcon · Chest"] = new(SpriteCatalog.ChestRare(), OwnColors, "#FFD926"),
        ["VaalStoneUrn"] = new(SpriteCatalog.ChestRare(), OwnColors, "#FFD926"),
        ["Type override: VaalStoneChest"] = new(SpriteCatalog.ChestRare(), OwnColors, "#FFD926"),
        ["Strongbox"] = new(SpriteCatalog.Strongbox(), OwnColors, "#FF9933", "#FFB300"),
        ["ServerIcon · Strongbox"] = new(SpriteCatalog.Strongbox(), OwnColors, "#FFB300"),
        ["Strongbox · Unique"] = new(SpriteCatalog.ChestUnique(), OwnColors, "#FFD700"),
        ["Strongbox · Landmark"] = new(GameIcons.Get("RewardChestGeneric"), OwnColors, "#FF7043"),
        ["Strongbox · Cartographer"] = new(GameIcons.Get("RewardChestMaps"), OwnColors, "#5C9EFF"),
        ["Strongbox · Arcane"] = new(GameIcons.Get("RewardChestCurrency"), OwnColors, "#A64DFF"),
        ["Strongbox · Armourer"] = new(GameIcons.Get("RewardChestArmour"), OwnColors, "#8899AA"),
        ["Strongbox · Jeweller"] = new(GameIcons.Get("RewardChestGems"), OwnColors, "#FF66CC"),
        ["Strongbox · Divination"] = new(GameIcons.Get("RewardChestDivination"), OwnColors, "#CC9966"),
        ["Strongbox · Expedition"] = new(GameIcons.Get("RewardChestExpedition"), OwnColors, "#1FA89A"),
        ["Strongbox · Researcher"] = new(GameIcons.Get("Strongbox"), OwnColors, "#7DFF7D"),
        ["Strongbox · Abyss"] = new(GameIcons.Get("RewardChestAbyss"), OwnColors, "#33CCCC"),

        // League mechanics
        ["Shrine"] = new(SpriteCatalog.Shrine(), OwnColors, "#99FF99", "#7DFF7D"),
        ["Essence"] = new(SpriteCatalog.Essence(), OwnColors, "#33E0FF"),
        ["Expedition"] = new(SpriteCatalog.Expedition(), OwnColors, "#CC8833", "#26E6D9"),
        ["Expedition2Encounter"] = new(GameIcons.Get("Expedition2RemnantActive"), OwnColors, "#EDEDED"),
        ["ExpeditionDetonator"] = new(GameIcons.Get("ExpeditionDetonator"), OwnColors, "#33E0FF"),
        ["ExpeditionMarker"] = new(GameIcons.Get("ExpeditionPOI"), OwnColors, "#33E0FF"),
        ["RuneRock_Controller"] = new(SpriteIconRef.Cell(7, 41, 1.25f), OwnColors, "#33E0FF"),
        ["Ritual"] = new(SpriteCatalog.Ritual(), OwnColors, "#FF3333", "#FF3355"),
        ["ServerIcon · Ritual"] = new(SpriteCatalog.Ritual(), OwnColors, "#FF3355"),
        ["BloodPool"] = new(SpriteCatalog.Ritual(), OwnColors, "#FF3333"),
        ["Breach"] = new(SpriteCatalog.Breach(), OwnColors, "#A64DFF"),
        ["ServerIcon · Breach"] = new(SpriteCatalog.Breach(), OwnColors, "#A64DFF"),
        ["BrequelInitiator"] = new(SpriteCatalog.Breach(), OwnColors, "#33E0FF"),
        ["UnstableBrequelSpawner"] = new(SpriteCatalog.Breach(), OwnColors, "#A64DFF"),
        ["FingerDemon@"] = new(SpriteCatalog.Breach(), OwnColors, "#A64DFF"),
        ["Abyss"] = new(SpriteCatalog.Abyss(), OwnColors, "#33CCCC"),
        ["ServerIcon · Abyss"] = new(SpriteCatalog.Abyss(), OwnColors, "#33CCCC"),
        ["Delirium"] = new(SpriteCatalog.Delirium(), OwnColors, "#9B59B6"),
        ["Ultimatum"] = new(SpriteCatalog.Ultimatum(), OwnColors, "#FF5533"),
        ["Corruption"] = new(SpriteCatalog.Corruption(), OwnColors, "#66CC33"),
        ["Summoning Circle"] = new(SpriteCatalog.SummoningCircle(), OwnColors, "#E0B341"),
        ["Supplies"] = new(SpriteCatalog.Supplies(), OwnColors),
        ["IncursionPedestalEncounter"] = new(GameIcons.Get("IncursionMedallion"), OwnColors),
        ["Wisp"] = new(SpriteCatalog.Wisp(), OwnColors, "#A06CFF"),
    };

    /// <summary>
    /// Icon and color for something the game itself marks on the map: its exact icon, for example the kind of
    /// boss or an already opened chest. A rule whose icon or color was changed by the user keeps that part.
    /// </summary>
    public static (SpriteIconRef Icon, string Color)? GameIconFor(string? gameIcon, DisplayRule? rule)
    {
        if (GameIcons.Find(gameIcon) is not { } icon) return null;
        if (rule is null) return (icon, OwnColors);
        if (!Rules.TryGetValue(rule.Name, out var look)) return null;
        if (rule.Sprite is not null && !SameIcon(rule.Sprite, look.Icon)) return null;
        icon.Scale = rule.Sprite?.Scale ?? icon.Scale;
        return (icon, rule.Color.Equals(look.Color, StringComparison.OrdinalIgnoreCase) ? OwnColors : rule.Color);
    }

    public static bool Apply(IEnumerable<DisplayRule> rules)
    {
        var changed = false;
        foreach (var rule in rules)
        {
            if (rule.Hide || !Rules.TryGetValue(rule.Name, out var look)) continue;
            if (IsOldIcon(rule.Sprite) && !SameIcon(rule.Sprite, look.Icon))
            {
                rule.Sprite = SpriteIconRef.Cell(look.Icon.Col, look.Icon.Row, rule.Sprite?.Scale ?? look.Icon.Scale);
                changed = true;
            }
            if (!look.OldColors.Contains(rule.Color, StringComparer.OrdinalIgnoreCase)) continue;
            rule.Color = look.Color;
            changed = true;
        }
        return changed;
    }

    /// <summary>Same update for the fallback styles, plus the terrain outline when it was never recolored.</summary>
    public static void Apply(RadarSettings settings)
    {
        var defaults = new RadarStyles();
        var s = settings.Styles;
        if (settings.RadarLookVersion < 3) settings.GlobalIconScale = Math.Max(settings.GlobalIconScale, IconScale);
        Update(s.MonsterNormal, defaults.MonsterNormal, "#FF3333");
        Update(s.MonsterMagic, defaults.MonsterMagic, "#73A6FF");
        Update(s.MonsterRare, defaults.MonsterRare, "#FFD926");
        Update(s.MonsterUnique, defaults.MonsterUnique, "#FF7300");
        Update(s.Player, defaults.Player, "#4DF2FF");
        Update(s.Npc, defaults.Npc, "#FFD933");
        Update(s.ChestRare, defaults.ChestRare, "#FFFF77", "#FFD926");
        Update(s.ChestUnique, defaults.ChestUnique, "#FF7300");
        Update(s.Transition, defaults.Transition, "#66FF99");
        Update(s.Poi, defaults.Poi);
        Update(s.Landmark, defaults.Landmark);
        Update(s.ServerIcon, defaults.ServerIcon);

        // Red was the shipped default together with terrain off; cyan is the older code default.
        var terrain = settings.Terrain;
        if (terrain.EdgeColor.Equals("#FF0000", StringComparison.OrdinalIgnoreCase)
            || terrain.EdgeColor.Equals("#3CDCFF", StringComparison.OrdinalIgnoreCase))
        {
            settings.Terrain = new TerrainSettings();
            settings.ShowTerrain = true;
        }

        static void Update(IconStyle style, IconStyle look, params string[] oldColors)
        {
            if (IsOldIcon(style.Sprite)) style.Sprite = look.Sprite?.Clone();
            if (oldColors.Contains(style.Color, StringComparer.OrdinalIgnoreCase)) style.Color = look.Color;
        }
    }

    private static bool IsOldIcon(SpriteIconRef? icon) => icon is null || OldIcons.Contains((icon.Col, icon.Row));
    private static bool SameIcon(SpriteIconRef? a, SpriteIconRef b) => a is not null && a.Col == b.Col && a.Row == b.Row;
}
