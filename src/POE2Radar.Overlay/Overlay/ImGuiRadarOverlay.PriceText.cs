using System.Numerics;
using ImGuiNET;
using POE2Radar.Overlay.Pricing;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>Prices with the icon of the currency in place of "div", "ex" or "c". Without the icon file the text stays.</summary>
public sealed partial class ImGuiRadarOverlay
{
    private const float PriceIconScale = 1.15f;
    private const float PriceIconGap = 2f;

    private bool TryPriceIcon(string text, out string amount, out TextureRegistry.TextureHandle icon)
    {
        icon = default;
        return PriceText.TrySplit(text, out amount, out var file)
            && _textures.TryGet(this, RitualCurrencyIcons.PathFor(file), out icon)
            && icon.Height > 0;
    }

    private NumVec2 MeasurePrice(string text, float fontPx, float ambient)
    {
        if (!TryPriceIcon(text, out var amount, out var icon)) return MeasureOverlayText(text, fontPx, ambient);
        var size = MeasureOverlayText(amount, fontPx, ambient);
        return size with { X = size.X + PriceIconGap + fontPx * PriceIconScale * icon.Width / icon.Height };
    }

    /// <summary>Text with a shadow, and the icon behind it. The positions are not rounded, so moving labels stay smooth.</summary>
    private void DrawPrice(ImDrawListPtr dl, float fontPx, float ambient, NumVec2 at, uint color, string text)
    {
        const uint shadow = 0xCC000000u;
        var font = ImGui.GetFont();
        var hasIcon = TryPriceIcon(text, out var amount, out var icon);
        var shown = hasIcon ? amount : text;
        AddTextExact(dl, font, fontPx, at + new NumVec2(1f, 1f), shadow, shown);
        AddTextExact(dl, font, fontPx, at, color, shown);
        if (!hasIcon) return;

        var size = MeasureOverlayText(shown, fontPx, ambient);
        var height = fontPx * PriceIconScale;
        var min = new NumVec2(at.X + size.X + PriceIconGap, at.Y + (size.Y - height) * 0.5f);
        dl.AddImage(icon.Id, min, min + new NumVec2(height * icon.Width / icon.Height, height));
    }

    /// <summary>The same inside a window. Counts as one item, so tooltips and SameLine work on all of it.</summary>
    private void PriceInline(Vector4 color, string text, string before = "", string after = "")
    {
        if (!TryPriceIcon(text, out var amount, out var icon))
        {
            ImGui.TextColored(color, before + text + after);
            return;
        }

        ImGui.BeginGroup();
        ImGui.TextColored(color, before + amount);
        ImGui.SameLine(0f, PriceIconGap);
        var height = ImGui.GetTextLineHeight();
        ImGui.Image(icon.Id, new NumVec2(height * icon.Width / icon.Height, height), NumVec2.Zero, NumVec2.One,
            new Vector4(1f, 1f, 1f, color.W));
        if (after.Length > 0)
        {
            ImGui.SameLine(0f, 0f);
            ImGui.TextColored(color, after);
        }
        ImGui.EndGroup();
    }

    private static Vector4 PlainTextColor => ImGui.GetStyle().Colors[(int)ImGuiCol.Text];
    private static Vector4 DimTextColor => ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled];
}
