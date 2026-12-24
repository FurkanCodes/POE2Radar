using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using System.Text.RegularExpressions;
using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research.OffsetFinder;

/// <summary>
/// Entry points of the Offset Finder:
///   (no arguments)                    the window
///   --offset-finder [--save [path]]   scan in the console, optionally save offsets.json
///   --offset-finder --write-source f  scan and update Poe2Offsets.cs
///   --offset-finder --simulate-patch  scramble the table and check the scan recovers it (needs the game);
///                                     add --no-pattern to also pretend the GameState code pattern broke
///   --offset-finder --smoke           check that the packaged app starts (no game needed)
/// </summary>
internal static partial class OffsetFinderApp
{
    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Length == 0)
        {
            // Double-clicked: this process owns the console window, so drop it.
            if (GetConsoleProcessList(new uint[2], 2) == 1) FreeConsole();
            RunWindow();
            return true;
        }
        if (args[0] != "--offset-finder") return false;

        if (args.Contains("--smoke"))
        {
            OnStaThread(() => { using var form = new OffsetFinderForm(); form.CreateControl(); });
            Console.WriteLine($"PASS offset finder starts; {OffsetOverrides.Names.Count} offsets known");
            return true;
        }

        exitCode = RunConsole(args);
        return true;
    }

    /// <summary>Attach and scan. Error text is meant for the user.</summary>
    public static FindReport Scan(Action<string> progress, IReadOnlyDictionary<string, int>? builtIn = null, bool skipPattern = false)
    {
        ProcessHandle? process;
        try { process = ProcessHandle.AttachToPoE(); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
        {
            return Fail("Windows denied access to the game. Run this app as Administrator.");
        }
        if (process is null) return Fail("Path of Exile 2 is not running. Start it and load into a zone.");
        using (process)
            return new OffsetFinderEngine(process, new MemoryReader(process), progress, skipPattern).Run(builtIn ?? OffsetOverrides.Snapshot());

        static FindReport Fail(string error) => new("", 0, [], error);
    }

    /// <summary>
    /// Save for the overlay, which picks it up within a second. What an earlier scan of the same game build found stays
    /// when it was not on screen this time, so several scans add up. Returns what is now in the file.
    /// </summary>
    public static OffsetOverrides.OffsetFile Save(FindReport report, string path)
    {
        var file = report.ToFile();
        try
        {
            if (File.Exists(path) && OffsetOverrides.Parse(File.ReadAllText(path)) is var old && old.GameBuild == file.GameBuild && old.Table == file.Table)
            {
                foreach (var name in file.Unchecked.Where(n => old.Offsets.ContainsKey(n) && !old.Unchecked.Contains(n)).ToList())
                {
                    file.Offsets[name] = old.Offsets[name];
                    file.Unchecked.Remove(name);
                }
                foreach (var (name, row) in old.StatRows) file.StatRows.TryAdd(name, row);
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            // The old file is damaged; replace it.
        }
        OffsetOverrides.Save(path, file);
        return file;
    }

    /// <summary>Next to this app, and next to an overlay that runs from another folder.</summary>
    public static IReadOnlyList<string> SavePaths()
    {
        var folders = new List<string> { AppContext.BaseDirectory };
        foreach (var process in System.Diagnostics.Process.GetProcesses())
            using (process)
            {
                try
                {
                    if (Path.GetDirectoryName(process.MainModule?.FileName) is { } folder && File.Exists(Path.Combine(folder, "AppHost.exe"))) folders.Add(folder);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { } // system process, or it just ended
            }
        return [.. folders.Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f))).Distinct(StringComparer.OrdinalIgnoreCase).Select(OffsetOverrides.PathIn)];
    }

    public static string Describe(FindReport report)
    {
        var sb = new StringBuilder($"Game build {report.GameBuild}\n");
        foreach (var o in report.Offsets)
            sb.AppendLine($"{o.State,-10} {o.Name,-38} 0x{o.BuiltIn:X} -> {(o.Usable ? $"0x{o.Value:X}" : "?"),-8}{(o.Changed ? " MOVED" : "")}  {o.Evidence}");
        sb.AppendLine(Summary(report));
        return sb.ToString();
    }

    public static string Summary(FindReport report)
    {
        if (report.Error is not null) return report.Error;
        int Count(FindState s) => report.Offsets.Count(o => o.State == s);
        var text = $"{Count(FindState.Found)} found, {Count(FindState.Likely)} likely, {Count(FindState.NotFound)} not found, {report.Offsets.Count(o => o.Changed)} moved.";
        if (!report.CanSave) text += " Not enough was found to save.";
        return text;
    }

    /// <summary>What to open or stand near to have the missing ones checked too.</summary>
    public static IReadOnlyList<(string Scene, int Count)> Missing(FindReport report, OffsetOverrides.OffsetFile? file)
        => [.. report.Offsets.Where(o => o.State == FindState.NeedsScene && !o.Evidence.StartsWith("not used", StringComparison.Ordinal) && file?.Unchecked.Contains(o.Name) != false)
            .GroupBy(o => o.Evidence).Select(g => (g.Key, g.Count())).OrderByDescending(g => g.Item2)];

    private static int RunConsole(string[] args)
    {
        if (args.Contains("--simulate-patch")) return SimulatePatch(args.Contains("--no-pattern"));

        var report = Scan(Console.WriteLine);
        Console.WriteLine(Describe(report));
        foreach (var (scene, count) in Missing(report, null)) Console.WriteLine($"  {count,3} more: {scene}");
        if (!report.CanSave) return 1;

        if (ValueAfter(args, "--write-source") is { } source)
        {
            var changed = WriteSource(report, source);
            Console.WriteLine($"Updated {changed} values in {source}. Review the diff, then build and test.");
        }
        if (args.Contains("--save"))
        {
            foreach (var path in ValueAfter(args, "--save") is { } chosen ? [chosen] : SavePaths())
            {
                Save(report, path);
                Console.WriteLine($"Saved {path}");
            }
        }
        return 0;
    }

    /// <summary>
    /// Pretend a patch moved each struct by a different amount, then check the scan returns the real table.
    /// Assumes the built-in table is right for the running client.
    /// </summary>
    private static int SimulatePatch(bool skipPattern)
    {
        var real = OffsetOverrides.Snapshot();
        var old = real.ToDictionary(x => x.Key, x => OffsetFinderEngine.IsCheckedOnly(x.Key) ? x.Value : x.Value + 8 * (3 + Math.Abs(StableHash(ObjectOf(x.Key))) % 9));
        OffsetOverrides.Restore(old);
        FindReport report;
        try { report = Scan(Console.WriteLine, old, skipPattern); }
        finally { OffsetOverrides.Restore(real); }
        if (report.Error is not null) { Console.WriteLine(report.Error); return 1; }

        var wrong = 0;
        foreach (var o in report.Offsets)
        {
            var ok = o.Usable && o.Value == real[o.Name];
            if (o.Usable && !ok) wrong++;
            Console.WriteLine($"{(ok ? "RECOVERED" : o.Usable ? "WRONG" : o.State.ToString()),-10} {o.State,-10} {o.Name,-38} real 0x{real[o.Name]:X} got 0x{o.Value:X}  {o.Evidence}");
        }
        var recovered = report.Offsets.Count(o => o.Usable) - wrong;
        var lostStats = AtlasRitualPrediction.StatNames().Count - report.StatRows.Count;
        Console.WriteLine($"{report.StatRows.Count} ritual stats by name, {lostStats} missing");
        Console.WriteLine($"{recovered} recovered, {wrong} wrong, {report.Offsets.Count - recovered - wrong} not available");
        return wrong == 0 && lostStats == 0 && report.CanSave ? 0 : 1;

        // A badge is a UI element, so its field moves with those.
        static string ObjectOf(string name) => name == "AtlasNode.BadgeId" ? "UiElement" : name[..name.IndexOf('.')];
        static int StableHash(string s) => s.Aggregate(17, (h, c) => unchecked(h * 31 + c));
    }

    /// <summary>Replace the literals of the found offsets, and the validated build, in Poe2Offsets.cs.</summary>
    internal static int WriteSource(FindReport report, string path)
    {
        var text = File.ReadAllText(path);
        var changed = 0;
        foreach (var o in report.Offsets.Where(o => o.Changed))
        {
            var (type, field) = (o.Name[..o.Name.IndexOf('.')], o.Name[(o.Name.IndexOf('.') + 1)..]);
            var start = Regex.Match(text, $@"public static class {type}\b");
            if (!start.Success) throw new InvalidDataException($"{type} not found in {path}");
            var pattern = new Regex($@"(public static int {field}\s*= )(0x[0-9A-Fa-f]+|\d+);([^\r\n]*)");
            var match = pattern.Match(text, start.Index);
            if (!match.Success) throw new InvalidDataException($"{o.Name} not found in {path}");
            var mark = o.State == FindState.Found ? "✓ " : "";
            text = text[..match.Index]
                + $"{match.Groups[1].Value}{(match.Groups[2].Value.StartsWith("0x", StringComparison.Ordinal) ? $"0x{o.Value:X3}" : o.Value)}; // {mark}{DateTime.Today:yyyy-MM-dd} Offset Finder: was {match.Groups[2].Value}; {o.Evidence}"
                + text[(match.Index + match.Length)..];
            changed++;
        }
        text = Regex.Replace(text, @"(ValidatedGameBuild = "")[^""]*", "${1}" + report.GameBuild);
        File.WriteAllText(path, text);

        var mods = Path.Combine(Path.GetDirectoryName(path)!, "Resources", "atlas2_ritualmods.json");
        if (report.StatRows.Count > 0 && File.Exists(mods))
            File.WriteAllText(mods, Regex.Replace(File.ReadAllText(mods), """("(?:stat|cond)": )\d+(,\s*"(?:stat|cond)Name": "([^"]+)")""",
                m => report.StatRows.TryGetValue(m.Groups[3].Value, out var row) ? $"{m.Groups[1].Value}{row}{m.Groups[2].Value}" : m.Value));
        return changed;
    }

    private static string? ValueAfter(string[] args, string flag)
        => Array.IndexOf(args, flag) is >= 0 and var i && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[i + 1] : null;

    private static void RunWindow() => OnStaThread(() =>
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.Run(new OffsetFinderForm());
    });

    private static void OnStaThread(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new InvalidOperationException(error.Message, error);
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetConsoleProcessList([Out, MarshalUsing(CountElementName = "count")] uint[] processList, uint count);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();
}
