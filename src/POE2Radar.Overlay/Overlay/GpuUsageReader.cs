using System.Runtime.InteropServices;

namespace POE2Radar.Overlay;

/// <summary>
/// GPU time and video memory of one process, from the graphics kernel. Unlike the "GPU Engine" performance counters
/// this needs no Windows service, and one reading takes well under a millisecond.
/// </summary>
internal sealed class GpuUsageReader
{
    private const int QueryAdapter = 0;
    private const int QuerySegment = 3;
    private const int QueryProcessSegment = 4;
    private const int QueryProcessNode = 6;
    private const int MaxAdapters = 16;
    private const uint MaxNodes = 64;

    private readonly nint _process;
    private readonly List<Adapter> _adapters = [];
    private readonly Dictionary<(long Luid, uint Node), long> _runningTime = [];

    /// <param name="process">Handle with the right to query the process. It must outlive this object.</param>
    public GpuUsageReader(nint process)
    {
        _process = process;
        try { FindAdapters(); }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { _adapters.Clear(); }
    }

    /// <summary>
    /// Percent of the busiest engine since the previous call (the figure Task Manager shows), or -1 when it is not known:
    /// on the first call and on systems without this information.
    /// </summary>
    public float ReadPercent(double elapsedSeconds)
    {
        var busiest = -1f;
        foreach (var adapter in _adapters)
            for (uint node = 0; node < adapter.Nodes; node++)
            {
                var query = new Statistics { Type = QueryProcessNode, Luid = adapter.Luid, Process = _process, Id = node };
                if (D3DKMTQueryStatistics(ref query) != 0) continue;
                var known = _runningTime.TryGetValue((adapter.Luid, node), out var before);
                _runningTime[(adapter.Luid, node)] = query.Result0;
                if (known) busiest = Math.Max(busiest, Percent(query.Result0 - before, elapsedSeconds));
            }
        return busiest;
    }

    /// <summary>Video memory of the process in MB, or -1 when it is not known.</summary>
    public float ReadDedicatedMemoryMb()
    {
        var bytes = 0L;
        var known = false;
        foreach (var adapter in _adapters)
            foreach (var segment in adapter.DedicatedSegments)
            {
                var query = new Statistics { Type = QueryProcessSegment, Luid = adapter.Luid, Process = _process, Id = segment };
                if (D3DKMTQueryStatistics(ref query) != 0) continue;
                known = true;
                bytes += query.Result0;
            }
        return known ? bytes / (1024f * 1024f) : -1f;
    }

    /// <param name="runningTime">GPU time in units of 100 ns.</param>
    internal static float Percent(long runningTime, double elapsedSeconds)
        => elapsedSeconds <= 0 ? 0f : (float)Math.Clamp(runningTime / (elapsedSeconds * 1e7) * 100.0, 0.0, 100.0);

    private void FindAdapters()
    {
        var found = new AdapterInfo[MaxAdapters];
        var pin = GCHandle.Alloc(found, GCHandleType.Pinned);
        try
        {
            var list = new AdapterList { Count = MaxAdapters, Adapters = pin.AddrOfPinnedObject() };
            if (D3DKMTEnumAdapters2(ref list) != 0) return;
            for (var i = 0; i < Math.Min(list.Count, MaxAdapters); i++)
            {
                var luid = found[i].Luid;
                D3DKMTCloseAdapter(ref found[i].Handle);
                if (_adapters.Any(a => a.Luid == luid)) continue;

                var query = new Statistics { Type = QueryAdapter, Luid = luid };
                if (D3DKMTQueryStatistics(ref query) != 0) continue;
                var segments = (uint)query.Result0;
                var nodes = (uint)(query.Result0 >> 32);
                _adapters.Add(new Adapter(luid, Math.Min(nodes, MaxNodes), DedicatedSegments(luid, segments)));
            }
        }
        finally { pin.Free(); }
    }

    private static uint[] DedicatedSegments(long luid, uint count)
    {
        var dedicated = new List<uint>();
        for (uint segment = 0; segment < Math.Min(count, MaxNodes); segment++)
        {
            var query = new Statistics { Type = QuerySegment, Luid = luid, Id = segment };
            // "Aperture" segments are ordinary RAM that the GPU can reach.
            if (D3DKMTQueryStatistics(ref query) == 0 && query.SegmentAperture == 0) dedicated.Add(segment);
        }
        return [.. dedicated];
    }

    private sealed record Adapter(long Luid, uint Nodes, uint[] DedicatedSegments);

    // Layouts from d3dkmthk.h (x64).
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct AdapterInfo
    {
        public uint Handle;
        public long Luid;
        public uint Sources;
        public int MovePresent;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterList
    {
        public uint Count;
        public nint Adapters;
    }

    [StructLayout(LayoutKind.Explicit, Size = 808)]
    private struct Statistics
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(4)] public long Luid;
        [FieldOffset(16)] public nint Process;
        /// <summary>First field of the answer: segment and node count, running time, or committed bytes.</summary>
        [FieldOffset(24)] public long Result0;
        [FieldOffset(24 + 40)] public uint SegmentAperture;
        [FieldOffset(800)] public uint Id;
    }

    [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters2(ref AdapterList list);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint handle);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryStatistics(ref Statistics query);
}
