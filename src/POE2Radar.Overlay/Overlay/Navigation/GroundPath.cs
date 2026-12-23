using POE2Radar.Core.Game;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay.Navigation;

/// <summary>
/// One route as it lies on the ground. The planner sends a slightly different route every few steps; drawn as is,
/// the line would twitch while walking. So this line stays where it is and the player walks along it. Only a real
/// change (off the line, new goal, clearly shorter way) replaces it, and then the old line slides into the new one.
/// </summary>
public sealed class GroundPath
{
    public const float Reach = 220f;          // grid cells ahead, a little more than the screen shows
    public const float Spacing = 1.5f;        // cells between two points
    private const float Built = Reach * 2f;   // built further than drawn, so it is rarely extended
    private const float OffLine = 5f;         // cells beside the line before it is replaced
    private const float LongestSlide = 14f;   // a line further away than this fades in instead of sliding
    private const float SlideSeconds = 0.18f;
    private const float FadeSeconds = 0.25f;
    private const int RoundingPasses = 12;    // about 4 cells: rounds corners, stays off the walls

    private const float FirstTitle = 28f;      // cells ahead of the player
    public const float TitleEvery = 80f;

    private NumVec2[] _line = [];
    private float[] _z = [];
    private NumVec2[] _slide = [];
    private float[] _shown = [];
    private float _total;            // length to the goal from the first point
    private float _walked;           // where the player is on the line
    private float _drawnFrom;        // follows _walked softly
    private float _title;            // where one of the titles is; the others repeat from there
    private (int x, int y) _goal;
    private bool _reachesGoal;
    private TerrainHeights? _heights;

    public int Count => _line.Length;
    /// <summary>Goes up when the line was replaced.</summary>
    public int Version { get; private set; }

    public NumVec2 Grid(int i) => _line[i] + _slide[i];
    public float Z(int i) => _z[i];
    public float ToGoal(int i) => _total - i * Spacing;

    /// <summary>How visible a point is, 0–1: free around the feet, fainter far away, nothing behind the player.</summary>
    public float Opacity(int i) => OpacityAt(i * Spacing);

    public float OpacityAt(float along)
    {
        var ahead = along - _drawnFrom;
        var near = Smooth((ahead - 4f) / 10f);
        var far = 1f - Smooth((ahead - Reach * 0.3f) / (Reach * 0.7f));
        return near * far * _shown[Math.Clamp((int)(along / Spacing), 0, _line.Length - 1)];
    }

    /// <summary>A place on the line, between its points.</summary>
    public (NumVec2 Grid, float Z, NumVec2 Direction) At(float along)
    {
        var i = Math.Clamp((int)(along / Spacing), 0, _line.Length - 2);
        var (a, b) = (Grid(i), Grid(i + 1));
        var t = along / Spacing - i;
        // Over a few points, so letters next to each other do not tilt differently.
        var way = Grid(Math.Min(i + 3, _line.Length - 1)) - Grid(Math.Max(i - 2, 0));
        return (NumVec2.Lerp(a, b, t), _z[i] + (_z[i + 1] - _z[i]) * t,
            way.LengthSquared() < 1e-6f ? NumVec2.UnitX : NumVec2.Normalize(way));
    }

    /// <summary>Middles of the titles from the player to the end of the drawn part. They keep their spot on the ground.</summary>
    public IEnumerable<float> Titles(float halfLength)
    {
        if (_line.Length < 2) yield break;
        var last = Math.Min((_line.Length - 1) * Spacing, _drawnFrom + Reach) - halfLength - (_reachesGoal ? 6f : 0f);
        var at = _title - MathF.Floor((_title - (_drawnFrom - halfLength)) / TitleEvery) * TitleEvery;
        for (; at <= last; at += TitleEvery)
            if (at >= halfLength) yield return at;
    }

    public void Clear() => _line = [];

    public void Update(
        NumVec2 player, IReadOnlyList<(int x, int y)> route, (int x, int y)? goal, TerrainHeights? heights, float flatZ,
        float seconds)
    {
        if (route.Count == 0) { Clear(); return; }
        var end = goal ?? route[^1];
        var length = Length(player, route, end);

        if (_line.Length > 1)
        {
            var (at, beside) = Project(player);
            _walked = at;
            var left = _total - at;
            var keep = end == _goal && ReferenceEquals(heights, _heights) && beside <= OffLine
                && (_reachesGoal || (_line.Length - 1) * Spacing - at >= Reach)
                && MathF.Abs(length - left) <= 12f + left * 0.05f;
            if (!keep) Rebuild(player, route, end, heights, flatZ, length);
        }
        else Rebuild(player, route, end, heights, flatZ, length);

        var slide = MathF.Exp(-seconds / SlideSeconds);
        for (var i = 0; i < _line.Length; i++)
        {
            _slide[i] *= slide;
            _shown[i] = Math.Min(1f, _shown[i] + seconds / FadeSeconds);
        }
        _drawnFrom += (_walked - _drawnFrom) * (1f - MathF.Exp(-seconds / 0.08f));
    }

