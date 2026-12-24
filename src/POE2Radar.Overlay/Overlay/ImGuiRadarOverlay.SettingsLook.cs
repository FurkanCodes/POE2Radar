using System.Numerics;
using ImGuiNET;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>Frame of the settings window: its size, the page list on the left with an icon per page, and the page title.</summary>
public sealed partial class ImGuiRadarOverlay
{
    private const float NavRowHeight = 40f, NavIconSize = 32f, PageIconSize = 48f;
    private const int AtlasPictureHeight = 64;

    private sealed record SettingsPage(string Name, string Icon, string About);

    /// <summary>Icon is a name from the game's map icons (<see cref="GameIcons"/>), or an Atlas picture when it starts with "atlas:".</summary>
    private static readonly (string Group, SettingsPage[] Pages)[] SettingsPages =
    [
        ("OVERLAY",
        [
            new("Radar", "MyPlayer", "Icons, monsters, terrain and paths on the map and minimap."),
            new("Performance", "WaterwaysLever", "Frame rate, smoothing, on-screen metrics and text size."),
            new("HP Bars", "HealingWell", "Health bars above monsters."),
            new("Flask", "FlaskFountainFull", "Automatic flasks."),
        ]),
        ("PLUGINS",
        [
            new("Campaign Helper", "QuestObject", "Step-by-step guide through the campaign."),
            new("Loot Value", "RewardJewellery", "Prices on items lying on the ground."),
            new("Stash Value", "RewardChestCurrency", "Prices on the items in your stash."),
            new("Stash Utility", "StashPlayer", "Highlights good and dangerous waystones and tablets."),
            new("Crafting Assistant", "CraftingBench", "Helps to craft waystones."),
            new("Pickup Helper", "RewardGenericItems", "Picks up what your loot filter shows."),
            new("Loot Tracker", "RewardCurrency", "What you earned in this session."),
            new("Farming Stats", "atlas:ItemQuantity", "Which maps and content pay best, over all sessions."),
            new("Conquerors", "ConquerorsEncounter", "Suggests an army for the battles on the world map."),
            new("Amanamu Alert", "AbyssPitActive", "Warns about Amanamu's void clouds."),
            new("Ritual", "atlas:AtlasIconContentRitual", "Prices and alerts in the ritual window."),
            new("Runecraft", "Expedition2RemnantActive", "Rune prices, monoliths and expedition routes."),
            new("Sekhema", "Sanctum", "Room advice for the Trial of the Sekhemas."),
        ]),
        ("WORLD", [new("Atlas", "atlas:Mapnode", "Map names, content icons and routes on the Atlas.")]),
        ("SYSTEM", [new("Hotkeys", "LabyrinthLever", "Keys for everything the overlay can do.")]),
    ];

