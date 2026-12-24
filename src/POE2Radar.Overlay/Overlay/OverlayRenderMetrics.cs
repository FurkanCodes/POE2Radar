using System.Diagnostics;

namespace POE2Radar.Overlay;

/// <summary>
/// Frames that came more than twice as late as asked for while the view moved, since the start, and what they had in
/// common: slow drawing, a garbage collection, or neither (the wait for the graphics card, or another program had the CPU).
/// </summary>
public readonly record struct LateFrames(long Frames, long Late, long InDrawing, long InCollection, long Elsewhere, float WorstMs);

/// <summary>Smoothed timings from the ImGui overlay render thread (independent of the main tick rate).</summary>
public sealed class OverlayRenderMetrics
{
    private const double Alpha = 0.08;
    private long _lastStamp = Stopwatch.GetTimestamp();
    private double _frameSeconds;
    private double _renderMs;
    private double _mapMs;
    private double _pathsMs;
    private double _nameplatesMs;
    private double _navMenuMs;
    private double _atlasMs;
    private TimeSpan _collected;
    private bool _wasMoving;
    private LateFrames _late;

    public LateFrames Late => _late;

    private void CountLate(double gapMs, double renderMs, int framesPerSecond, bool moving)
    {
        var collected = GC.GetTotalPauseDuration();
        var pauseMs = (collected - _collected).TotalMilliseconds;
        _collected = collected;
        var counts = moving && _wasMoving;
        _wasMoving = moving;
        if (!counts) return;
        _late = Count(_late, gapMs, renderMs, pauseMs, 1000.0 / Math.Max(1, framesPerSecond));
    }

    internal static LateFrames Count(LateFrames sum, double gapMs, double renderMs, double pauseMs, double periodMs)
    {
        sum = sum with { Frames = sum.Frames + 1, WorstMs = Math.Max(sum.WorstMs, (float)gapMs) };
        if (gapMs <= periodMs * 2) return sum;
        sum = sum with { Late = sum.Late + 1 };
        return pauseMs > periodMs / 2 ? sum with { InCollection = sum.InCollection + 1 }
            : renderMs > periodMs ? sum with { InDrawing = sum.InDrawing + 1 }
            : sum with { Elsewhere = sum.Elsewhere + 1 };
    }

    public void Record(
        double renderMs,
        double mapMs,
        double pathsMs,
        double nameplatesMs,
        double navMenuMs,
        double atlasMs,
        int framesPerSecond,
        bool moving)
    {
        var now = Stopwatch.GetTimestamp();
        var seconds = Math.Max(0.001, (now - _lastStamp) / (double)Stopwatch.Frequency);
        CountLate((now - _lastStamp) * 1000.0 / Stopwatch.Frequency, renderMs, framesPerSecond, moving);
        _lastStamp = now;

        _frameSeconds = Smooth(_frameSeconds, seconds); // the time, not the rate: a few quick frames would hide long waits
        _renderMs = Smooth(_renderMs, renderMs);
        _mapMs = Smooth(_mapMs, mapMs);
        _pathsMs = Smooth(_pathsMs, pathsMs);
        _nameplatesMs = Smooth(_nameplatesMs, nameplatesMs);
        _navMenuMs = Smooth(_navMenuMs, navMenuMs);
        _atlasMs = Smooth(_atlasMs, atlasMs);
    }

    public (float RenderFps, float RenderMs, float MapMs, float PathsMs, float NameplatesMs, float NavMenuMs, float AtlasMs) Snapshot()
        => ((float)(_frameSeconds > 0 ? 1.0 / _frameSeconds : 0), (float)_renderMs, (float)_mapMs, (float)_pathsMs, (float)_nameplatesMs, (float)_navMenuMs, (float)_atlasMs);

    private static double Smooth(double current, double sample)
        => current <= 0 ? sample : current + (sample - current) * Alpha;
}
