using System.Text.Json;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Farming;

/// <summary>One map and what it earned. The value is what the loot was worth when it was picked up.</summary>
public sealed record FarmRun
{
    public required string Id { get; init; }
    public required string Hash { get; init; }
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public string League { get; init; } = "";
    public int Level { get; init; }
    public DateTime StartedUtc { get; init; }
    public double Seconds { get; init; }
    public double ValueEx { get; init; }
    public long Gold { get; init; }
    public int[] Kills { get; init; } = [0, 0, 0, 0];
    public string[] Content { get; init; } = [];
    public bool Removed { get; init; }
}

/// <summary>
/// The finished maps of all sessions, one JSON line each. A map that goes on is written again and the last
/// line counts, so a crash can only cost the end of one map.
/// </summary>
public sealed class FarmHistory
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly TimeSpan SameMapFor = TimeSpan.FromHours(24);

    public static FarmHistory Shared { get; } = new(Path.Combine(AppContext.BaseDirectory, "config", "farm_runs.jsonl"));

    private readonly object _gate = new();
    private readonly string _path;
    private readonly Dictionary<string, FarmRun> _runs = new(StringComparer.Ordinal);
    private int _version;

    public FarmHistory(string path)
    {
        _path = path;
        Load();
    }

    /// <summary>Goes up with every change.</summary>
    public int Version => Volatile.Read(ref _version);

    public FarmRun[] Runs()
    {
        lock (_gate) return _runs.Values.OrderByDescending(r => r.StartedUtc).ToArray();
    }

    /// <summary>The same map from before the overlay restarted or another map was visited.</summary>
    public FarmRun? Unfinished(string hash, DateTime nowUtc)
    {
        lock (_gate)
            return _runs.Values.Where(r => r.Hash == hash && nowUtc - r.StartedUtc < SameMapFor).MaxBy(r => r.StartedUtc);
    }

    public void Put(FarmRun run)
    {
        lock (_gate)
        {
            _runs[run.Id] = run;
            Append(run);
            _version++;
        }
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            if (!_runs.Remove(id, out var run)) return;
            Append(run with { Removed = true });
            _version++;
        }
    }

    /// <summary>Start over. The old file stays next to the new one as a backup.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            try { if (File.Exists(_path)) File.Move(_path, $"{_path}.{DateTime.Now:yyyyMMdd-HHmmss}.bak", true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Farming history could not be cleared: {ex.Message}");
                return;
            }
            _runs.Clear();
            _version++;
        }
    }

    private void Append(FarmRun run)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.AppendAllText(_path, JsonSerializer.Serialize(run, Json) + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Farming history could not be saved: {ex.Message}");
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var text = File.ReadAllText(_path);
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var unreadable = false;
            foreach (var line in lines)
            {
                FarmRun? run = null;
                try { run = JsonSerializer.Deserialize<FarmRun>(line, Json); }
                catch (JsonException) { }
                if (run is null) unreadable = true;
                else if (run.Removed) _runs.Remove(run.Id);
                else _runs[run.Id] = run;
            }
            // Never rewrite a file with lines this version cannot read.
            if (!unreadable && lines.Length > _runs.Count * 3 + 100)
            {
                var temporary = _path + ".tmp";
                File.WriteAllLines(temporary, _runs.Values.Select(r => JsonSerializer.Serialize(r, Json)));
                File.Move(temporary, _path, true);
            }
            else if (text.Length > 0 && !text.EndsWith('\n')) File.AppendAllText(_path, "\n"); // cut off by a crash
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Farming history could not be read: {ex.Message}");
        }
    }
}

/// <summary>One line of the statistics. Difference: earnings per hour against maps without this content (0.2 = 20% more).</summary>
public readonly record struct FarmRow(string Name, int Runs, double SecondsPerRun, double ExPerRun, double ExPerHour, double? Difference = null);

public static class FarmStats
{
    public const string NoContent = "Nothing extra";

    /// <summary>A map that was only looked into says nothing about what it earns.</summary>
    public static bool WorthSaving(double seconds, double valueEx) => seconds >= 20 || valueEx > 0;

    /// <summary>Endgame areas only: campaign zones, towns and hideouts are not farmed.</summary>
    public static bool Counts(string code)
        => code.Length > 0
           && !code.Contains("town", StringComparison.OrdinalIgnoreCase)
           && !code.Contains("hideout", StringComparison.OrdinalIgnoreCase)
           && ZoneGuide.Shared.Area(code) is not { Town: true }
           && !System.Text.RegularExpressions.Regex.IsMatch(code, @"^(C_)?(G|P)\d"); // acts and interludes

    public static IEnumerable<string> ContentOf(MapContentSummary map)
    {
        if (map.Breaches > 0) yield return "Breach";
        if (map.Strongholds > 0) yield return "Breach stronghold";
        if (map.Abyss) yield return "Abyss";
        if (map.Ritual) yield return "Ritual";
        if (map.Runestones) yield return "Runestones";
        if (map.Essence) yield return "Essence";
        if (map.Spirit) yield return "Azmeri spirit";
        if (map.Supplies > 0) yield return "Supplies";
        if (map.Delirium) yield return "Delirium";
        if (map.Incursion) yield return "Incursion";
        if (map.Corrupted) yield return "Corrupted";
        if (map.PowerfulBoss) yield return "Powerful boss";
    }

    public static FarmRow Total(IReadOnlyCollection<FarmRun> runs, string name = "All maps")
    {
        var seconds = runs.Sum(r => r.Seconds);
        var ex = runs.Sum(r => r.ValueEx);
        return runs.Count == 0 ? new(name, 0, 0, 0, 0)
            : new(name, runs.Count, seconds / runs.Count, ex / runs.Count, seconds > 0 ? ex / seconds * 3600 : 0);
    }

    public static FarmRow[] ByMap(IReadOnlyCollection<FarmRun> runs)
        => runs.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(g => Total(g.ToArray(), g.Key)).ToArray();

    /// <summary>A map with several kinds of content counts for each of them.</summary>
    public static FarmRow[] ByContent(IReadOnlyCollection<FarmRun> runs)
        => runs.SelectMany(r => r.Content).Distinct(StringComparer.Ordinal).Select(content =>
            {
                var with = Total(runs.Where(r => r.Content.Contains(content)).ToArray(), content);
                var without = Total(runs.Where(r => !r.Content.Contains(content)).ToArray());
                return with with { Difference = without.ExPerHour > 0 ? with.ExPerHour / without.ExPerHour - 1 : null };
            })
            .Append(Total(runs.Where(r => r.Content.Length == 0).ToArray(), NoContent))
            .Where(r => r.Runs > 0).ToArray();
}
