using System.Numerics;
using ImGuiNET;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Farming;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>What the maps of all sessions earned, by map and by content.</summary>
public sealed partial class ImGuiRadarOverlay
{
    private static readonly (string Title, int Days)[] FarmPeriods = [("Today", 0), ("7 days", 7), ("30 days", 30), ("All time", -1)];
    private const int FarmRecentRuns = 30;

    private int _farmPeriod = 3, _farmMinRuns = 1;
    private string _farmLeague = "";
    private (int Version, int Period, int MinRuns, string League, DateTime Day) _farmKey = (-1, 0, 0, "", default);
    private string[] _farmLeagues = [];
    private FarmRun[] _farmRuns = [];
    private FarmRow _farmTotal;
    private FarmRow[] _farmMaps = [], _farmContent = [];

    private void DrawFarmStatsTab(RadarSettings settings)
    {
        var s = settings.LootTracker;
        var save = s.SaveHistory;
        if (ImGui.Checkbox("Save my maps", ref save)) s.SaveHistory = save;
        ImGuiTheme.Tooltip("Adds every endgame map to the statistics. They stay on this computer, in config/farm_runs.jsonl.");
        if (!s.Enabled) ImGui.TextColored(new Vector4(1f, 0.7f, 0.3f, 1f), "The Loot Tracker is off, so no new maps are added.");

        DrawFarmFilters();
        UpdateFarmStats();
        if (_farmRuns.Length == 0)
        {
            ImGui.Spacing();
            ImGui.TextDisabled(FarmHistory.Shared.Version == 0 && FarmHistory.Shared.Runs().Length == 0
                ? "No maps yet. Play one with the overlay running and it shows up here."
                : "No maps in this period.");
            return;
        }

        ImGui.Spacing();
        ImGui.TextUnformatted($"{_farmRuns.Length:N0} {(_farmRuns.Length == 1 ? "map" : "maps")}, {FarmTime(_farmTotal.SecondsPerRun)} each");
        ImGui.SameLine(0f, 24f);
        PriceInline(FarmGreen, RadarApp.FormatLootValue(s, _farmTotal.ExPerHour), after: " per hour");
        ImGui.SameLine(0f, 24f);
        PriceInline(FarmGreen, RadarApp.FormatLootValue(s, _farmTotal.ExPerRun), after: " per map");
        ImGui.TextDisabled("Loot you picked up, at the price of that day. Time in town and what a map costs are not included.");

        var content = ImGuiTheme.BeginAccordionSection("FarmContent", "By content", "A map with several kinds of content counts for each of them.", defaultOpen: true);
        if (content) DrawFarmTable("farmContent", _farmContent, s, withDifference: true);
        ImGuiTheme.EndAccordionSection(content);

        var maps = ImGuiTheme.BeginAccordionSection("FarmMaps", "By map", "Click a column to sort.", defaultOpen: true);
        if (maps) DrawFarmTable("farmMaps", _farmMaps, s, withDifference: false);
        ImGuiTheme.EndAccordionSection(maps);

        var recent = ImGuiTheme.BeginAccordionSection("FarmRecent", "Latest maps", "Remove a map that should not count, such as one you were away in.");
        if (recent) DrawFarmRuns(s);
        ImGuiTheme.EndAccordionSection(recent);

        ImGui.Spacing();
        if (ImGui.Button("Start over...")) ImGui.OpenPopup("farmClear");
        if (!ImGui.BeginPopup("farmClear")) return;
        ImGui.TextUnformatted("Remove all saved maps from the statistics?");
        ImGui.TextDisabled("A backup stays in the config folder.");
        if (ImGui.Button("Remove all")) { FarmHistory.Shared.Clear(); ImGui.CloseCurrentPopup(); }
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private static readonly Vector4 FarmGreen = new(0.5f, 0.9f, 0.5f, 1f), FarmRed = new(0.95f, 0.5f, 0.5f, 1f);

    private void DrawFarmFilters()
    {
        for (var i = 0; i < FarmPeriods.Length; i++)
        {
            if (i > 0) ImGui.SameLine();
            if (ImGui.RadioButton(FarmPeriods[i].Title, _farmPeriod == i)) _farmPeriod = i;
        }
        if (_farmLeagues.Length > 1)
        {
            ImGui.SetNextItemWidth(UiW(12f));
            if (ImGui.BeginCombo("League", _farmLeague))
            {
                foreach (var league in _farmLeagues)
                    if (ImGui.Selectable(league.Length > 0 ? league : "Unknown", league == _farmLeague)) _farmLeague = league;
                ImGui.EndCombo();
            }
        }
        ImGui.SetNextItemWidth(UiW(8f));
        ImGui.SliderInt("Played at least", ref _farmMinRuns, 1, 20, "%d times");
        ImGuiTheme.Tooltip("Hides maps and content with few runs: one lucky drop makes them look better than they are.");
    }

    private void UpdateFarmStats()
    {
        var history = FarmHistory.Shared;
        var key = (history.Version, _farmPeriod, _farmMinRuns, _farmLeague, DateTime.Today);
        if (key == _farmKey) return;
        var all = history.Runs();
        _farmLeagues = all.Select(r => r.League).Distinct().ToArray();
        // Prices of two leagues cannot be added up. The league played last comes first.
        if (_farmLeagues.Length > 0 && !_farmLeagues.Contains(_farmLeague)) _farmLeague = _farmLeagues[0];

        var days = FarmPeriods[_farmPeriod].Days;
        var from = days < 0 ? DateTime.MinValue : DateTime.Today.AddDays(-days);
        _farmRuns = all.Where(r => r.League == _farmLeague && r.StartedUtc.ToLocalTime() >= from).ToArray();
        _farmTotal = FarmStats.Total(_farmRuns);
        _farmMaps = FarmStats.ByMap(_farmRuns).Where(r => r.Runs >= _farmMinRuns).OrderByDescending(r => r.ExPerHour).ToArray();
        _farmContent = FarmStats.ByContent(_farmRuns).Where(r => r.Runs >= _farmMinRuns).OrderByDescending(r => r.ExPerHour).ToArray();
        _farmKey = (history.Version, _farmPeriod, _farmMinRuns, _farmLeague, DateTime.Today);
    }

    private void DrawFarmTable(string id, FarmRow[] rows, LootTrackerSettings s, bool withDifference)
    {
        if (rows.Length == 0) { ImGui.TextDisabled("Nothing was played that often."); return; }
        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Sortable;
        if (!ImGui.BeginTable(id, withDifference ? 6 : 5, flags)) return;
        const ImGuiTableColumnFlags number = ImGuiTableColumnFlags.PreferSortDescending;
        ImGui.TableSetupColumn(withDifference ? "Content" : "Map", ImGuiTableColumnFlags.None, 2.4f);
        ImGui.TableSetupColumn("Runs", number, 0.7f);
        ImGui.TableSetupColumn("Time", number, 0.9f);
        ImGui.TableSetupColumn("Per map", number, 1.1f);
        ImGui.TableSetupColumn("Per hour", number | ImGuiTableColumnFlags.DefaultSort, 1.1f);
        if (withDifference) ImGui.TableSetupColumn("Than without", number, 1.1f);
        ImGui.TableHeadersRow();

        foreach (var row in SortFarmRows(rows))
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(row.Name);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(row.Runs.ToString("N0"));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(FarmTime(row.SecondsPerRun));
            ImGui.TableNextColumn(); PriceInline(ImGuiTheme.TextMuted, RadarApp.FormatLootValue(s, row.ExPerRun));
            ImGui.TableNextColumn(); PriceInline(FarmGreen, RadarApp.FormatLootValue(s, row.ExPerHour));
            if (!withDifference) continue;
            ImGui.TableNextColumn();
            if (row.Difference is { } d) ImGui.TextColored(d >= 0 ? FarmGreen : FarmRed, $"{d * 100:+0;-0;0}%");
            else ImGui.TextDisabled("-");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Earnings per hour against your maps without this content.");
        }
        ImGui.EndTable();
    }

