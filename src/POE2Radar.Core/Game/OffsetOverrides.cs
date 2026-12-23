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

    public sealed record OffsetFile(string GameBuild, long GameStateSlotRva, Dictionary<string, int> Offsets);

    public enum LoadStatus { NoFile, Applied, DifferentGameBuild, Invalid }

    public readonly record struct LoadResult(LoadStatus Status, int Count, string Detail);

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

    public static void ResetToBuiltIn()
    {
        Restore(BuiltIn);
        GameStateSlotRva = 0;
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

    /// <summary>Start from the built-in table, then apply <paramref name="path"/> if it matches this game build.</summary>
    public static LoadResult Load(string path, string gameBuild)
    {
        ResetToBuiltIn();
        if (!File.Exists(path)) return new(LoadStatus.NoFile, 0, "Using built-in offsets.");
        try
        {
            var file = Parse(File.ReadAllText(path));
            if (gameBuild.Length == 0 || !string.Equals(file.GameBuild, gameBuild, StringComparison.OrdinalIgnoreCase))
                return new(LoadStatus.DifferentGameBuild, 0, $"{FileName} is for game build {file.GameBuild}; running {gameBuild}.");

            Restore(file.Offsets);
            GameStateSlotRva = file.GameStateSlotRva;
            return new(LoadStatus.Applied, file.Offsets.Count, $"Applied {file.Offsets.Count} offsets from {FileName}.");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or IOException or UnauthorizedAccessException
                                       or KeyNotFoundException or InvalidOperationException or OverflowException)
        {
            ResetToBuiltIn();
            return new(LoadStatus.Invalid, 0, $"{FileName} ignored: {ex.Message}");
        }
    }

    public static void Save(string path, OffsetFile file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var json = JsonSerializer.Serialize(new
        {
            gameBuild = file.GameBuild,
            gameStateSlotRva = $"0x{file.GameStateSlotRva:X}",
            offsets = file.Offsets.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => $"0x{x.Value:X}"),
        }, new JsonSerializerOptions { WriteIndented = true });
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
        return new(root.GetProperty("gameBuild").GetString() ?? "", rva, offsets);
    }

    private static long Hex(string? s)
        => s is not null && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.Parse(s.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)
            : throw new FormatException($"'{s}' is not a hex offset");
}
