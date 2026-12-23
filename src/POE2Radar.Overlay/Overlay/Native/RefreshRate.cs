using System.Runtime.InteropServices;

namespace POE2Radar.Overlay.Native;

/// <summary>Refresh rate of the screen a window is on.</summary>
internal static class RefreshRate
{
    private const int Unknown = 60;

    public static unsafe int Of(nint window)
    {
        var info = stackalloc byte[104];       // MONITORINFOEXW
        *(int*)info = 104;
        if (!GetMonitorInfoW(MonitorFromWindow(window, 2), info)) return Unknown;
        var mode = stackalloc byte[220];       // DEVMODEW
        new Span<byte>(mode, 220).Clear();
        *(ushort*)(mode + 68) = 220;           // dmSize
        if (!EnumDisplaySettingsW((char*)(info + 40), -1, mode)) return Unknown;
        var hertz = *(int*)(mode + 184);       // dmDisplayFrequency; 0 and 1 mean "the default"
        return hertz > 1 ? hertz : Unknown;
    }

    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")] private static extern unsafe bool GetMonitorInfoW(nint monitor, byte* info);
    [DllImport("user32.dll")] private static extern unsafe bool EnumDisplaySettingsW(char* device, int mode, byte* settings);
}
