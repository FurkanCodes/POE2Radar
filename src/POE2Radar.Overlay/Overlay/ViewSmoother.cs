using POE2Radar.Core.Game;

namespace POE2Radar.Overlay;

/// <summary>
/// The game moves its camera in steps (about 5 pixels, 170 times a second while running). The overlay draws at its
/// own pace, so it is sometimes a step ahead and sometimes not: everything on the ground shakes. This puts a straight
/// line through the last few reads and takes the view from that line.
/// </summary>
public sealed class ViewSmoother
{
    // Tried on a recording of the game: jumps between frames fell from 3.6 to 0.6 pixels.
    private const double Window = 0.060;     // seconds
    private const double Behind = 0.006;     // about one game frame; the game shows its own picture later too
    private const float Teleport = 150f;     // world units between two reads

    private readonly List<(double Time, Poe2Live.LiveView View)> _reads = [];

    public Poe2Live.LiveView Add(double time, Poe2Live.LiveView now)
    {
        if (_reads.Count > 0)
        {
            var (before, last) = _reads[^1];
            var (dx, dy) = (now.World.X - last.World.X, now.World.Y - last.World.Y);
            if (time - before is <= 0 or > 0.1 || dx * dx + dy * dy > Teleport * Teleport
                || !now.Camera.AsSpan(0, 12).SequenceEqual(last.Camera.AsSpan(0, 12))) // zoomed or turned
                _reads.Clear();
        }
        _reads.Add((time, now));
        _reads.RemoveAll(r => time - r.Time > Window);
        if (_reads.Count < 3) return now;

        var middle = 0.0;
        foreach (var r in _reads) middle += (r.Time - time) / _reads.Count;
        var spread = 0.0;
        foreach (var r in _reads) spread += Square(r.Time - time - middle);
        if (spread < 1e-9) return now;

        var camera = (float[])now.Camera.Clone();
        var world = now.World;
        var height = now.TerrainHeight;
        foreach (var (at, view) in _reads)
        {
            var weight = (float)(1.0 / _reads.Count + (-Behind - middle) * (at - time - middle) / spread);
            for (var i = 12; i < 16; i++) camera[i] += weight * (view.Camera[i] - now.Camera[i]);
            world.X += weight * (view.World.X - now.World.X);
            world.Y += weight * (view.World.Y - now.World.Y);
            world.Z += weight * (view.World.Z - now.World.Z);
            height += weight * (view.TerrainHeight - now.TerrainHeight);
        }
        return new Poe2Live.LiveView(camera, world, height);
    }

    private static double Square(double v) => v * v;
}
