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
    private const int GroundPathFps = 144;       // at 60 the line visibly trails the ground while walking
    private const int NormalFps = 60;
    private const float StripHalfWidth = 1.1f;   // cells; soft from the core to the edge
    private const float StripCore = 0.3f;
    private const float StripOpacity = 0.8f;
    private const float WaveLength = 30f;        // cells between two light waves running to the goal
    private const float WavesPerSecond = 0.7f;
    private const float GoalRing = 3f;           // cells

    /// <summary>Reads the game's camera now. The one in <see cref="RenderContext"/> is up to 60 ms old.</summary>
    public Func<float[]?>? ReadCamera { get; set; }

    private readonly Dictionary<string, GroundPath> _groundPaths = new();
    private readonly List<GroundPath> _groundDrawn = [];
    private uint _groundArea;
    private long _groundStamp;

    private RenderContext? WithFreshCamera(RenderContext? ctx)
        => ctx is { InGame: true, Active: true, CameraMatrix: not null } && ReadCamera?.Invoke() is { Length: >= 16 } now
            ? ctx with { CameraMatrix = now }
            : ctx;

    private void DrawPathsWorld(ImDrawListPtr dl, RenderContext ctx)
    {
        if (ctx.CameraMatrix is not { Length: >= 16 } m) return;
        float W = ctx.WindowWidth, H = ctx.WindowHeight;

        var seconds = (float)((_renderStamp - _groundStamp) / (double)Stopwatch.Frequency);
        if (_groundArea != ctx.AreaHash || seconds > 0.5f) _groundPaths.Clear();
        (_groundArea, _groundStamp) = (ctx.AreaHash, _renderStamp);
        seconds = Math.Clamp(seconds, 0f, 0.1f);
        _groundDrawn.Clear();

        if (ctx.ShowPathWorld && ctx.ShowGroundWaypoints)
            foreach (var path in ctx.SelectedPaths)
                DrawGroundPath(dl, ctx, path.TargetId, path.Points, path.LiveGoal, ParseHexColor(path.Color), m, W, H, seconds);
        DrawCampaignPathWorld(dl, ctx, m, W, H, seconds);

        foreach (var id in _groundPaths.Where(p => !_groundDrawn.Contains(p.Value)).Select(p => p.Key).ToList())
            _groundPaths.Remove(id);
    }

    private void DrawGroundPath(
        ImDrawListPtr dl, RenderContext ctx, string id, (int x, int y)[] route, (int x, int y)? goal, NumVec3 color,
        float[] matrix, float width, float height, float seconds)
    {
        if (route.Length == 0) return;
        if (!_groundPaths.TryGetValue(id, out var path)) _groundPaths[id] = path = new GroundPath();
        path.Update(ctx.RawPlayerGrid, route, goal, ctx.Terrain?.Heights, ctx.PlayerWorld.Z, seconds);

        var time = (float)(_renderStamp / (double)Stopwatch.Frequency % 1000.0);
        var strip = new GroundStrip(dl, matrix, width, height, color);
        for (var i = 0; i < path.Count; i++)
        {
            var opacity = path.Opacity(i);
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

    /// <summary>Routes that share a way are drawn once there; the others start where they branch off.</summary>
    private float FreeOfOthers(NumVec2 at)
    {
        var nearest = float.MaxValue;
        foreach (var other in _groundDrawn)
            for (var i = 0; i < other.Count;)
            {
                var distance = NumVec2.Distance(other.Grid(i), at);
                nearest = Math.Min(nearest, distance);
                // A line that is far away here cannot be close again until it has covered that distance.
                i += Math.Max(2, (int)((distance - 6f) / GroundPath.Spacing));
            }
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
