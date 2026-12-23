using System.Text.Json;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;

namespace POE2Radar.Overlay.Diagnostics;

/// <summary>
/// <c>--self-test [report.txt]</c>: checks that a packaged build can start, without the game or a window.
/// The release pipeline runs this on the finished exe; exit code 0 means every check passed.
/// </summary>
internal static class SelfTest
{
    public const string Flag = "--self-test";

    public static int Run(string? reportPath)
    {
        var dir = AppContext.BaseDirectory;
        var lines = new List<string>();
        var failed = 0;

        void Check(string name, Func<string> check)
        {
            try { lines.Add($"PASS {name}: {check()}"); }
            catch (Exception ex) { failed++; lines.Add($"FAIL {name}: {ex.GetType().Name}: {ex.Message}"); }
        }

        Check("version", () => UpdateChecker.Current);
        Check("offset table", () => $"{OffsetOverrides.Names.Count} fields");
        Check("game data", () => AtlasCatalog.Shared.MapName("MapRavine") == "Ravine"
            ? $"{AtlasCatalog.Shared.Maps.Count()} maps" : throw new InvalidDataException("embedded map names missing"));
        Check("settings", () => { RadarSettings.Load(); return "loaded"; });
        Check("config files", () =>
        {
            var files = Directory.GetFiles(Path.Combine(dir, "config"), "*.json");
            foreach (var f in files) using (JsonDocument.Parse(File.ReadAllText(f))) { }
            return files.Length > 0 ? $"{files.Length} valid" : throw new FileNotFoundException("config folder is empty");
        });
        Check("sprite sheet", () =>
        {
            using var img = SixLabors.ImageSharp.Image.Load(Path.Combine(dir, "Overlay", "icons.png"));
            return $"{img.Width}x{img.Height}";
        });
        Check("graphics libraries", () =>
        {
            using var device = Vortice.Direct3D11.D3D11.D3D11CreateDevice(
                Vortice.Direct3D.DriverType.Warp, Vortice.Direct3D11.DeviceCreationFlags.BgraSupport);
            var context = ImGuiNET.ImGui.CreateContext();
            ImGuiNET.ImGui.DestroyContext(context);
            return "Direct3D 11 and ImGui load";
        });

        lines.Add(failed == 0 ? "RESULT PASS" : $"RESULT FAIL ({failed})");
        var text = string.Join(Environment.NewLine, lines);
        Console.WriteLine(text);
        if (reportPath is not null) File.WriteAllText(reportPath, text);
        return failed == 0 ? 0 : 1;
    }
}
