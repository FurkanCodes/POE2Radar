using ImGuiNET;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Settings;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

public sealed partial class ImGuiRadarOverlay
{
    private const float GridPerMetre = 10f;
    private const int CircleParts = 64;

    /// <summary>Where the mouse holds the map content bar while it is being dragged.</summary>
    private NumVec2 _contentBarGrip;

    /// <summary>The icons of the bar, with the number to show when there is more than one.</summary>
    internal static List<(string Name, SpriteIconRef Icon, int Count)> MapContentIcons(MapContentSummary map)
    {
        var icons = new List<(string, SpriteIconRef, int)>();
        if (map.Breaches > 0) icons.Add((map.Strongholds > 0 ? "Breach Stronghold" : "Breach", SpriteCatalog.Breach(), map.Breaches));
        if (map.Abyss) icons.Add(("Abyss", SpriteCatalog.Abyss(), 1));
        if (map.Ritual) icons.Add(("Ritual", SpriteCatalog.Ritual(), 1));
        if (map.Runestones) icons.Add(("Runestones", SpriteCatalog.Expedition(), 1));
        if (map.Essence) icons.Add(("Essences", SpriteCatalog.Essence(), 1));
        if (map.Spirit) icons.Add(("Azmeri spirit", SpriteCatalog.Wisp(), 1));
        if (map.Supplies > 0) icons.Add(("Supplies", SpriteCatalog.Supplies(), map.Supplies));
        return icons;
    }

