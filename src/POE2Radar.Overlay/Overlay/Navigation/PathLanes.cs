using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay.Navigation;

/// <summary>
/// Routes that go the same way lie on top of each other and look like one. This puts them side by side there, like
/// lanes, each on the side where it leaves later, so they never cross.
/// </summary>
public static class PathLanes
{
    private const float Together = 1.5f;   // cells; closer than this is the same way
    private const float Apart = 7f;        // from here on they are two ways

    /// <param name="Points">The line in its lane.</param>
    /// <param name="Width">Per point: 1, or less where the lanes had to move closer together.</param>
    public readonly record struct Lane(NumVec2[] Points, float[] Width);

    /// <summary>Lines of points <paramref name="spacing"/> cells apart, all beginning at the player. Up to
    /// <paramref name="fullLanes"/> lanes keep the whole gap; more of them share the same room.</summary>
    public static Lane[] Separate(IReadOnlyList<NumVec2[]> lines, float spacing, float gap, int fullLanes)
    {
        var placed = lines.Select(l => (NumVec2[])l.Clone()).ToArray();
        var crowd = placed.Select(l => new float[l.Length]).ToArray(); // others beside each point
        if (lines.Count < 2) return Result();

        // Nearly the same becomes exactly the same, otherwise the lanes would be uneven.
        for (var j = 1; j < placed.Length; j++)
            for (var i = 0; i < j; i++)
            {
                if (placed[i].Length < 2) continue;
                var (x, y) = (new float[placed[j].Length], new float[placed[j].Length]);
                for (var k = 0; k < placed[j].Length; k++)
                {
                    var near = Nearest(placed[i], placed[j][k], spacing, Apart);
                    if (!near.Inside) continue;
                    var pull = (near.At - placed[j][k]) * (1f - GroundPath.Smooth((near.Distance - Together) / (Apart - Together)));
                    (x[k], y[k]) = (pull.X, pull.Y);
                }
                Round(x);   // no kink where they part
                Round(y);
                for (var k = 0; k < placed[j].Length; k++) placed[j][k] += new NumVec2(x[k], y[k]);
            }

        var side = placed.Select(l => new float[l.Length]).ToArray();
        for (var j = 1; j < placed.Length; j++)
            for (var i = 0; i < j; i++)
            {
                if (placed[i].Length < 2 || placed[j].Length < 2) continue;
                var left = LeavesLeft(placed[i], placed[j], spacing) ? 1f : -1f;
                Push(side[j], crowd[j], placed[j], placed[i], left, spacing, gap);
                Push(side[i], crowd[i], placed[i], placed[j], -left, spacing, gap);
            }

        for (var j = 0; j < placed.Length; j++)
        {
            var line = placed[j];
            if (line.Length < 2) continue;
            Round(side[j]);
            Round(crowd[j]);
            var moved = new NumVec2[line.Length];
            for (var k = 0; k < line.Length; k++)
            {
                // All lanes begin at the player.
                var fromStart = GroundPath.Smooth(k * spacing / (gap * 3f));
                moved[k] = line[k] + Left(line, k) * side[j][k] * fromStart * Width(crowd[j][k]);
            }
            placed[j] = moved;
        }
        return Result();

        float Width(float others) => Math.Min(1f, (fullLanes - 1) / Math.Max(others, 0.01f));
        Lane[] Result() => placed.Select((l, j) => new Lane(l, Array.ConvertAll(crowd[j], Width))).ToArray();
    }

    /// <summary>Does <paramref name="other"/> go off to the left of <paramref name="line"/> where they part?</summary>
    private static bool LeavesLeft(NumVec2[] line, NumVec2[] other, float spacing)
    {
        foreach (var point in other)
        {
            var near = Nearest(line, point, spacing, float.MaxValue);
            if (!near.Inside) break;              // the line ends on the way
            if (near.Distance < Apart) continue;
            var away = point - near.At;
            return near.Way.X * away.Y - near.Way.Y * away.X > 0f;
        }
        return true;
    }

