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
    private const float LaneGap = 3.2f;          // cells between routes that go the same way
    private const int FullLanes = 3;             // more routes than this share the room of so many

    private readonly Dictionary<string, GroundPath> _groundPaths = new();
    private (GroundPath Path, int Version)[] _groundLanes = [];
    private readonly GroundTitles _groundTitles = new();
    private readonly List<GroundRoute> _groundRoutes = [];
    private readonly record struct GroundRoute(string Id, GroundPath Path, string Title, NumVec3 Color, (int x, int y)? Goal);
    private uint _groundArea;
    private long _groundStamp;

    private void DrawPathsWorld(ImDrawListPtr dl, RenderContext ctx)
    {
        if (ctx.CameraMatrix is not { Length: >= 16 } m) return;
        float W = ctx.WindowWidth, H = ctx.WindowHeight;

        var seconds = (float)((_renderStamp - _groundStamp) / (double)Stopwatch.Frequency);
        if (_groundArea != ctx.AreaHash || seconds > 0.5f)
        {
            _groundPaths.Clear();
            _groundTitles.Clear();
        }
        (_groundArea, _groundStamp) = (ctx.AreaHash, _renderStamp);
        seconds = Math.Clamp(seconds, 0f, 0.1f);
        _groundRoutes.Clear();

        if (ctx.ShowPathWorld && ctx.ShowGroundWaypoints)
            foreach (var path in ctx.SelectedPaths)
                AddGroundRoute(ctx, path.TargetId, path.Label, path.Points, path.LiveGoal, ParseHexColor(path.Color), seconds);
        AddCampaignRoute(ctx, seconds);
        PlaceGroundLanes();
        var cells = GroundTitles.Height / ImGui.GetFont().FontSize;
        _groundTitles.Update(
            _groundRoutes.Select(r => new GroundTitles.Route(r.Id, r.Path, r.Title, ImGui.CalcTextSize(r.Title).X * cells * 0.5f)).ToArray(), seconds);
        foreach (var route in _groundRoutes) DrawGroundRoute(dl, ctx, route, m, W, H);
        foreach (var title in _groundTitles.All)
        {
            var route = _groundRoutes.Find(r => r.Id == title.RouteId);
            if (route.Path is not null) DrawTitle(dl, title, route.Color, m, W, H);
        }
        DrawCampaignPathWorld(dl, ctx, m, W, H);

        foreach (var id in _groundPaths.Where(p => !_groundRoutes.Exists(r => r.Path == p.Value)).Select(p => p.Key).ToList())
            _groundPaths.Remove(id);
    }

    private void AddGroundRoute(
        RenderContext ctx, string id, string title, (int x, int y)[] route, (int x, int y)? goal, NumVec3 color, float seconds)
    {
        if (route.Length == 0) return;
        if (!_groundPaths.TryGetValue(id, out var path)) _groundPaths[id] = path = new GroundPath();
        path.Update(ctx.RawPlayerGrid, route, goal, ctx.Terrain?.Heights, ctx.PlayerWorld.Z, seconds);
        _groundRoutes.Add(new GroundRoute(id, path, title, color, goal));
    }

    /// <summary>Lines stay fixed on the ground, so lanes only change when a line was added, removed or replaced.</summary>
    private void PlaceGroundLanes()
    {
        var now = _groundRoutes.Select(r => (r.Path, r.Path.Version)).ToArray();
        if (now.AsSpan().SequenceEqual(_groundLanes)) return;
        _groundLanes = now;
        var placed = PathLanes.Separate(_groundRoutes.Select(r => r.Path.Line).ToArray(), GroundPath.Spacing, LaneGap, FullLanes);
        for (var i = 0; i < placed.Length; i++) _groundRoutes[i].Path.Place(placed[i].Points, placed[i].Width);
    }

    private void DrawGroundRoute(ImDrawListPtr dl, RenderContext ctx, GroundRoute route, float[] matrix, float width, float height)
    {
        var (_, path, _, color, goal) = route;
        var time = (float)(_renderStamp / (double)Stopwatch.Frequency % 1000.0);
        var strip = new GroundStrip(dl, matrix, width, height, color);
        for (var i = 0; i < path.Count; i++)
        {
            var opacity = path.Opacity(i);
            var here = path.Grid(i);
            foreach (var title in _groundTitles.All) opacity *= title.LineLeft(here);
            if (opacity <= 0.004f) { strip.Break(); continue; }
            var along = path.Grid(Math.Min(i + 1, path.Count - 1)) - path.Grid(Math.Max(i - 1, 0));
            var length = along.Length();
            if (length < 0.001f) continue;
            var wave = 0.5f + 0.5f * MathF.Cos(MathF.Tau * (path.ToGoal(i) / WaveLength + time * WavesPerSecond));
            strip.Add(here, path.Z(i), new NumVec2(-along.Y, along.X) / length * path.Width(i),
                StripOpacity * opacity * (0.55f + 0.45f * wave * wave));
        }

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

    /// <summary>Puts every letter on the ground. All of it is fixed there; only the camera moves.</summary>
    private static void DrawTitle(ImDrawListPtr dl, GroundTitles.Title title, NumVec3 color, float[] matrix, float width, float height)
    {
        bool OnScreen(NumVec2 grid, float z, out NumVec2 at)
        {
            var ok = TryProjectGridToScreen(grid.X, grid.Y, z, matrix, width, height, out var x, out var y)
                && MathF.Abs(x) < width * 2f && MathF.Abs(y) < height * 2f;
            at = new NumVec2(x, y);
            return ok;
        }

        var (spot, way) = (title.Spot, title.Way);
        var beside = new NumVec2(-way.Y, way.X);
        if (title.Opacity < 0.02f || !OnScreen(spot, title.Z, out var here)
            || here.X < -300f || here.X > width + 300f || here.Y < -300f || here.Y > height + 300f) return;
        if (title.Reading == 0f)
        {
            // Read from left to right, with the letters' feet toward the bottom, whichever way the route runs.
            if (!OnScreen(spot + way, title.Z, out var ahead) || !OnScreen(spot + beside, title.Z, out var aside)) return;
            title.Reading = ahead.X >= here.X ? 1f : -1f;
            var (right, down) = ((ahead - here) * title.Reading, aside - here);
            title.Feet = right.X * down.Y - right.Y * down.X > 0f ? 1f : -1f;
        }

        // ImGui lays the letters out flat at a spot it does not cut off; then each corner is moved to its place.
        var font = ImGui.GetFont();
        var cells = GroundTitles.Height / font.FontSize;
        var flat = new NumVec2(64f, 64f);
        var middle = flat + ImGui.CalcTextSize(title.Text) * 0.5f;
        color = NumVec3.Lerp(color, NumVec3.One, 0.35f);
        for (var pass = 0; pass < 2; pass++)
        {
            var ink = ImGui.ColorConvertFloat4ToU32(
                pass == 0 ? new NumVec4(0f, 0f, 0f, 0.75f * title.Opacity) : new NumVec4(color, title.Opacity));
            var shadow = pass == 0 ? new NumVec2(1.5f, 1.5f) : NumVec2.Zero;
            var first = dl.VtxBuffer.Size;
            dl.AddText(font, font.FontSize, flat, ink, title.Text);
            for (var i = first; i < dl.VtxBuffer.Size; i++)
            {
                var vertex = dl.VtxBuffer[i];
                var along = (vertex.pos.X - middle.X) * cells * title.Reading;
                var across = (vertex.pos.Y - middle.Y) * cells * title.Feet;
                if (OnScreen(spot + way * along + beside * across, title.Z + title.Rise * along, out var at)) vertex.pos = at + shadow;
                else vertex.col = 0;
            }
        }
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
