using System.Diagnostics;
using ImGuiNET;
using POE2Radar.Overlay.Navigation;
using NumVec2 = System.Numerics.Vector2;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

namespace POE2Radar.Overlay;

/// <summary>Routes as soft strips lying on the ground, seen in the game's own perspective.</summary>
public sealed partial class ImGuiRadarOverlay
{
    private const float StripHalfWidth = 1.1f;   // cells; soft from the core to the edge
    private const float StripCore = 0.3f;
    private const float StripOpacity = 0.8f;
    private const float WaveLength = 30f;        // cells between two light waves running to the goal
    private const float WavesPerSecond = 0.7f;
    private const float GoalRing = 3f;           // cells
    private const float TitleHeight = 3.6f;      // cells, one line of text
    private const float SameWay = 3f;            // cells; routes closer than this share a title

    private readonly Dictionary<string, GroundPath> _groundPaths = new();
    private readonly List<GroundPath> _groundDrawn = [];
    private readonly List<GroundRoute> _groundRoutes = [];
    private readonly record struct GroundRoute(GroundPath Path, string Title, NumVec3 Color, (int x, int y)? Goal);
    private uint _groundArea;
    private long _groundStamp;

    private void DrawPathsWorld(ImDrawListPtr dl, RenderContext ctx)
    {
        if (ctx.CameraMatrix is not { Length: >= 16 } m) return;
        float W = ctx.WindowWidth, H = ctx.WindowHeight;

        var seconds = (float)((_renderStamp - _groundStamp) / (double)Stopwatch.Frequency);
        if (_groundArea != ctx.AreaHash || seconds > 0.5f) _groundPaths.Clear();
        (_groundArea, _groundStamp) = (ctx.AreaHash, _renderStamp);
        seconds = Math.Clamp(seconds, 0f, 0.1f);
        _groundDrawn.Clear();
        _groundRoutes.Clear();

        if (ctx.ShowPathWorld && ctx.ShowGroundWaypoints)
            foreach (var path in ctx.SelectedPaths)
                AddGroundRoute(ctx, path.TargetId, path.Label, path.Points, path.LiveGoal, ParseHexColor(path.Color), seconds);
        AddCampaignRoute(ctx, seconds);
        for (var i = 0; i < _groundRoutes.Count; i++) DrawGroundRoute(dl, ctx, i, m, W, H);
        DrawCampaignPathWorld(dl, ctx, m, W, H);

        foreach (var id in _groundPaths.Where(p => !_groundDrawn.Contains(p.Value)).Select(p => p.Key).ToList())
            _groundPaths.Remove(id);
    }

    private void AddGroundRoute(
        RenderContext ctx, string id, string title, (int x, int y)[] route, (int x, int y)? goal, NumVec3 color, float seconds)
    {
        if (route.Length == 0) return;
        if (!_groundPaths.TryGetValue(id, out var path)) _groundPaths[id] = path = new GroundPath();
        path.Update(ctx.RawPlayerGrid, route, goal, ctx.Terrain?.Heights, ctx.PlayerWorld.Z, seconds);
        _groundRoutes.Add(new GroundRoute(path, title, color, goal));
    }

    private void DrawGroundRoute(ImDrawListPtr dl, RenderContext ctx, int index, float[] matrix, float width, float height)
    {
        var (path, _, color, goal) = _groundRoutes[index];
        var titles = DrawTitles(dl, index, matrix, width, height);
        var time = (float)(_renderStamp / (double)Stopwatch.Frequency % 1000.0);
        var strip = new GroundStrip(dl, matrix, width, height, color);
        for (var i = 0; i < path.Count; i++)
        {
            var opacity = path.Opacity(i);
            // The line makes room for the title.
            foreach (var (middle, half) in titles)
                opacity *= GroundPath.Smooth((MathF.Abs(i * GroundPath.Spacing - middle) - half) / 4f);
            if (opacity <= 0.004f) { strip.Break(); continue; }
            var here = path.Grid(i);
            var along = path.Grid(Math.Min(i + 1, path.Count - 1)) - path.Grid(Math.Max(i - 1, 0));
            var length = along.Length();
            if (length < 0.001f) continue;
            var wave = 0.5f + 0.5f * MathF.Cos(MathF.Tau * (path.ToGoal(i) / WaveLength + time * WavesPerSecond));
            strip.Add(here, path.Z(i), new NumVec2(-along.Y, along.X) / length,
                StripOpacity * opacity * FreeOfOthers(here) * (0.55f + 0.45f * wave * wave));
        }
        _groundDrawn.Add(path);

        if (goal is { } g)
        {
            var center = new NumVec2(g.x, g.y);
            var z = PathWorldZ(ctx, g.x, g.y);
            var ring = new GroundStrip(dl, matrix, width, height, color);
            for (var i = 0; i <= 32; i++)
            {
                var (sin, cos) = MathF.SinCos(MathF.Tau * i / 32);
                ring.Add(center + new NumVec2(cos, sin) * GoalRing, z, new NumVec2(cos, sin), StripOpacity);
            }
        }
    }