    private static void Push(float[] side, float[] crowd, NumVec2[] line, NumVec2[] other, float direction, float spacing, float gap)
    {
        for (var k = 0; k < line.Length; k++)
        {
            // Eases off slower than the routes part, so the gap never gets smaller there.
            var near = Nearest(other, line[k], spacing, gap * 3f);
            var share = 1f - GroundPath.Smooth(near.Distance / (gap * 3f));
            side[k] += direction * 0.5f * gap * share;
            crowd[k] += share;
        }
    }

    private static NumVec2 Left(NumVec2[] line, int k)
    {
        var way = line[Math.Min(k + 5, line.Length - 1)] - line[Math.Max(k - 5, 0)];
        return way.LengthSquared() < 1e-6f ? NumVec2.Zero : NumVec2.Normalize(new NumVec2(-way.Y, way.X));
    }

    private static void Round(float[] v)
    {
        for (var pass = 0; pass < 16; pass++)
            for (var i = 1; i < v.Length - 1; i++) v[i] = (v[i - 1] + v[i] * 2f + v[i + 1]) * 0.25f;
    }

    /// <summary>Nearest place on a line. Beyond <paramref name="limit"/> the distance is only "further than that".</summary>
    internal static (NumVec2 At, NumVec2 Way, float Distance, float Along, bool Inside) Nearest(
        NumVec2[] line, NumVec2 point, float spacing, float limit)
    {
        var (best, at, segment, part) = (limit, line[0], -1, 0f);
        for (var i = 0; i < line.Length - 1;)
        {
            var step = line[i + 1] - line[i];
            var squared = step.LengthSquared();
            var t = squared < 1e-6f ? 0f : Math.Clamp(NumVec2.Dot(point - line[i], step) / squared, 0f, 1f);
            var spot = line[i] + step * t;
            var distance = NumVec2.Distance(point, spot);
            if (distance < best) (best, at, segment, part) = (distance, spot, i, t);
            // A line that is far away here cannot be close again until it has covered that distance.
            i += Math.Max(1, (int)((distance - best) / (spacing * 1.5f)));
        }
        if (segment < 0) return (at, NumVec2.UnitX, float.MaxValue, 0f, false);
        var way = line[Math.Min(segment + 2, line.Length - 1)] - line[Math.Max(segment - 1, 0)];
        return (at, way.LengthSquared() < 1e-6f ? NumVec2.UnitX : NumVec2.Normalize(way), best, (segment + part) * spacing,
            segment < line.Length - 2 || part < 1f);
    }

    /// <summary>Points every <paramref name="spacing"/> cells, counted from the goal so they stay put while the player walks.</summary>
    public static NumVec2[] FromGoal(IReadOnlyList<(int x, int y)> route, float spacing)
    {
        var points = new List<NumVec2>();
        var next = 0f;
        for (var i = route.Count - 1; i > 0; i--)
        {
            var (from, to) = (new NumVec2(route[i].x, route[i].y), new NumVec2(route[i - 1].x, route[i - 1].y));
            var length = NumVec2.Distance(from, to);
            for (; next < length; next += spacing) points.Add(NumVec2.Lerp(from, to, next / length));
            next -= length;
        }
        if (route.Count > 0) points.Add(new NumVec2(route[0].x, route[0].y));
        points.Reverse();
        return points.ToArray();
    }

    /// <summary>Which points are needed to draw the line; the others do not change how it looks.</summary>
    public static int[] Corners(NumVec2[] line, float tolerance)
    {
        if (line.Length < 3) return Enumerable.Range(0, line.Length).ToArray();
        var kept = new List<int> { 0 };
        var first = 0;
        for (var i = 2; i < line.Length; i++)
        {
            var way = line[i] - line[first];
            var length = way.Length();
            var straight = length > 1e-3f && i - first < 40;
            for (var k = first + 1; k < i && straight; k++)
            {
                var off = line[k] - line[first];
                straight = MathF.Abs(way.X * off.Y - way.Y * off.X) <= tolerance * length;
            }
            if (straight) continue;
            first = i - 1;
            kept.Add(first);
        }
        kept.Add(line.Length - 1);
        return kept.ToArray();
    }
}
