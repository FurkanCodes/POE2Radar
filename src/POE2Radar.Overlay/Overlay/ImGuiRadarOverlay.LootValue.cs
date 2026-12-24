using ImGuiNET;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>Prices beside the game's own labels on dropped items.</summary>
public sealed partial class ImGuiRadarOverlay
{
    /// <summary>Where a label on the ground is now; null when it is gone or belongs to another item.</summary>
    internal Func<LootValueLabel, NumVec2, Dictionary<nint, (float X, float Y)>, Poe2Live.UiRect?>? ReadLabel { get; set; }

    private readonly Dictionary<nint, (float X, float Y)> _labelParents = new();

    private void DrawLootValues(ImDrawListPtr dl, RenderContext ctx)
    {
        if (ctx.LootValues is not { Labels.Length: > 0 } values || ReadLabel is not { } read) return;
        var s = _settings.LootValue;
        var screen = new NumVec2(ctx.WindowWidth, ctx.WindowHeight);
        var ambient = Math.Max(1f, ImGui.GetFontSize());
        var fontSize = Math.Max(10f, _settings.UiFontSize) * Math.Clamp(s.FontScale, 0.5f, 3f);
        var normal = ImGui.ColorConvertFloat4ToU32(new(ParseHexColor(s.TextColor), 1f));
        var valuable = ImGui.ColorConvertFloat4ToU32(new(ParseHexColor(s.HighlightColor), 1f));

        _labelParents.Clear();
        foreach (var label in values.Labels)
        {
            if (read(label, screen, _labelParents) is not { } at) continue;
            var middle = new NumVec2(at.X + at.W * 0.5f, at.Y + at.H * 0.5f);
            if (at.X + at.W < 0 || at.Y + at.H < 0 || at.X > screen.X || at.Y > screen.Y
                || values.Covered.Any(c => middle.X >= c.X && middle.X <= c.X + c.W && middle.Y >= c.Y && middle.Y <= c.Y + c.H)) continue;

            var size = label.Highlight ? fontSize * 1.2f : fontSize;
            var color = label.Highlight ? valuable : normal;
            var name = label.Reveal.Length > 0 ? label.Reveal + "  " : "";
            var nameWidth = name.Length > 0 ? MeasureOverlayText(name, size, ambient).X : 0f;
            var width = nameWidth + MeasurePrice(label.Price, size, ambient).X;
            var wanted = new NumVec2(at.X + at.W + 6f, middle.Y - size * 0.5f);
            if (wanted.X + width + 4f > screen.X) wanted.X = at.X - width - 6f;   // no room on the right
            var pos = _labels.Place($"loot:{label.Element}", middle, wanted);

            dl.AddRectFilled(pos - new NumVec2(4f, 2f), pos + new NumVec2(width + 4f, size + 2f), 0xC0000000u, 3f);
            if (label.Highlight) dl.AddRect(pos - new NumVec2(4f, 2f), pos + new NumVec2(width + 4f, size + 2f), color, 3f);
            if (name.Length > 0) AddTextExact(dl, ImGui.GetFont(), size, pos, color, name);
            DrawPrice(dl, size, ambient, pos + new NumVec2(nameWidth, 0f), color, label.Price);
        }
    }

    private void DrawLootValueTab(RadarSettings settings)
    {
        var s = settings.LootValue;
        var open = ImGuiTheme.BeginAccordionSection("LootValueGeneral", "Dropped items", "Shows what an item is worth next to its name on the ground.", defaultOpen: true);
        if (open)
        {
            var on = s.Enabled;
            if (ImGui.Checkbox("Show value on dropped items", ref on)) s.Enabled = on;
            ImGuiTheme.Tooltip("Currency, runes, essences, gems, tablets, omens and uniques. Items your loot filter hides get no price.");
            var names = s.NameUnidentifiedUniques;
            if (ImGui.Checkbox("Name unidentified uniques", ref names)) s.NameUnidentifiedUniques = names;
            ImGuiTheme.Tooltip("Tells from the item's picture which unique it is.");

            var min = s.HideBelowEx;
            ImGui.SetNextItemWidth(UiW(10f));
            if (ImGui.SliderFloat("Hide below (Exalted)", ref min, 0f, 100f, "%.1f", ImGuiSliderFlags.Logarithmic)) s.HideBelowEx = Math.Max(0f, min);
            ImGuiTheme.Tooltip("0 shows everything that has a price. Normal, magic and rare gear and waystones have none.");
            var high = s.HighlightMinEx;
            ImGui.SetNextItemWidth(UiW(10f));
            if (ImGui.SliderFloat("Highlight from (Exalted)", ref high, 1f, 1000f, "%.0f", ImGuiSliderFlags.Logarithmic)) s.HighlightMinEx = Math.Max(1f, high);

            ImGui.TextUnformatted("Show in");
            foreach (var (currency, title) in (ReadOnlySpan<(int, string)>)[(1, "Exalted"), (0, "Divine"), (2, "Chaos")])
            {
                ImGui.SameLine();
                if (ImGui.RadioButton(title, s.DisplayCurrency == currency)) s.DisplayCurrency = currency;
            }
        }
        ImGuiTheme.EndAccordionSection(open);

        var style = ImGuiTheme.BeginAccordionSection("LootValueStyle", "Label style", "Text size and colors.");
        if (style)
        {
            var scale = s.FontScale;
            ImGui.SetNextItemWidth(UiW(8f));
            if (ImGui.SliderFloat("Font Scale", ref scale, 0.5f, 3f, "%.2f")) s.FontScale = Math.Clamp(scale, 0.5f, 3f);
            var text = ParseHexColor(s.TextColor);
            if (ImGui.ColorEdit3("Text Color", ref text, ImGuiColorEditFlags.NoInputs)) s.TextColor = FormatHexColor3(text);
            var high = ParseHexColor(s.HighlightColor);
            if (ImGui.ColorEdit3("Highlight Color", ref high, ImGuiColorEditFlags.NoInputs)) s.HighlightColor = FormatHexColor3(high);
        }
        ImGuiTheme.EndAccordionSection(style);

        var price = ImGuiTheme.BeginAccordionSection("LootValuePriceSource", "Price Source", "Market data source and league.");
        if (price) DrawPriceSettings();
        ImGuiTheme.EndAccordionSection(price);
    }
}
