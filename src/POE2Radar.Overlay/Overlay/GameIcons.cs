using System.Reflection;
using POE2Radar.Overlay.Config;

namespace POE2Radar.Overlay;

/// <summary>
/// The game's own map icon names. The game numbers its icons in the order of this list, and icons.png is the
/// game's sheet, so the line number is the cell on the sheet.
/// </summary>
public static class GameIcons
{
    private const int Columns = 14;
    private const float DefaultScale = 1.25f;
    private static readonly Dictionary<string, int> Index = Load();

    public static int Count => Index.Count;

    public static SpriteIconRef? Find(string? name)
        => name is not null && Index.TryGetValue(name, out var i)
            ? SpriteIconRef.Cell(i % Columns, i / Columns, DefaultScale)
            : null;

    public static SpriteIconRef Get(string name)
        => Find(name) ?? throw new ArgumentException($"The game has no map icon '{name}'.", nameof(name));

    private static Dictionary<string, int> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("POE2Radar.IconNames.txt")
            ?? throw new InvalidOperationException("icon-names.txt is missing from the build.");
        using var reader = new StreamReader(stream);
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; reader.ReadLine() is { } name; i++) index.TryAdd(name, i);
        return index;
    }
}