    private void Rebuild(
        NumVec2 player, IReadOnlyList<(int x, int y)> route, (int x, int y) end, TerrainHeights? heights, float flatZ, float length)
    {
        var title = _line.Length > 1 ? At(_title - MathF.Floor((_title - _walked) / TitleEvery) * TitleEvery).Grid : (NumVec2?)null;
        var old = new NumVec2[_line.Length];
        var oldShown = _shown;
        for (var i = 0; i < old.Length; i++) old[i] = Grid(i);

        _line = Resample(player, route, end, out _reachesGoal);
        Round(_line);
        _z = Array.ConvertAll(_line, p => heights?.At(p) ?? flatZ);
        Round(_z);
        _slide = new NumVec2[_line.Length];
        _shown = new float[_line.Length];
        for (var i = 0; i < _line.Length; i++)
        {
            var best = LongestSlide * LongestSlide;
            for (var k = 0; k < old.Length; k++)
            {
                var distance = NumVec2.DistanceSquared(old[k], _line[i]);
                if (distance >= best) continue;
                best = distance;
                (_slide[i], _shown[i]) = (old[k] - _line[i], oldShown[k]);
            }
        }
        _title = FirstTitle;
        if (title is { } spot && _line.Length > 0)
        {
            var nearest = Enumerable.Range(0, _line.Length).MinBy(i => NumVec2.DistanceSquared(_line[i], spot));
            if (NumVec2.Distance(_line[nearest], spot) < LongestSlide) _title = nearest * Spacing;
        }
        (_total, _walked, _drawnFrom, _goal, _heights) = (length, 0f, 0f, end, heights);
        Version++;
    }

    /// <summary>Nearest place on the line, looking only around where the player was: routes can pass one spot twice.</summary>
    private (float At, float Beside) Project(NumVec2 player)
    {
        var first = Math.Max(0, (int)((_walked - 15f) / Spacing));
        var last = Math.Min(_line.Length - 2, (int)((_walked + 45f) / Spacing));
        var (at, best) = (_walked, float.MaxValue);
        for (var i = first; i <= last; i++)
        {
            var step = _line[i + 1] - _line[i];
            var squared = step.LengthSquared();
            var t = squared < 1e-6f ? 0f : Math.Clamp(NumVec2.Dot(player - _line[i], step) / squared, 0f, 1f);
            var distance = NumVec2.DistanceSquared(player, _line[i] + step * t);
            if (distance < best) (best, at) = (distance, (i + t) * Spacing);
        }
        return (at, MathF.Sqrt(best));
    }

    private static NumVec2[] Resample(
        NumVec2 player, IReadOnlyList<(int x, int y)> route, (int x, int y) end, out bool reachesGoal)
    {
        var points = new List<NumVec2> { player };
        var from = player;
        var next = Spacing;       // distance to the next point
        reachesGoal = true;
        for (var i = 0; i <= route.Count; i++)
        {
            var cell = i < route.Count ? route[i] : end;
            var to = new NumVec2(cell.x, cell.y);
            var length = NumVec2.Distance(from, to);
            var at = next;
            for (; at <= length; at += Spacing)
            {
                points.Add(NumVec2.Lerp(from, to, at / length));
                if (points.Count * Spacing > Built) { reachesGoal = false; return points.ToArray(); }
            }
            next = at - length;
            from = to;
        }
        return points.ToArray();
    }

    private static float Length(NumVec2 player, IReadOnlyList<(int x, int y)> route, (int x, int y) end)
    {
        var (sum, from) = (0f, player);
        for (var i = 0; i <= route.Count; i++)
        {
            var cell = i < route.Count ? route[i] : end;
            var to = new NumVec2(cell.x, cell.y);
            sum += NumVec2.Distance(from, to);
            from = to;
        }
        return sum;
    }

    private static void Round(NumVec2[] v)
    {
        for (var pass = 0; pass < RoundingPasses; pass++)
        {
            if (v.Length < 3) return;
            var before = v[0];
            for (var i = 1; i < v.Length - 1; i++)
            {
                var here = v[i];
                v[i] = (before + here * 2f + v[i + 1]) * 0.25f;
                before = here;
            }
        }
    }

    private static void Round(float[] v)
    {
        for (var pass = 0; pass < RoundingPasses; pass++)
        {
            if (v.Length < 3) return;
            var before = v[0];
            for (var i = 1; i < v.Length - 1; i++)
            {
                var here = v[i];
                v[i] = (before + here * 2f + v[i + 1]) * 0.25f;
                before = here;
            }
        }
    }

    internal static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
