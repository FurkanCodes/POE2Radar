using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay.Navigation;

/// <summary>
/// The names on the ground paths. A name keeps its exact spot once it is written, whatever small corrections the line
/// makes. When the line really goes elsewhere the name fades out and another one is written. Names never overlap.
/// </summary>
public sealed class GroundTitles
{
    public const float Height = 3.6f;          // cells, one line of text
    private const float First = 28f;           // cells ahead of the player
    private const float Every = 96f;           // between two names on one route, more when there are many routes
    private const float Space = 4f;            // free cells before and after a name
    private const float OffLine = 2.2f;        // cells the line may move away before the name is given up
    private const float FadeSeconds = 0.25f;

    public readonly record struct Route(string Id, GroundPath Path, string Text, float Half);

    public sealed class Title
    {
        public required string RouteId { get; init; }
        public required string Text { get; init; }
        public required NumVec2 Spot { get; init; }
        public required NumVec2 Way { get; init; }
        public required float Half { get; init; }
        public required float Z { get; init; }
        public required float Rise { get; init; }      // height per cell along the name
        /// <summary>Which way it reads, chosen when it is first drawn: 1 or -1, 0 = not drawn yet.</summary>
        public float Reading { get; set; }
        public float Feet { get; set; }
        public float Opacity => _shown * _onPath;

        internal bool Leaving;
        internal float _shown, _onPath;

        /// <summary>How much of a line stays visible at a place: none beneath the name.</summary>
        public float LineLeft(NumVec2 at)
        {
            var away = at - Spot;
            var along = MathF.Abs(NumVec2.Dot(away, Way)) - Half - 0.5f;
            var across = MathF.Abs(Way.X * away.Y - Way.Y * away.X) - 1.6f;
            if (along > 4f || across > 1f) return 1f;
            return 1f - _shown * (1f - GroundPath.Smooth(along / 4f)) * (1f - GroundPath.Smooth(across));
        }
    }

    private readonly List<Title> _titles = [];
    public IReadOnlyList<Title> All => _titles;

    public void Clear() => _titles.Clear();

    public void Update(IReadOnlyList<Route> routes, float seconds)
    {
        foreach (var title in _titles)
        {
            if (!title.Leaving) Check(title, routes);
            title._shown = Math.Clamp(title._shown + (title.Leaving ? -seconds : seconds) / FadeSeconds, 0f, 1f);
        }
        _titles.RemoveAll(t => t.Leaving && (t._shown <= 0f || t._onPath <= 0f));

        // Every route gets its first name before any is repeated.
        var every = Math.Max(Every, routes.Sum(r => 2f * (r.Half + Space)));
        foreach (var repeat in (bool[])[false, true])
            foreach (var route in routes)
                if (route.Text.Length > 0 && repeat == _titles.Exists(t => !t.Leaving && t.RouteId == route.Id))
                    Write(route, every);
    }

    private static void Check(Title title, IReadOnlyList<Route> routes)
    {
        foreach (var route in routes)
        {
            if (route.Id != title.RouteId) continue;
            if (route.Text != title.Text || route.Path.Lane.Length < 2) break;
            var near = PathLanes.Nearest(route.Path.Lane, title.Spot, GroundPath.Spacing, OffLine);
            if (near.Distance >= OffLine || NumVec2.Dot(near.Way, title.Way) < 0.85f) break;
            title._onPath = Visible(route, near.Along);
            title.Leaving = near.Along < route.Path.From;
            return;
        }
        title.Leaving = true;
    }

    private static float Visible(Route route, float along)
        => MathF.Min(route.Path.OpacityAt(along - route.Half), route.Path.OpacityAt(along + route.Half));

    private void Write(Route route, float every)
    {
        var (path, half) = (route.Path, route.Half);
        var last = Math.Min((path.Lane.Length - 1) * GroundPath.Spacing - half - 5f, path.From + GroundPath.Reach * 0.75f);
        var from = path.From + First;
        foreach (var title in _titles)
            if (!title.Leaving && title.RouteId == route.Id)
                from = Math.Max(from, PathLanes.Nearest(path.Lane, title.Spot, GroundPath.Spacing, OffLine).Along + every);

        // A straight piece if there is one: the letters stand in one row.
        foreach (var tolerance in (float[])[0.8f, 3f])
            for (var at = from; at <= last; at += 3f)
            {
                var (a, b) = (path.LaneAt(at - half), path.LaneAt(at + half));
                var way = b.Grid - a.Grid;
                if (way.Length() < half) continue;
                way = NumVec2.Normalize(way);
                var middle = path.LaneAt(at);
                if (Bend(path, at, half, a.Grid, way) > tolerance || !Free(middle.Grid, way, half)) continue;
                _titles.Add(new Title
                {
                    RouteId = route.Id, Text = route.Text, Half = half, Way = way,
                    Spot = NumVec2.Lerp(middle.Grid, (a.Grid + b.Grid) * 0.5f, 0.5f),
                    Z = middle.Z, Rise = (b.Z - a.Z) / (2f * half),
                    _onPath = Visible(route, at),
                });
                return;
            }
    }

    private static float Bend(GroundPath path, float at, float half, NumVec2 start, NumVec2 way)
    {
        var most = 0f;
        for (var along = at - half; along <= at + half; along += GroundPath.Spacing)
        {
            var away = path.LaneAt(along).Grid - start;
            most = Math.Max(most, MathF.Abs(way.X * away.Y - way.Y * away.X));
        }
        return most;
    }

    private bool Free(NumVec2 spot, NumVec2 way, float half)
    {
        foreach (var other in _titles)
        {
            // Both as boxes: they are apart when there is room along or across either of them.
            var away = spot - other.Spot;
            if (!Apart(away, other.Way, other.Half, way, half) && !Apart(away, way, half, other.Way, other.Half)) return false;
        }
        return true;

        static bool Apart(NumVec2 away, NumVec2 way, float half, NumVec2 otherWay, float otherHalf)
        {
            var straight = MathF.Abs(NumVec2.Dot(way, otherWay));
            var turned = MathF.Sqrt(Math.Max(0f, 1f - straight * straight));
            var along = half + otherHalf * straight + Height * 0.5f * turned + Space;
            var across = Height * 0.5f + otherHalf * turned + Height * 0.5f * straight + 0.6f;
            return MathF.Abs(NumVec2.Dot(away, way)) > along || MathF.Abs(way.X * away.Y - way.Y * away.X) > across;
        }
    }
}
