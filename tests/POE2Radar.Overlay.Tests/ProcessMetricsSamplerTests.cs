using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class ProcessMetricsSamplerTests
{
    [Fact]
    public void Sample_Disabled_DoesNotRefreshMetrics()
    {
        using var sampler = new ProcessMetricsSampler(Environment.ProcessId);
        var cpu = sampler.CpuPercent;
        var memory = sampler.WorkingSetMb;
        var gpu = sampler.GpuPercent;
        var gpuMemory = sampler.GpuMemoryMb;

        sampler.Sample(enabled: false, metricsRefreshHz: 10);

        Assert.Equal(cpu, sampler.CpuPercent);
        Assert.Equal(memory, sampler.WorkingSetMb);
        Assert.Equal(gpu, sampler.GpuPercent);
        Assert.Equal(gpuMemory, sampler.GpuMemoryMb);
    }

    [Theory]
    [InlineData(1_000_000, 1.0, 10f)] // 100 ms of work in one second
    [InlineData(1_000_000, 2.0, 5f)]
    [InlineData(30_000_000, 1.0, 100f)]
    [InlineData(-5, 1.0, 0f)]
    [InlineData(1_000_000, 0.0, 0f)]
    public void GpuPercent_IsTheShareOfTimeTheEngineWasBusy(long runningTime, double seconds, float expected)
        => Assert.Equal(expected, GpuUsageReader.Percent(runningTime, seconds), 3);
}
