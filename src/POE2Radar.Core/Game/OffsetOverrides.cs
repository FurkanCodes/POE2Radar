using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>
/// Loads offsets found by the Offset Finder over the built-in <see cref="Poe2"/> table, so a game patch
/// does not need a new build. A file only applies to the exact game build it was made for; anything
/// else is ignored. Only the non-const fields of <see cref="Poe2"/> can be overridden.
/// </summary>
public static class OffsetOverrides
{
    public const string FileName = "offsets.json";
    private const int MaxOffset = 0x10000;

    private static readonly Dictionary<string, FieldInfo> FieldsByName = typeof(Poe2)
        .GetNestedTypes(BindingFlags.Public)
        .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f is { IsLiteral: false, IsInitOnly: false } && f.FieldType == typeof(int))
            .Select(f => (Name: $"{t.Name}.{f.Name}", Field: f)))
        .ToDictionary(x => x.Name, x => x.Field, StringComparer.Ordinal);

    private static readonly Dictionary<string, int> BuiltIn = Snapshot();

    /// <param name="Table">Which built-in table the file was made with (<see cref="TableId"/>).</param>
    /// <param name="Unchecked">Offsets the finder could not check; the file holds the built-in value for them.</param>
    /// <param name="StatRows">Rows of the game's stats table by stat name, for lists that use many of them.</param>
    public sealed record OffsetFile(string GameBuild, long GameStateSlotRva, Dictionary<string, int> Offsets)
    {
        public string Table { get; init; } = "";
        public HashSet<string> Unchecked { get; init; } = [];
        public Dictionary<string, int> StatRows { get; init; } = [];
    }

    public enum LoadStatus { NoFile, Applied, DifferentGameBuild, BuiltInIsNewer, Invalid }

    public readonly record struct LoadResult(LoadStatus Status, int Count, string Detail);

    /// <summary>Goes up when the table changed. Anything cached that was found with offsets is then stale.</summary>
    public static int Version { get; private set; }

    /// <summary>Rows of the stats table by name from the applied file; empty = the built-in ones hold.</summary>
    public static IReadOnlyDictionary<string, int> StatRows { get; private set; } = new Dictionary<string, int>();

    /// <summary>Changes whenever a built-in offset does.</summary>
    public static string TableId { get; } = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
        string.Join('\n', BuiltIn.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}={x.Value}")))))[..12];

    /// <summary>Module-relative GameState slot from the applied file; 0 = use the built-in pattern.</summary>
    public static long GameStateSlotRva { get; private set; }

    public static IReadOnlyCollection<string> Names => FieldsByName.Keys;

    public static string PathIn(string baseDirectory) => Path.Combine(baseDirectory, "config", FileName);

    public static int Get(string name) => (int)FieldsByName[name].GetValue(null)!;

    public static void Set(string name, int value)
    {
        if (value is < 0 or >= MaxOffset) throw new ArgumentOutOfRangeException(nameof(value), $"{name}: 0x{value:X}");
        FieldsByName[name].SetValue(null, value);
    }

    public static Dictionary<string, int> Snapshot() => FieldsByName.Keys.ToDictionary(n => n, Get, StringComparer.Ordinal);

    public static void Restore(IReadOnlyDictionary<string, int> values)
    {
        foreach (var (name, value) in values) Set(name, value);
    }

    public static void ResetToBuiltIn() => Apply(BuiltIn, 0, new Dictionary<string, int>());

    /// <summary>Only touches what differs: the overlay may be reading while a new file comes in.</summary>
    private static void Apply(IReadOnlyDictionary<string, int> table, long slotRva, IReadOnlyDictionary<string, int> statRows)
    {
        var changed = GameStateSlotRva != slotRva || StatRows.Count != statRows.Count || StatRows.Except(statRows).Any();
        foreach (var (name, value) in table)
        {
            if (Get(name) == value) continue;
            Set(name, value);
            changed = true;
        }
        (GameStateSlotRva, StatRows) = (slotRva, statRows);
        if (changed) Version++;
    }

    /// <summary>Identifies the running client from its PE header, e.g. "6B246B56-053E7000". Empty if unreadable.</summary>
    public static string ReadGameBuild(ProcessHandle process, MemoryReader reader)
    {
        var module = process.MainModuleBase;
        if (!reader.TryReadStruct<int>(module + 0x3C, out var pe) || pe is <= 0 or > 0x1000) return "";
        return reader.TryReadStruct<uint>(module + pe + 0x08, out var stamp)
            && reader.TryReadStruct<uint>(module + pe + 0x50, out var size)
            ? $"{stamp:X8}-{size:X8}"
            : "";
    }

    /// <summary>Use the built-in table with <paramref name="path"/> on top if it matches this game build.</summary>
    public static LoadResult Load(string path, string gameBuild)
    {
        try
        {
            if (!File.Exists(path)) return BuiltInOnly(LoadStatus.NoFile, "Using built-in offsets.");
            var file = Parse(File.ReadAllText(path));
            if (gameBuild.Length == 0 || !string.Equals(file.GameBuild, gameBuild, StringComparison.OrdinalIgnoreCase))
                return BuiltInOnly(LoadStatus.DifferentGameBuild, $"{FileName} is for game build {file.GameBuild}; running {gameBuild}.");
            var sameTable = file.Table == TableId;
            // A radar version made for this very build knows better than a file from an older version.
            if (!sameTable && string.Equals(gameBuild, Poe2.ValidatedGameBuild, StringComparison.OrdinalIgnoreCase))
                return BuiltInOnly(LoadStatus.BuiltInIsNewer, $"This version already has the offsets for this game build; {FileName} is older and not used.");

            var table = new Dictionary<string, int>(BuiltIn, StringComparer.Ordinal);
            foreach (var (name, value) in file.Offsets)
                if (sameTable || !file.Unchecked.Contains(name)) table[name] = value;
            Apply(table, file.GameStateSlotRva, file.StatRows);
            var found = file.Offsets.Count - file.Unchecked.Count;
            return new(LoadStatus.Applied, found, $"Applied {found} offsets from {FileName}.");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or IOException or UnauthorizedAccessException
                                       or KeyNotFoundException or InvalidOperationException or OverflowException)
        {
            return BuiltInOnly(LoadStatus.Invalid, $"{FileName} ignored: {ex.Message}");
        }

        static LoadResult BuiltInOnly(LoadStatus status, string detail)
        {
            ResetToBuiltIn();
            return new(status, 0, detail);
        }
    }

    public static void Save(string path, OffsetFile file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var json = JsonSerializer.Serialize(new
        {
            gameBuild = file.GameBuild,
            table = file.Table,
            gameStateSlotRva = $"0x{file.GameStateSlotRva:X}",
            offsets = file.Offsets.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => $"0x{x.Value:X}"),
            @unchecked = file.Unchecked.Order(StringComparer.Ordinal),
            statRows = file.StatRows.OrderBy(x => x.Value).ToDictionary(x => x.Key, x => x.Value),
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var temp = path + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Validates the whole file before returning, so a bad entry never leaves a half-applied table.</summary>
    internal static OffsetFile Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in root.GetProperty("offsets").EnumerateObject())
        {
            if (!FieldsByName.ContainsKey(p.Name)) throw new FormatException($"unknown offset '{p.Name}'");
            var value = Hex(p.Value.GetString());
            if (value is < 0 or >= MaxOffset) throw new FormatException($"{p.Name} is out of range");
            offsets[p.Name] = (int)value;
        }
        var rva = Hex(root.GetProperty("gameStateSlotRva").GetString());
        if (rva is < 0 or > uint.MaxValue) throw new FormatException("gameStateSlotRva is out of range");
        return new(root.GetProperty("gameBuild").GetString() ?? "", rva, offsets)
        {
            Table = root.TryGetProperty("table", out var table) ? table.GetString() ?? "" : "",
            Unchecked = root.TryGetProperty("unchecked", out var names) ? [.. names.EnumerateArray().Select(n => n.GetString() ?? "")] : [],
            StatRows = root.TryGetProperty("statRows", out var rows)
                ? rows.EnumerateObject().ToDictionary(r => r.Name, r => r.Value.GetInt32(), StringComparer.Ordinal) : [],
        };
    }

    private static long Hex(string? s)
        => s is not null && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.Parse(s.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)
            : throw new FormatException($"'{s}' is not a hex offset");
}