    private static IEnumerable<FarmRow> SortFarmRows(FarmRow[] rows)
    {
        var specs = ImGui.TableGetSortSpecs();
        if (specs.SpecsCount == 0) return rows;
        var column = specs.Specs.ColumnIndex;
        var down = specs.Specs.SortDirection == ImGuiSortDirection.Descending;
        if (column == 0) return down ? rows.OrderByDescending(r => r.Name) : rows.OrderBy(r => r.Name);
        double Value(FarmRow r) => column switch
        {
            1 => r.Runs, 2 => r.SecondsPerRun, 3 => r.ExPerRun, 4 => r.ExPerHour, _ => r.Difference ?? double.MinValue,
        };
        return down ? rows.OrderByDescending(Value) : rows.OrderBy(Value);
    }

    private void DrawFarmRuns(LootTrackerSettings s)
    {
        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp;
        if (!ImGui.BeginTable("farmRuns", 6, flags)) return;
        ImGui.TableSetupColumn("When", ImGuiTableColumnFlags.None, 1.1f);
        ImGui.TableSetupColumn("Map", ImGuiTableColumnFlags.None, 1.6f);
        ImGui.TableSetupColumn("Content", ImGuiTableColumnFlags.None, 2.2f);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.None, 0.7f);
        ImGui.TableSetupColumn("Loot", ImGuiTableColumnFlags.None, 0.9f);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.None, 0.8f);
        ImGui.TableHeadersRow();
        foreach (var run in _farmRuns.Take(FarmRecentRuns))
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextDisabled(run.StartedUtc.ToLocalTime().ToString("dd MMM HH:mm"));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(run.Name);
            ImGui.TableNextColumn(); ImGui.TextWrapped(run.Content.Length > 0 ? string.Join(", ", run.Content) : "-");
            ImGui.TableNextColumn(); ImGui.TextUnformatted(FarmTime(run.Seconds));
            ImGui.TableNextColumn(); PriceInline(FarmGreen, RadarApp.FormatLootValue(s, run.ValueEx));
            ImGui.TableNextColumn(); if (ImGui.SmallButton($"Remove##{run.Id}")) FarmHistory.Shared.Remove(run.Id);
        }
        ImGui.EndTable();
        if (_farmRuns.Length > FarmRecentRuns) ImGui.TextDisabled($"The latest {FarmRecentRuns} of {_farmRuns.Length:N0}.");
    }

    private static string FarmTime(double seconds) => $"{(int)seconds / 60}:{(int)seconds % 60:00}";
}