    /// <summary>What the route leads to, written along the line like a road name. Returns the places taken.</summary>
    private List<(float Middle, float Half)> DrawTitles(ImDrawListPtr dl, int index, float[] matrix, float width, float height)
    {
        var (path, title, color, _) = _groundRoutes[index];
        var taken = new List<(float, float)>();
        if (string.IsNullOrWhiteSpace(title)) return taken;
        var font = ImGui.GetFont();
        var cells = TitleHeight / font.FontSize;
        foreach (var middle in path.Titles(ImGui.CalcTextSize(title).X * cells * 0.5f))
        {
            var spot = path.At(middle).Grid;
            if (FreeOfOthers(spot) < 0.9f) continue;   // the other route's title covers this one
            var text = TitleOnSharedWay(index, spot);
            var half = ImGui.CalcTextSize(text).X * cells * 0.5f;
            if (middle - half < 0f || middle + half > (path.Count - 1) * GroundPath.Spacing) continue;
            var opacity = MathF.Min(path.OpacityAt(middle - half), path.OpacityAt(middle + half));
            if (opacity > 0.02f
                && !DrawTextOnGround(dl, font, text, path, middle, cells, NumVec3.Lerp(color, NumVec3.One, 0.35f), opacity, matrix, width, height))
                continue;
            taken.Add((middle, half + 0.5f));
        }
        return taken;
    }

    /// <summary>"Ritual", or "Ritual · Breach" while routes to both still run together.</summary>
    private string TitleOnSharedWay(int index, NumVec2 spot)
    {
        var names = new List<string> { _groundRoutes[index].Title };
        for (var i = index + 1; i < _groundRoutes.Count && names.Count < 3; i++)
        {
            var (path, title, _, _) = _groundRoutes[i];
            if (string.IsNullOrWhiteSpace(title) || names.Contains(title)) continue;
            if (DistanceTo(path, spot) < SameWay) names.Add(title);
        }
        return string.Join(" · ", names);
    }

    /// <summary>Puts every letter on the ground, following the line. False when a part is not in front of the camera.</summary>
    private static bool DrawTextOnGround(
        ImDrawListPtr dl, ImFontPtr font, string text, GroundPath path, float middle, float cells, NumVec3 color, float opacity,
        float[] matrix, float width, float height)
    {
        bool OnScreen(NumVec2 grid, float z, out NumVec2 at)
        {
            var ok = TryProjectGridToScreen(grid.X, grid.Y, z, matrix, width, height, out var x, out var y)
                && MathF.Abs(x) < width * 2f && MathF.Abs(y) < height * 2f;
            at = new NumVec2(x, y);
            return ok;
        }

        var (center, centerZ, way) = path.At(middle);
        if (!OnScreen(center, centerZ, out var here) || !OnScreen(center + way, centerZ, out var ahead)
            || !OnScreen(center + new NumVec2(-way.Y, way.X), centerZ, out var beside)) return false;
        if (here.X < -300f || here.X > width + 300f || here.Y < -300f || here.Y > height + 300f) return true;
        // Read from left to right, with the letters' feet toward the bottom, whichever way the route runs.
        var reading = ahead.X >= here.X ? 1f : -1f;
        var (right, down) = ((ahead - here) * reading, beside - here);
        var feet = right.X * down.Y - right.Y * down.X > 0f ? 1f : -1f;

        // ImGui lays the letters out flat at a spot it does not cut off; then each one is moved to its place.
        var flat = new NumVec2(64f, 64f);
        var size = ImGui.CalcTextSize(text);
        for (var pass = 0; pass < 2; pass++)
        {
            var ink = ImGui.ColorConvertFloat4ToU32(pass == 0 ? new NumVec4(0f, 0f, 0f, 0.75f * opacity) : new NumVec4(color, opacity));
            var shadow = pass == 0 ? new NumVec2(1.5f, 1.5f) : NumVec2.Zero;
            var first = dl.VtxBuffer.Size;
            dl.AddText(font, font.FontSize, flat, ink, text);
            for (var letter = first; letter + 3 < dl.VtxBuffer.Size; letter += 4)
            {
                var center2 = (dl.VtxBuffer[letter].pos.X + dl.VtxBuffer[letter + 2].pos.X) * 0.5f;
                var (spot, z, direction) = path.At(middle + (center2 - flat.X - size.X * 0.5f) * cells * reading);
                var across = new NumVec2(-direction.Y, direction.X) * feet;
                for (var corner = 0; corner < 4; corner++)
                {
                    var vertex = dl.VtxBuffer[letter + corner];
                    var grid = spot
                        + direction * ((vertex.pos.X - center2) * cells * reading)
                        + across * ((vertex.pos.Y - flat.Y - size.Y * 0.5f) * cells);
                    if (OnScreen(grid, z, out var at)) vertex.pos = at + shadow;
                    else vertex.col = 0;
                }
            }
        }
        return true;
    }

