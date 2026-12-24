using System.Numerics;
using ImGuiNET;
using POE2Radar.Core.Game;
using POE2Radar.Core.Game.Conquerors;
using POE2Radar.Overlay.Config;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>The battle planner of the Conquerors league. Ported from GameHelper's Conquerors plugin (GPL-3.0). It never moves a card.</summary>
public sealed partial class ImGuiRadarOverlay
{
    private static readonly Vector4 BattleGold = new(1f, 0.82f, 0.34f, 1f);
    private static readonly Vector4 BattleGreen = new(0.47f, 1f, 0.59f, 1f);
    private static readonly Vector4 BattleRed = new(1f, 0.53f, 0.46f, 1f);
    private static readonly Vector4 BattleNeutral = new(0.88f, 0.9f, 0.95f, 1f);
    private static readonly Vector4 BattleGray = new(0.65f, 0.65f, 0.65f, 1f);

    internal Func<ConquerorsView?>? ReadConquerors { get; set; }
    /// <summary>While the army window is open, only the planner is drawn.</summary>
    internal Func<bool>? ReadArmyOpen { get; set; }
    internal Action<bool>? LockConquerors { get; set; }

    private void DrawConquerors(RenderContext ctx)
    {
        if (!_settings.Conquerors.Enabled || ReadConquerors?.Invoke() is not { } view) return;
        if (_settings.Conquerors.MarkCards && view is { Battle.Editing: true, Plan: { } plan, Target: { } target })
            DrawBattleCards(ImGui.GetForegroundDrawList(), view.Battle, plan, target.Layout);
        DrawBattleWindow(ctx, view);
    }

    private void DrawBattleWindow(RenderContext ctx, ConquerorsView view)
    {
        var font = ImGui.GetFontSize();
        ImGui.SetNextWindowPos(new NumVec2(16f, 90f), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new NumVec2(Math.Min(ctx.WindowWidth * 0.65f, font * 52f), 0f), ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0.91f);
        if (ImGui.Begin("Conquerors: battle planner##conquerors", ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse))
            DrawBattlePlan(view);
        ImGui.End();
    }

    private void DrawBattlePlan(ConquerorsView view)
    {
        if (view.Target is not { } target || view.Plan is not { } plan)
        {
            ImGui.TextWrapped("Select a battle on the world map to see a suggested army.");
            return;
        }
        var battle = view.Battle;
        if (ImGui.SmallButton((view.Locked ? "Unlock" : "Lock enemy") + "###battlelock")) LockConquerors?.Invoke(!view.Locked);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Keep this enemy while you look at other battles.");
        ImGui.SameLine();
        ImGui.TextColored(BattleRed, $"{target.Name}   Power {target.Power:N0}");
        if (view.Locked || battle.Enemy is null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(view.Locked ? "Locked" : "Last selected");
        }

        var layout = target.Layout;
        DrawFormation("battleEnemy", target.Slots, null, layout);
        ImGui.TextUnformatted($"Formation 2 x {layout.Columns}");
        if (layout.SiegeColumn is { } column)
        {
            ImGui.SameLine();
            ImGui.TextColored(BattleGold, $"Back {column} is for the siege card");
        }

        var usable = battle.Army.Where((_, i) => layout.CanPlace(i)).Sum(c => c.Stack?.Power ?? 0);
        ImGui.TextUnformatted($"Your power {usable:N0}");
        if (target.RequiredPower > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(usable >= target.RequiredPower ? BattleGreen : BattleRed, $"Required {target.RequiredPower:N0}");
        }
        ImGui.SameLine();
        ImGui.TextColored(BattleGold, $"Suggested {plan.Power:N0}");
        DrawFormation("battleSuggested", plan.Slots, battle.Army, layout);

        if (!battle.RosterLoaded) ImGui.TextWrapped("Open your army once to include the troops in reserve.");
        if (_settings.Conquerors.ShowRatings && plan.EffectivePower.Count > 0)
            ImGui.TextWrapped("Best against this enemy: " + string.Join(", ", plan.EffectivePower.OrderByDescending(p => p.Value)
                .ThenBy(p => p.Key.Type.Name).Take(3).Select(p => $"{p.Key.Type.Name} {p.Value:N0}")));
    }

    private static string BattleRow(bool front) => front ? "Front" : "Back";

