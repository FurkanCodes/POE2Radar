using System.Numerics;

namespace POE2Radar.Overlay.Navigation;

/// <summary>Works out the next mouse drag that brings a place on the Atlas to the middle of the screen.</summary>
internal static class AtlasPan
{
    /// <summary>Part of the screen the drags stay in: away from the game's own bars and buttons around the Atlas.</summary>
    internal static (Vector2 Min, Vector2 Max) Area(Vector2 screen)
        => (new(screen.X * 0.2f, screen.Y * 0.2f), new(screen.X * 0.8f, screen.Y * 0.78f));

    /// <summary>
    /// Start and end of a drag that moves the Atlas by as much of <paramref name="move"/> as fits. The start keeps clear of
    /// <paramref name="blocked"/> (x, y, width, height), so the press never lands on a map. Null: no free place.
    /// </summary>
    internal static (Vector2 From, Vector2 To)? Next(Vector2 screen, Vector2 move, IReadOnlyList<Vector4> blocked, Func<Vector2, bool> usable)
    {
        var (min, max) = Area(screen);
        var room = max - min;
        var share = Math.Min(1f, Math.Min(room.X * 0.75f / Math.Max(1f, Math.Abs(move.X)), room.Y * 0.75f / Math.Max(1f, Math.Abs(move.Y))));
        var step = move * share;
        // Where the drag may start so that it also ends inside the area.
        var from = Vector2.Max(min, min - step);
        var to = Vector2.Min(max, max - step);
        const int grid = 12;
        for (var i = 0; i <= grid * grid; i++)
        {
            // Spread over the whole area first instead of trying neighbours of a blocked place.
            var at = from + (to - from) * new Vector2(i * 5 % (grid + 1) / (float)grid, i * 7 % (grid * grid + 1) / (float)(grid * grid));
            const float gap = 12f;
            if (blocked.Any(b => at.X > b.X - gap && at.X < b.X + b.Z + gap && at.Y > b.Y - gap && at.Y < b.Y + b.W + gap)) continue;
            if (usable(at)) return (at, at + step);
        }
        return null;
    }
}
