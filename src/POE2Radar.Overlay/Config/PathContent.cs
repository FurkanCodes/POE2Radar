using System.Text.RegularExpressions;
using POE2Radar.Overlay.Web;

namespace POE2Radar.Overlay.Config;

/// <summary>
/// Groups path targets by what they are ("Ritual", "Supplies"), whichever display rule found them, so everything of
/// one kind shares one path color and one on/off switch.
/// </summary>
public static partial class PathContent
{
    public readonly record struct Entry(string Name, bool ShowPath, string Color, bool CustomColor);

    // Shown in this order in the settings.
    private static readonly (string Name, string Color)[] Known =
    [
        ("Supplies", "#FFC933"),
        ("Ritual", "#FF4D4D"),
        ("Breach", "#B266FF"),
        ("Expedition", "#4DB8FF"),
        ("Strongbox", "#FF9433"),
        ("Essence", "#33F0E0"),
        ("Abyss", "#3DE66B"),
        ("Vaal", "#E6397A"),
        ("Corruption", "#C2185B"),
        ("Ultimatum", "#FF8FC7"),
        ("Boss", "#FF5CF0"),
        ("Rogue Exile", "#D4FF5C"),
        ("Summoning Circle", "#7A8CFF"),
        ("Wisp", "#85FFC2"),
        ("Runerock", "#9FD0FF"),
        ("Quest", "#FFE680"),
        ("Waypoint", "#5C7DFF"),
        ("Transition", "#E8E8E8"),
        ("Entrance", "#C8D4E6"),
        ("Portal", "#66D9E8"),
        ("Checkpoint", "#9FB3C8"),
        ("Map marker", "#8CBFFF"),
    ];

    // For things without a known content, such as named landmarks.
    private static readonly string[] Others =
        ["#33E666", "#FF8C1A", "#4DB3FF", "#FF4DB3", "#F2E633", "#9966FF", "#33FFD9", "#FF8080"];

    /// <summary>The content a rule stands for. "ServerIcon · Ritual" is Ritual, "Strongbox · Arcane" is Strongbox.</summary>
    public static string Of(DisplayRule rule)
        => Of(string.IsNullOrWhiteSpace(rule.Label) ? rule.Name : rule.Label);

    public static string Of(string label)
    {
        var parts = label.Split(" · ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var name = parts.Length == 0 ? "" : parts.Length > 1 && parts[0] == "ServerIcon" ? parts[1] : parts[0];
        return name.Equals("Quest marker", StringComparison.OrdinalIgnoreCase) ? "Quest"
            : name.StartsWith("Brequel", StringComparison.OrdinalIgnoreCase) ? "Breach" : name; // Brequel: the game's word for it
    }

    public static string Color(IReadOnlyDictionary<string, string> chosen, string content)
    {
        foreach (var (name, color) in chosen)
            if (name.Equals(content, StringComparison.OrdinalIgnoreCase) && IsColor(color)) return color;
        return DefaultColor(content);
    }

    public static string DefaultColor(string content)
    {
        foreach (var (name, color) in Known)
            if (name.Equals(content, StringComparison.OrdinalIgnoreCase)) return color;
        // string.GetHashCode differs on every start, which would change the colors each time.
        var hash = 17u;
        foreach (var c in content.ToUpperInvariant()) hash = hash * 31 + c;
        return Others[hash % Others.Length];
    }

    public static bool IsColor(string? color) => color is not null && ColorPattern().IsMatch(color);

    /// <summary>Everything that can have a path: the known contents that have a rule, then the user's own.</summary>
    public static List<Entry> List(IReadOnlyList<DisplayRule> rules, IReadOnlyDictionary<string, string> chosen)
    {
        var paths = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules.Where(CanHavePath))
        {
            var content = Of(rule);
            if (content.Length > 0) paths[content] = paths.GetValueOrDefault(content) || rule.Navigable;
        }

        var known = Known.Select(k => k.Name).Where(paths.ContainsKey).ToList();
        var own = paths.Keys
            .Where(name => !known.Contains(name, StringComparer.OrdinalIgnoreCase))
            .Where(name => paths[name] || chosen.Keys.Contains(name, StringComparer.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase);
        return known.Concat(own).Select(name =>
        {
            var color = Color(chosen, name);
            return new Entry(name, paths[name], color, !color.Equals(DefaultColor(name), StringComparison.OrdinalIgnoreCase));
        }).ToList();
    }

    /// <summary>Turn paths to one content on or off, in every rule that finds it.</summary>
    public static void SetPath(DisplayRules rules, string content, bool on)
    {
        var all = rules.All.ToList();
        var changed = false;
        foreach (var rule in all)
        {
            if (!CanHavePath(rule) || rule.Navigable == on
                || !Of(rule).Equals(content, StringComparison.OrdinalIgnoreCase)) continue;
            rule.Navigable = on;
            changed = true;
        }
        if (changed) rules.Replace(all);
    }

    /// <summary>A copy with one color changed; null goes back to the default. Other threads may be reading the original.</summary>
    public static Dictionary<string, string> WithColor(IReadOnlyDictionary<string, string> chosen, string content, string? color)
    {
        var copy = chosen.Where(c => !c.Key.Equals(content, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(c => c.Key, c => c.Value);
        if (IsColor(color)) copy[content] = color!.ToUpperInvariant();
        return copy;
    }

    private static bool CanHavePath(DisplayRule rule) => rule.Enabled && !rule.Hide;

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex ColorPattern();
}
