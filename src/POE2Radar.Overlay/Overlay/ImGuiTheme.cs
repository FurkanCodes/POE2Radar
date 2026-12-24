using System.Numerics;
using ImGuiNET;

namespace POE2Radar.Overlay;

/// <summary>Central dark theme for in-game ImGui windows — ported from GameHelper with POE2Radar accents.</summary>
internal static class ImGuiTheme
{
    internal static readonly Vector4 Accent = new(0.30f, 0.85f, 0.95f, 1f);
    internal static readonly Vector4 AccentMuted = new(0.22f, 0.62f, 0.72f, 1f);
    internal static readonly Vector4 TextMuted = new(0.65f, 0.68f, 0.75f, 1f);
    internal static readonly Vector4 SectionBg = new(0.14f, 0.15f, 0.19f, 1f);

    internal const float TooltipWrapFactor = 35f;

    internal static void Apply()
    {
        ImGui.StyleColorsDark();
        var style = ImGui.GetStyle();
        style.WindowRounding = 6f;
        style.ChildRounding = 5f;
        style.FrameRounding = 4f;
        style.PopupRounding = 5f;
        style.ScrollbarRounding = 5f;
        style.GrabRounding = 4f;
        style.TabRounding = 4f;
        style.WindowPadding = new Vector2(14f, 12f);
        style.FramePadding = new Vector2(8f, 5f);
        style.ItemSpacing = new Vector2(10f, 7f);
        style.ItemInnerSpacing = new Vector2(8f, 5f);
        style.ScrollbarSize = 14f;
        style.IndentSpacing = 18f;

        var colors = style.Colors;
        colors[(int)ImGuiCol.Text] = new Vector4(0.92f, 0.93f, 0.96f, 1f);
        colors[(int)ImGuiCol.TextDisabled] = TextMuted;
        colors[(int)ImGuiCol.WindowBg] = new Vector4(0.10f, 0.11f, 0.14f, 0.97f);
        colors[(int)ImGuiCol.ChildBg] = new Vector4(0.12f, 0.13f, 0.17f, 1f);
        colors[(int)ImGuiCol.PopupBg] = new Vector4(0.11f, 0.12f, 0.16f, 0.98f);
        colors[(int)ImGuiCol.Border] = new Vector4(0.22f, 0.24f, 0.30f, 0.55f);
        colors[(int)ImGuiCol.FrameBg] = new Vector4(0.16f, 0.17f, 0.22f, 1f);
        colors[(int)ImGuiCol.FrameBgHovered] = new Vector4(0.20f, 0.22f, 0.28f, 1f);
        colors[(int)ImGuiCol.FrameBgActive] = new Vector4(0.24f, 0.26f, 0.33f, 1f);
        colors[(int)ImGuiCol.TitleBg] = new Vector4(0.09f, 0.10f, 0.13f, 1f);
        colors[(int)ImGuiCol.TitleBgActive] = new Vector4(0.14f, 0.16f, 0.22f, 1f);
        colors[(int)ImGuiCol.MenuBarBg] = new Vector4(0.11f, 0.12f, 0.16f, 1f);
        colors[(int)ImGuiCol.ScrollbarBg] = new Vector4(0.10f, 0.11f, 0.14f, 0.6f);
        colors[(int)ImGuiCol.ScrollbarGrab] = new Vector4(0.28f, 0.30f, 0.38f, 1f);
        colors[(int)ImGuiCol.ScrollbarGrabHovered] = new Vector4(0.34f, 0.36f, 0.44f, 1f);
        colors[(int)ImGuiCol.ScrollbarGrabActive] = Accent;
        colors[(int)ImGuiCol.CheckMark] = Accent;
        colors[(int)ImGuiCol.SliderGrab] = AccentMuted;
        colors[(int)ImGuiCol.SliderGrabActive] = Accent;
        colors[(int)ImGuiCol.Button] = new Vector4(0.20f, 0.22f, 0.30f, 1f);
        colors[(int)ImGuiCol.ButtonHovered] = new Vector4(0.26f, 0.30f, 0.40f, 1f);
        colors[(int)ImGuiCol.ButtonActive] = AccentMuted;
        colors[(int)ImGuiCol.Header] = new Vector4(0.18f, 0.20f, 0.28f, 1f);
        colors[(int)ImGuiCol.HeaderHovered] = new Vector4(0.24f, 0.28f, 0.38f, 1f);
        colors[(int)ImGuiCol.HeaderActive] = new Vector4(0.30f, 0.36f, 0.50f, 1f);
        colors[(int)ImGuiCol.Separator] = new Vector4(0.24f, 0.26f, 0.32f, 0.6f);
        colors[(int)ImGuiCol.Tab] = new Vector4(0.14f, 0.15f, 0.20f, 1f);
        colors[(int)ImGuiCol.TabHovered] = new Vector4(0.26f, 0.30f, 0.42f, 1f);
        colors[(int)ImGuiCol.TabSelected] = new Vector4(0.22f, 0.28f, 0.42f, 1f);
        colors[(int)ImGuiCol.TabSelectedOverline] = Accent;
    }

