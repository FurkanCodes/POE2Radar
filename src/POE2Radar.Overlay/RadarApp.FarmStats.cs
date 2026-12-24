using POE2Radar.Core.Game;
using POE2Radar.Overlay.Farming;

namespace POE2Radar.Overlay;

public sealed partial class RadarApp
{
    private const int FarmSaveSeconds = 30;
    private DateTime _farmSavedUtc = DateTime.MinValue;

    private void StartFarmRun(LootMapRun run, WorldSnapshot snap, DateTime now)
    {
        run.Code = snap.AreaCode;
        run.Before = _settings.LootTracker.SaveHistory ? FarmHistory.Shared.Unfinished(run.Hash, now) : null;
        run.StartedUtc = run.Before?.StartedUtc ?? now;
        if (run.Before is { } before) run.Content.UnionWith(before.Content);
        _farmSavedUtc = now;
    }

    private void UpdateFarmRun(WorldSnapshot snap, DateTime now)
    {
        if (_lootCurrent is not { } run) return;
        run.Content.UnionWith(FarmStats.ContentOf(snap.MapContent));
        if (now - _farmSavedUtc < TimeSpan.FromSeconds(FarmSaveSeconds)) return;
        SaveFarmRun();
    }

    /// <summary>Write the current map to the history. Called every half minute and when it is left.</summary>
    private void SaveFarmRun()
    {
        var now = DateTime.UtcNow;
        _farmSavedUtc = now;
        if (_lootCurrent is not { } run || !_settings.LootTracker.SaveHistory || !FarmStats.Counts(run.Code)) return;
        var before = run.Before;
        var seconds = run.ActiveTime.TotalSeconds + (before?.Seconds ?? 0);
        var value = EnsureLootValuation(run, now) + (before?.ValueEx ?? 0);
        if (!FarmStats.WorthSaving(seconds, value)) return;
        FarmHistory.Shared.Put(new FarmRun
        {
            Id = before?.Id ?? $"{run.Hash}-{run.StartedUtc:yyyyMMddHHmmss}",
            Hash = run.Hash,
            Code = run.Code,
            Name = run.Name,
            League = CurrentPriceLeague(_liveFrame) is { Length: > 0 } league ? league : before?.League ?? "",
            Level = run.AreaLevel,
            StartedUtc = run.StartedUtc,
            Seconds = Math.Round(seconds, 1),
            ValueEx = Math.Round(value, 3),
            Gold = GoldOfLoot(run.Gained) + run.GoldGained + (before?.Gold ?? 0),
            Kills = run.Kills.Select((k, i) => k + (before?.Kills.ElementAtOrDefault(i) ?? 0)).ToArray(),
            Content = run.Content.Order(StringComparer.Ordinal).ToArray(),
        });
    }
}