    private static void DrawFormation(string id, Stack?[] slots, Card[]? army, FormationLayout layout)
    {
        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInner | ImGuiTableFlags.SizingStretchSame;
        if (!ImGui.BeginTable(id, layout.Columns + 1, flags)) return;
        ImGui.TableSetupColumn("##row", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFontSize() * 3.3f);
        for (var i = 0; i < 8; i++)
        {
            if (!layout.InGrid(i)) continue;
            if (i % 4 == 0)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextDisabled(BattleRow(i == 0));
            }
            ImGui.TableNextColumn();
            if (army is not null && layout.IsSiegeSlot(i)) { ImGui.TextColored(BattleGold, "Siege"); continue; }
            if (slots[i] is not { } stack) { ImGui.TextDisabled("-"); continue; }
            ImGui.PushStyleColor(ImGuiCol.Text, army is null ? BattleNeutral : army[i].Stack == stack ? BattleGreen : BattleGold);
            ImGui.TextWrapped($"{stack.Type.Name} x{stack.Count}");
            ImGui.PopStyleColor();
        }
        ImGui.EndTable();
    }

    private void DrawBattleCards(ImDrawListPtr dl, Battle battle, Plan plan, FormationLayout layout)
    {
        for (var i = 0; i < 8; i++)
        {
            if (battle.Army[i] is not { Bounds: { } box } card) continue;
            // Show where these troops belong, even if their slot has to be cleared for the siege card.
            if (card.Stack is { } stack)
            {
                var place = plan.Slots[i] == stack ? i : Array.IndexOf(plan.Slots, stack);
                if (place >= 0) { DrawBattleStack(dl, box, plan, stack, place, placed: place == i); continue; }
            }
            if (!layout.CanPlace(i))
                BattleBadge(dl, box, layout.IsSiegeSlot(i) ? "Siege" : "Unavailable", layout.InGrid(i) ? BattleGold : BattleNeutral, false);
            else if (plan.Slots[i] is { } wanted)
            {
                BattleBorder(dl, box, BattleGold);
                BattleBadge(dl, box, wanted.Type.Name, BattleGold, false);
            }
            else if (card.Stack is not null) BattleBadge(dl, box, "Leave empty", BattleGold, false);
        }

        if (battle.ReserveClip is not { } clip) return;
        dl.PushClipRect(new NumVec2(clip.X, clip.Y), new NumVec2(clip.X + clip.W, clip.Y + clip.H), true);
        foreach (var card in battle.Reserves)
            if (card is { Stack: { } stack, Bounds: { } box } && box.Y + box.H > clip.Y && box.Y < clip.Y + clip.H)
                DrawBattleStack(dl, box, plan, stack, Array.IndexOf(plan.Slots, stack), placed: false);
        dl.PopClipRect();
    }

    private void DrawBattleStack(ImDrawListPtr dl, Poe2Live.UiRect box, Plan plan, Stack stack, int place, bool placed)
    {
        if (_settings.Conquerors.ShowRatings && plan.EffectivePower.TryGetValue(stack, out var power))
        {
            var rating = Math.Round(power);
            BattleBadge(dl, box, $"{rating:N0}", rating > stack.Power ? BattleGreen : rating < stack.Power ? BattleRed : Vector4.One, false, $"{stack.Power:N0}");
        }
        if (place < 0) return;
        BattleBorder(dl, box, placed ? BattleGreen : BattleGold);
        if (!placed) BattleBadge(dl, box, $"{BattleRow(place < 4)} {place % 4 + 1}", BattleGold, true);
    }

    private static void BattleBorder(ImDrawListPtr dl, Poe2Live.UiRect box, Vector4 color)
        => dl.AddRect(new NumVec2(box.X, box.Y), new NumVec2(box.X + box.W, box.Y + box.H), ImGui.ColorConvertFloat4ToU32(color), 2f, ImDrawFlags.None, 2.5f);

    private static void BattleBadge(ImDrawListPtr dl, Poe2Live.UiRect box, string label, Vector4 color, bool right, string? basePower = null)
    {
        if (box.W < 10f) return;
        var font = ImGui.GetFontSize();
        // The badge in the other corner needs room too.
        var maxWidth = basePower is null ? box.W - 10f : Math.Max(1f, box.W * 0.45f - 8f);
        var scale = Math.Clamp(box.W / 8.5f, 10f, 24f) / font;
        var split = label.IndexOf(' ');
        if (basePower is null && !right && split > 0 && ImGui.CalcTextSize(label).X * scale > maxWidth)
            label = label[..split] + "\n" + label[(split + 1)..];
        var top = ImGui.CalcTextSize(label);
        var bottom = basePower is null ? NumVec2.Zero : ImGui.CalcTextSize(basePower);
        var bounds = new NumVec2(Math.Max(top.X, bottom.X), top.Y + bottom.Y);
        scale = Math.Min(scale, maxWidth / Math.Max(1f, bounds.X));
        var extent = bounds * scale + new NumVec2(6f, 4f);
        var at = new NumVec2(box.X + (right ? box.W - extent.X - 2f : 2f), box.Y + 2f);
        dl.AddRectFilled(at, at + extent, 0xE51A1310u, 2f);
        var text = at + new NumVec2(3f, 2f);
        dl.AddText(ImGui.GetFont(), font * scale, text + new NumVec2((bounds.X - top.X) * scale, 0f), ImGui.ColorConvertFloat4ToU32(color), label);
        if (basePower is not null)
            dl.AddText(ImGui.GetFont(), font * scale, text + new NumVec2(bounds.X - bottom.X, top.Y) * scale, ImGui.ColorConvertFloat4ToU32(BattleGray), basePower);
    }

    private void DrawConquerorsTab(RadarSettings settings)
    {
        var s = settings.Conquerors;
        var on = s.Enabled;
        if (ImGui.Checkbox("Show battle planner", ref on)) s.Enabled = on;
        ImGui.TextWrapped("Select a battle on the world map, then open your army. It suggests which troops to use and where. You place them yourself.");
        var cards = s.MarkCards;
        if (ImGui.Checkbox("Mark army and reserve cards", ref cards)) s.MarkCards = cards;
        ImGuiTheme.Tooltip("Green: in the right place. Gold: move it to the place written on it.");
        var ratings = s.ShowRatings;
        if (ImGui.Checkbox("Show rating and power", ref ratings)) s.ShowRatings = ratings;
        ImGuiTheme.Tooltip("Top: estimated worth against this enemy, with what it does for its neighbors. Green is above its power, red below. Gray: its power in the game.");
        ImGui.Spacing();
        ImGui.TextDisabled("The ratings are estimates. They do not promise a win.");
        ImGui.TextDisabled("From GameHelper's Conquerors plugin, with a layout based on Arsenic's plugin for OriathHub.");
    }
}