    /// <summary>Pictures for the Atlas path categories that come with the app. Others get the plain map picture.</summary>
    private static readonly Dictionary<string, string> AtlasGroupIcons = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Search"] = "atlasmasterybiome",
        ["Map content"] = "ItemQuantity",
        ["Lineage Maps"] = "greedshrinenoteble",
        ["Corrupted Nexus"] = "AtlasIconContentCorruption",
        ["Grand Mirror"] = "AtlasIconContentGigaMirror",
        ["Atlas Progression"] = "ElderShaperNotable1",
        ["Quests"] = "BossMapDrops",
        ["Ritual"] = "AtlasIconContentRitual",
        ["Breach"] = "AtlasIconContentBreach",
        ["Expedition"] = "AtlasIconContentExpedition",
        ["Abyss"] = "AtlasIconContentAbyss",
        ["Temple"] = "AtlasIconContentIncursion",
        ["Citadels"] = "AtlasIconContentMapBoss",
        ["Towers"] = "captivatedinterestkeystone",
        ["Good"] = "ItemQuantity",
        ["Unique Maps"] = "ItemQuantityandRarity",
    };

    /// <summary>Large by default, but never larger than the game window; the user can resize it down to the minimum.</summary>
    internal static NumVec2 SettingsWindowSize(float screenWidth, float screenHeight)
        => new(
            Math.Min(Math.Clamp(screenWidth * 0.5f, 980f, 1500f), Math.Max(400f, screenWidth - 40f)),
            Math.Min(Math.Clamp(screenHeight * 0.75f, 660f, 1150f), Math.Max(300f, screenHeight - 60f)));

    private static void PushSettingsSpacing()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new NumVec2(18f, 16f));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new NumVec2(10f, 7f));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new NumVec2(12f, 10f));
    }

    private static void PopSettingsSpacing() => ImGui.PopStyleVar(3);

    private void DrawSettingsNavItem(SettingsPage page)
    {
        var selected = string.Equals(_activeSettingsTab, page.Name, StringComparison.Ordinal);
        if (selected)
        {
            var accent = ImGuiTheme.Accent;
            ImGui.PushStyleColor(ImGuiCol.Header, accent with { W = 0.28f });
            ImGui.PushStyleColor(ImGuiCol.HeaderHovered, accent with { W = 0.38f });
        }
        var at = ImGui.GetCursorScreenPos();
        if (ImGui.Selectable("##nav_" + page.Name, selected, ImGuiSelectableFlags.None, new NumVec2(0f, NavRowHeight)) && !selected)
        {
            _activeSettingsTab = page.Name;
            lock (_settingsLock) _settings.LastSettingsTab = page.Name;
            ImGuiTheme.CollapseSectionsOnNextDraw = true;
        }
        if (selected) ImGui.PopStyleColor(2);

        var dl = ImGui.GetWindowDrawList();
        DrawPageIcon(dl, page.Icon, at + new NumVec2(6f, (NavRowHeight - NavIconSize) * 0.5f), NavIconSize);
        dl.AddText(
            at + new NumVec2(NavIconSize + 18f, (NavRowHeight - ImGui.GetTextLineHeight()) * 0.5f),
            ImGui.GetColorU32(ImGuiCol.Text), page.Name);
    }

    private void DrawSettingsPageTitle()
    {
        var page = SettingsPages.SelectMany(g => g.Pages).FirstOrDefault(p => p.Name == _activeSettingsTab) ?? SettingsPages[0].Pages[0];
        var at = ImGui.GetCursorScreenPos();
        var line = ImGui.GetTextLineHeight();
        var dl = ImGui.GetWindowDrawList();
        DrawPageIcon(dl, page.Icon, at, PageIconSize);
        var text = at + new NumVec2(PageIconSize + 14f, (PageIconSize - line * 2f - 4f) * 0.5f);
        dl.AddText(text, ImGui.GetColorU32(ImGuiTheme.Accent), page.Name);
        dl.AddText(text + new NumVec2(0f, line + 4f), ImGui.GetColorU32(ImGuiTheme.TextMuted), page.About);
        ImGui.Dummy(new NumVec2(1f, PageIconSize));
        ImGui.Separator();
        ImGui.Spacing();
    }

    private void DrawPageIcon(ImDrawListPtr dl, string icon, NumVec2 at, float size)
    {
        var end = at + new NumVec2(size, size);
        if (icon.StartsWith("atlas:", StringComparison.Ordinal))
        {
            if (TryGetAtlasPicture(icon["atlas:".Length..], out var picture))
                dl.AddImageRounded(picture.Id, at, end, NumVec2.Zero, NumVec2.One, 0xFFFFFFFF, size * 0.2f);
            return;
        }
        IconAtlas.EnsureInitialized(this);   // the map may not have been drawn yet
        if (IconAtlas.TryGet(GameIcons.Find(icon), out var tex))
            dl.AddImage(tex.TextureId, at, end, tex.UV0, tex.UV1);
    }

    private bool TryGetAtlasPicture(string? name, out TextureRegistry.TextureHandle picture)
    {
        picture = default;
        return AtlasContentIcons.TryGetPath(name, out var path) && _textures.TryGet(this, path, out picture, AtlasPictureHeight) && picture.Height > 0;
    }

    /// <summary>A small picture in front of the next text on this line.</summary>
    private void AtlasPictureInline(string? name)
    {
        if (!TryGetAtlasPicture(name, out var picture)) return;
        var size = ImGui.GetFrameHeight();
        ImGui.Image(picture.Id, new NumVec2(size * picture.Width / picture.Height, size));
        ImGui.SameLine();
    }
}
