using POE2Radar.Core.Game;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class ViewSmootherTests
{
    private static Poe2Live.LiveView View(float x)
    {
        var camera = new float[16];
        (camera[0], camera[12]) = (1f, -x);
        return new Poe2Live.LiveView(camera, new Vector3 { X = x }, 0f);
    }

    [Fact]
    public void StepsOfTheGame_BecomeAnEvenMovement()
    {
        // The game steps every 5.8 ms, the overlay draws in uneven intervals.
        var smoother = new ViewSmoother();
        var random = new Random(1);
        var (raw, smooth) = (new List<float>(), new List<float>());
        for (var time = 0.0; time < 1.0; time += 0.003 + random.NextDouble() * 0.0022)
        {
            var x = MathF.Floor((float)(time / 0.0058)) * 5f;
            var ideal = (float)(time / 0.0058) * 5f;
            var view = smoother.Add(time, View(x));
            Assert.Equal(view.World.X, -view.Camera[12], 2);
            if (time < 0.1) continue;
            raw.Add(x - ideal);
            smooth.Add(view.World.X - ideal);
        }
        static float Shake(List<float> v) => v.Zip(v.Skip(1), (a, b) => MathF.Abs(a - b)).Average();
        Assert.True(Shake(smooth) < Shake(raw) / 4f, $"{Shake(raw)} -> {Shake(smooth)}");
    }

    [Fact]
    public void StandingStill_IsExact()
    {
        var smoother = new ViewSmoother();
        for (var i = 0; i < 20; i++) smoother.Add(i * 0.004, View(i * 5));
        Poe2Live.LiveView view = default;
        for (var i = 20; i < 40; i++) view = smoother.Add(i * 0.004, View(100));
        Assert.Equal(100f, view.World.X);
    }

    [Fact]
    public void Teleport_IsTakenAtOnce()
    {
        var smoother = new ViewSmoother();
        for (var i = 0; i < 20; i++) smoother.Add(i * 0.004, View(0));
        Assert.Equal(3000f, smoother.Add(0.08, View(3000)).World.X);
    }
}
