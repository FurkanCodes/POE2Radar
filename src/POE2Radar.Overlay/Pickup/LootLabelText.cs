using System.Text.RegularExpressions;

namespace POE2Radar.Overlay.Pickup;

/// <summary>Reads the text of the game's labels on dropped items, like "5x Exalted Orb" or "Midnight Dirk (Tier 3)".</summary>
internal static partial class LootLabelText
{
    [GeneratedRegex(@"^(\d[\d,.]*)\s*[x×]?\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Amount();

    [GeneratedRegex(@"\s*\((Tier|Level) \d+\)$", RegexOptions.IgnoreCase)]
    private static partial Regex Suffix();

    /// <summary>Every name the label can stand for: each line as it is, without the amount and without the tier.</summary>
    internal static HashSet<string> Names(string text)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Amount().Match(line) is { Success: true } m ? m.Groups[2].Value.Trim() : line;
            names.Add(line);
            names.Add(name);
            names.Add(Suffix().Replace(name, ""));
        }
        return names;
    }

    /// <summary>
    /// The list that holds the labels on the ground: the one where the most texts are names of dropped items. Everything else on
    /// screen that shows an item name (tooltips, chat, windows) sits elsewhere.
    /// </summary>
    internal static nint GroundList(IEnumerable<(nint Parent, bool NamesAnItem)> labels)
        => labels.Where(l => l.Parent != 0).GroupBy(l => l.Parent)
            .Select(g => (g.Key, Hits: g.Count(l => l.NamesAnItem), All: g.Count()))
            .Where(g => g.Hits > 0)
            .OrderByDescending(g => g.Hits).ThenBy(g => g.All)
            .Select(g => g.Key).FirstOrDefault();
}
