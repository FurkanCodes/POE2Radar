using POE2Radar.Overlay;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class LateFramesTests
{
    [Fact]
    public void LateFrames_AreCountedByCause()
    {
        LateFrames sum = default;
        sum = OverlayRenderMetrics.Count(sum, gapMs: 3, renderMs: 1, pauseMs: 0, periodMs: 3);
        sum = OverlayRenderMetrics.Count(sum, gapMs: 9, renderMs: 7, pauseMs: 0, periodMs: 3);
        sum = OverlayRenderMetrics.Count(sum, gapMs: 12, renderMs: 7, pauseMs: 6, periodMs: 3);
        sum = OverlayRenderMetrics.Count(sum, gapMs: 20, renderMs: 1, pauseMs: 0, periodMs: 3);

        Assert.Equal(new LateFrames(Frames: 4, Late: 3, InDrawing: 1, InCollection: 1, Elsewhere: 1, WorstMs: 20), sum);
    }
}
