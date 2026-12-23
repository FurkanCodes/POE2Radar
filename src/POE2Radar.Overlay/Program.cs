using POE2Radar.Overlay;
using POE2Radar.Overlay.Diagnostics;
using POE2Radar.Overlay.Stealth;

CrashLog.InstallGlobalHandlers();

if (StealthLaunch.TryRunCleanup(args, out var cleanupExit))
    return cleanupExit;

if (args is ["--export-release-assets", var releaseDir, ..])
{
    var target = Path.GetFullPath(releaseDir);
    IconLibrary.MaterializeTo(target);
    Console.WriteLine($"Exported built-in icons to {Path.Combine(target, "icons")}");
    return 0;
}

if (args is [SelfTest.Flag, ..])
    return SelfTest.Run(args.Length > 1 ? args[1] : null);

if (StealthLaunch.TryRelaunchAndExit(args, out var stealthExit))
    return stealthExit;

CrashLog.Write("Startup", $"Process started. BaseDirectory={AppContext.BaseDirectory}");

var attach = StartupMenu.Run();
if (attach is null)
    return 0;

var (process, reader, slot) = attach.Take();
attach.Dispose();

try
{
    using (process)
    {
        using var app = new RadarApp(process, reader, slot);
        app.Run();
    }
}
catch (Exception ex)
{
    // Without this a windowed app just disappears.
    CrashLog.Write("Overlay stopped", ex);
    MessageBox.Show(
        $"The overlay stopped because of an error:\n\n{ex.Message}\n\nDetails: {CrashLog.FilePath}",
        "POE2Radar", MessageBoxButtons.OK, MessageBoxIcon.Error);
    return 1;
}

return 0;