    private void DrawMapContentBar(ImDrawListPtr dl, RenderContext ctx)
    {
        if (ctx.MapContentStyle is not { ShowBar: true } style || !ctx.MapContent.Any || ctx.RadarHidden) return;
        IconAtlas.EnsureInitialized(this);
        var icons = MapContentIcons(ctx.MapContent);
        var size = Math.Clamp(style.IconSize, 16f, 128f);
        var step = size * 1.15f;
        var pad = size * 0.15f;
        var width = icons.Count * step + pad;
        var height = size + 2 * pad;
        var bar = new NumVec2(width, height);
        var screen = new NumVec2(ctx.WindowWidth, ctx.WindowHeight);
        var at = DragContentBar(style, bar, screen, out var held);
        dl.AddRectFilled(at, at + bar, ColorU32(0, 0, 0, held ? 0.7f : 0.45f), size * 0.2f);
        if (held) dl.AddRect(at, at + bar, ColorU32(255, 255, 255, 0.6f), size * 0.2f);

        var mouse = ImGui.GetMousePos();
        for (var i = 0; i < icons.Count; i++)
        {
            var (name, icon, count) = icons[i];
            var min = at + new NumVec2(pad + i * step, pad);
            var max = min + new NumVec2(size);
            if (IconAtlas.TryGet(icon, out var picture)) dl.AddImage(picture.TextureId, min, max, picture.UV0, picture.UV1);
            if (count > 1) OutlinedText(dl, max - new NumVec2(size * 0.3f, ImGui.GetFontSize()), count.ToString());
            if (mouse.X >= min.X && mouse.X < max.X && mouse.Y >= min.Y && mouse.Y < max.Y)
                OutlinedText(dl, new NumVec2((min.X + max.X - ImGui.CalcTextSize(name).X) / 2f, at.Y + height + 2f), name);
        }

        static void OutlinedText(ImDrawListPtr dl, NumVec2 at, string text)
        {
            foreach (var (x, y) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1) }) dl.AddText(at + new NumVec2(x, y), 0xFF000000u, text);
            dl.AddText(at, 0xFFFFFFFFu, text);
        }
    }

    /// <summary>Lets the mouse move the bar, and saves the place when it is let go. Returns the bar's top left corner.</summary>
    private NumVec2 DragContentBar(MapContentSettings style, NumVec2 bar, NumVec2 screen, out bool held)
    {
        var at = ContentBarCorner(style, bar, screen);
        // An empty window over the bar: only over one of our windows does the mouse reach the overlay instead of the game.
        ImGui.SetNextWindowPos(at);
        ImGui.SetNextWindowSize(bar);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, NumVec2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, NumVec2.One);
        ImGui.Begin("##MapContentBar", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoBringToFrontOnFocus);
        ImGui.InvisibleButton("##drag", bar);
        if (ImGui.IsItemActivated()) _contentBarGrip = ImGui.GetMousePos() - at;
        held = ImGui.IsItemActive();
        if (held && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            PlaceContentBar(style, ImGui.GetMousePos() - _contentBarGrip, bar, screen);
            at = ContentBarCorner(style, bar, screen);
        }
        if (ImGui.IsItemDeactivated()) _enqueue(_settings.Save);
        held |= ImGui.IsItemHovered();
        ImGui.End();
        ImGui.PopStyleVar(2);
        return at;
    }

    /// <summary>Top left corner of the bar, always fully on the screen.</summary>
    internal static NumVec2 ContentBarCorner(MapContentSettings style, NumVec2 bar, NumVec2 screen)
        => NumVec2.Clamp(new(screen.X * style.PositionX - bar.X / 2f, screen.Y * style.PositionY), NumVec2.Zero, NumVec2.Max(NumVec2.Zero, screen - bar));

    /// <summary>Remembers a corner as a share of the screen, so the bar keeps its place at another resolution.</summary>
    internal static void PlaceContentBar(MapContentSettings style, NumVec2 corner, NumVec2 bar, NumVec2 screen)
    {
        if (screen.X <= 0f || screen.Y <= 0f) return;
        corner = NumVec2.Clamp(corner, NumVec2.Zero, NumVec2.Max(NumVec2.Zero, screen - bar));
        style.PositionX = (corner.X + bar.X / 2f) / screen.X;
        style.PositionY = corner.Y / screen.Y;
    }

    /// <summary>Circle on the ground around each ritual wisp, in another color while the player is inside.</summary>
    private void DrawRitualWispRanges(ImDrawListPtr dl, RenderContext ctx)
    {
        if (ctx.RitualWisps is not { Length: > 0 } wisps || ctx.RitualStyle is not { ShowWispRange: true } style
            || ctx.CameraMatrix is not { Length: >= 16 } matrix || ShouldDrawLargeMapOverlay(ctx.Map)) return;

        var radius = Math.Clamp(style.WispRangeMeters, 0.5f, 20f) * GridPerMetre;
        foreach (var wisp in wisps)
        {
            var world = WorldNow(wisp.Entity, wisp.Render, wisp.World);
            var inside = NumVec2.Distance(new NumVec2(world.X, world.Y) / Poe2.WorldToGridRatio, ctx.PlayerGrid) <= radius;
            var complete = true;
            for (var i = 0; i < CircleParts && complete; i++)
            {
                var (sin, cos) = MathF.SinCos(i * MathF.Tau / CircleParts);
                complete = TryProjectAmanamu(
                    new(world.X + radius * Poe2.WorldToGridRatio * cos, world.Y + radius * Poe2.WorldToGridRatio * sin, wisp.TerrainHeight),
                    matrix, ctx.WindowWidth, ctx.WindowHeight, out var point, out _);
                if (complete) dl.PathLineTo(point);
            }
            if (complete) dl.PathStroke(ColorU32(inside ? style.WispInsideColor : style.WispOutsideColor, 0.95f), ImDrawFlags.Closed, 3f);
            else dl.PathClear();
        }
    }

    private void DrawMapContentSettings(MapContentSettings s)
    {
        var open = ImGuiTheme.BeginAccordionSection("MapContent", "Map content", "What this map holds, before you find it.", defaultOpen: true);
        if (open)
        {
            bool bar = s.ShowBar; ImGui.Checkbox("Show what the map holds", ref bar); s.ShowBar = bar;
            ImGuiTheme.Tooltip(SettingHints.MapContent.ShowBar);
            if (bar)
            {
                s.IconSize = Slider("Icon size##content", s.IconSize, 16f, 128f, "%.0f px", SettingHints.MapContent.IconSize);
                s.PositionX = Slider("Left to right##content", s.PositionX, 0f, 1f, "%.2f", SettingHints.MapContent.PositionX);
                s.PositionY = Slider("Top to bottom##content", s.PositionY, 0f, 1f, "%.2f", SettingHints.MapContent.PositionY);
            }
            bool early = s.ShowEarlyLocations; ImGui.Checkbox("Find Breach and Abyss early", ref early); s.ShowEarlyLocations = early;
            ImGuiTheme.Tooltip(SettingHints.MapContent.ShowEarlyLocations);
        }
        ImGuiTheme.EndAccordionSection(open);
    }

    private void DrawWispSettings(RitualSettings s)
    {
        var open = ImGuiTheme.BeginAccordionSection("RitualWisps", "Wisp range", defaultOpen: true);
        if (open)
        {
            bool on = s.ShowWispRange; ImGui.Checkbox("Circle around ritual wisps", ref on); s.ShowWispRange = on;
            ImGuiTheme.Tooltip(SettingHints.MapContent.WispRange);
            s.WispRangeMeters = Slider("Range##wisp", s.WispRangeMeters, 0.5f, 10f, "%.1f m", SettingHints.MapContent.WispRangeMeters);
            var inside = ParseHexColor(s.WispInsideColor);
            if (ImGui.ColorEdit3("Inside##wisp", ref inside, ImGuiColorEditFlags.NoInputs)) s.WispInsideColor = FormatHexColor3(inside);
            ImGui.SameLine();
            var outside = ParseHexColor(s.WispOutsideColor);
            if (ImGui.ColorEdit3("Outside##wisp", ref outside, ImGuiColorEditFlags.NoInputs)) s.WispOutsideColor = FormatHexColor3(outside);
        }
        ImGuiTheme.EndAccordionSection(open);
    }

    private static float Slider(string label, float value, float min, float max, string format, string hint)
    {
        ImGui.SetNextItemWidth(UiW());
        ImGui.SliderFloat(label, ref value, min, max, format);
        ImGuiTheme.Tooltip(hint);
        return value;
    }
}