    private static float DistanceTo(GroundPath path, NumVec2 at)
    {
        var nearest = float.MaxValue;
        for (var i = 0; i < path.Count;)
        {
            var distance = NumVec2.Distance(path.Grid(i), at);
            nearest = Math.Min(nearest, distance);
            // A line that is far away here cannot be close again until it has covered that distance.
            i += Math.Max(2, (int)((distance - 6f) / GroundPath.Spacing));
        }
        return nearest;
    }

    /// <summary>Routes that share a way are drawn once there; the others start where they branch off.</summary>
    private float FreeOfOthers(NumVec2 at)
    {
        var nearest = float.MaxValue;
        foreach (var other in _groundDrawn) nearest = Math.Min(nearest, DistanceTo(other, at));
        return GroundPath.Smooth((nearest - 2.5f) / 3.5f);
    }

    /// <summary>A strip on the ground: full color in the middle, nothing at the edges, no seams between the pieces.</summary>
    private struct GroundStrip(ImDrawListPtr dl, float[] matrix, float width, float height, NumVec3 color)
    {
        private static readonly float[] Across = [-StripHalfWidth, -StripCore, StripCore, StripHalfWidth];
        private readonly NumVec2 _white = ImGui.GetFontTexUvWhitePixel();
        private readonly uint _edge = ImGui.ColorConvertFloat4ToU32(new NumVec4(color, 0f));
        private readonly NumVec3 _core = NumVec3.Lerp(color, NumVec3.One, 0.2f);
        private uint _before;
        private bool _joined;

        public void Break() => _joined = false;

        public void Add(NumVec2 grid, float z, NumVec2 side, float opacity)
        {
            Span<NumVec2> at = stackalloc NumVec2[4];
            var visible = false;
            for (var i = 0; i < 4; i++)
            {
                var p = grid + side * Across[i];
                // Points almost level with the camera land absurdly far away.
                if (!TryProjectGridToScreen(p.X, p.Y, z, matrix, width, height, out var x, out var y)
                    || MathF.Abs(x) > width * 4f || MathF.Abs(y) > height * 4f) { Break(); return; }
                at[i] = new NumVec2(x, y);
                visible |= x > -200f && x < width + 200f && y > -200f && y < height + 200f;
            }
            if (!visible) { Break(); return; }

            dl.PrimReserve(_joined ? 18 : 0, 4);
            var first = dl._VtxCurrentIdx;
            if (_joined)
                for (uint i = 0; i < 3; i++)
                {
                    dl.PrimWriteIdx((ushort)(_before + i));
                    dl.PrimWriteIdx((ushort)(_before + i + 1));
                    dl.PrimWriteIdx((ushort)(first + i + 1));
                    dl.PrimWriteIdx((ushort)(_before + i));
                    dl.PrimWriteIdx((ushort)(first + i + 1));
                    dl.PrimWriteIdx((ushort)(first + i));
                }
            var core = ImGui.ColorConvertFloat4ToU32(new NumVec4(_core, opacity));
            for (var i = 0; i < 4; i++) dl.PrimWriteVtx(at[i], _white, i is 0 or 3 ? _edge : core);
            (_before, _joined) = (first, true);
        }
    }
}
