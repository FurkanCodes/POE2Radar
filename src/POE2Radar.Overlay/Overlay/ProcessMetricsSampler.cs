using System.Diagnostics;

namespace POE2Radar.Overlay;

/// <summary>CPU%, GPU%, and RAM for a single process — intended for <see cref="Environment.ProcessId"/> (the overlay exe).</summary>
public sealed class ProcessMetricsSampler : IDisposable
{
    private const double CpuSampleSeconds = 1.0; // match Task Manager ~1s refresh
    private const float Unavailable = -1f;

    private readonly Process _process;
    private readonly int _processorCount;
    private long _lastCpuStamp;
    private TimeSpan _lastCpu;
    private double _cpuPct;
    private float _memoryMb;
    private float _gpuPct = Unavailable;
    private float _gpuMemoryMb = Unavailable;
    private readonly GpuUsageReader _gpu;

    public static ProcessMetricsSampler ForOverlay() => new(Environment.ProcessId);

    public ProcessMetricsSampler(int processId)
    {
        _process = Process.GetProcessById(processId);
        _process.Refresh();
        _processorCount = Math.Max(1, Environment.ProcessorCount);
        _lastCpu = _process.TotalProcessorTime;
        _lastCpuStamp = Stopwatch.GetTimestamp();
        _memoryMb = ReadMemoryMb(_process);
        _gpu = new GpuUsageReader(_process.Handle);
        _gpu.ReadPercent(0); // the first reading only sets the start point
    }

    public void Sample()
        => Sample(enabled: true, metricsRefreshHz: 1);

    public void Sample(bool enabled, int metricsRefreshHz)
    {
        if (!enabled) return;

        var cpuStamp = Stopwatch.GetTimestamp();

        var wall = (cpuStamp - _lastCpuStamp) / (double)Stopwatch.Frequency;
        var cpuSampleSeconds = 1.0 / Math.Max(1, metricsRefreshHz);
        if (wall >= Math.Max(CpuSampleSeconds, cpuSampleSeconds))
        {
            try
            {
                _process.Refresh();
                _memoryMb = ReadMemoryMb(_process);
                var cpu = _process.TotalProcessorTime;
                // Same normalization as Task Manager: % of total CPU capacity across logical processors.
                _cpuPct = ClampPercent(100.0 * (cpu - _lastCpu).TotalSeconds / (wall * _processorCount));
                _lastCpuStamp = cpuStamp;
                _lastCpu = cpu;
                _gpuPct = _gpu.ReadPercent(wall);
                _gpuMemoryMb = _gpu.ReadDedicatedMemoryMb();
            }
            catch
            {
                _cpuPct = 0;
                _lastCpuStamp = cpuStamp;
            }
        }
    }

    public float CpuPercent => (float)_cpuPct;

    /// <summary>Working set (MB) — matches Task Manager working-set / Memory column for most apps.</summary>
    public float WorkingSetMb => _memoryMb;

    /// <summary>Busiest GPU engine in percent, or -1 when unknown.</summary>
    public float GpuPercent => _gpuPct;

    public float GpuMemoryMb => _gpuMemoryMb;

    private static float ReadMemoryMb(Process process)
        => (float)(process.WorkingSet64 / (1024.0 * 1024.0));

    public void Dispose()
    {
        _process.Dispose();
    }

    private static double ClampPercent(double value)
        => double.IsFinite(value) ? Math.Clamp(value, 0.0, 100.0) : 0.0;
}