    internal static void SectionHeader(string title, string? subtitle = null)
    {
        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, Accent);
        ImGui.TextUnformatted(title);
        ImGui.PopStyleColor();
        if (!string.IsNullOrEmpty(subtitle))
        {
            ImGui.PushStyleColor(ImGuiCol.Text, TextMuted);
            ImGui.TextWrapped(subtitle);
            ImGui.PopStyleColor();
        }
        ImGui.Separator();
        ImGui.Spacing();
    }

    /// <summary>When true, the next accordion headers on this frame go back to how they start (tab switch).</summary>
    internal static bool CollapseSectionsOnNextDraw;

    /// <summary>Collapsible settings section — ImGui accordion (state persists while the window is open).</summary>
    internal static bool BeginAccordionSection(string id, string title, string? subtitle = null, bool defaultOpen = false)
    {
        ImGui.PushID(id);
        ImGui.Spacing();

        var flags = ImGuiTreeNodeFlags.SpanAvailWidth | ImGuiTreeNodeFlags.FramePadding;
        if (defaultOpen) flags |= ImGuiTreeNodeFlags.DefaultOpen;
        if (CollapseSectionsOnNextDraw)
            ImGui.SetNextItemOpen(defaultOpen, ImGuiCond.Always);

        bool open = ImGui.CollapsingHeader(title, flags);
        if (open)
        {
            if (!string.IsNullOrEmpty(subtitle))
            {
                ImGui.PushStyleColor(ImGuiCol.Text, TextMuted);
                ImGui.TextWrapped(subtitle);
                ImGui.PopStyleColor();
                ImGui.Spacing();
            }
            ImGui.Indent(6f);
        }
        return open;
    }

    internal static void EndAccordionSection(bool open)
    {
        if (open) ImGui.Unindent(6f);
        ImGui.PopID();
        ImGui.Spacing();
    }

    /// <summary>Fills the tab body and scrolls — standard ImGui tab pattern.</summary>
    internal static void BeginTabScroll(string id)
    {
        ImGui.BeginChild(id, Vector2.Zero, ImGuiChildFlags.None, ImGuiWindowFlags.AlwaysVerticalScrollbar);
    }

    internal static void EndTabScroll() => ImGui.EndChild();

    internal static void Tooltip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
            ImGui.SetTooltip(text);
    }

    /// <summary>Header row with per-column hover hints (replaces bare <see cref="ImGui.TableHeadersRow"/>).</summary>
    internal static void TableHeadersWithTooltips(ReadOnlySpan<(string Label, string Hint)> columns)
    {
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        for (var i = 0; i < columns.Length; i++)
        {
            ImGui.TableSetColumnIndex(i);
            ImGui.TextUnformatted(columns[i].Label);
            if (!string.IsNullOrEmpty(columns[i].Hint))
                Tooltip(columns[i].Hint);
        }
    }

    internal static float TooltipWrapWidth(float fontSize)
        => fontSize * TooltipWrapFactor;

    internal static float ControlWidth(float fontSizeFactor = 12f)
        => ImGui.GetFontSize() * fontSizeFactor;
}
