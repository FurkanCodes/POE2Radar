using System.Diagnostics;
using ImGuiNET;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Native;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>
/// Keeps everything that is tied to the game world in step with the game: camera and player are read right before
/// each frame, and while they move the overlay draws once per screen refresh.
/// </summary>
public sealed partial class ImGuiRadarOverlay
{
    private const int GroundPathFps = 144;    // standing still: only the light on the ground path moves
    private const int NormalFps = 60;
    private const float MovingFor = 0.4f;     // seconds after the last movement
    private const float SameArea = 100f;      // cells; further away the reads belong to another area

    /// <summary>Reads camera and player now. The values in <see cref="RenderContext"/> are up to 60 ms old.</summary>
    public Func<Poe2Live.LiveView?>? ReadView { get; set; }

    /// <summary>Reads where a monster or player is now. The world is only read a few times a second, which looks like jumps.</summary>
    public Func<nint, nint, Poe2Live.LivePosition?>? ReadPosition { get; set; }

    /// <summary>Reads how much health a monster has now.</summary>
    public Func<nint, nint, Poe2Live.LiveHealth?>? ReadHealth { get; set; }

    private readonly SteadyLabels _labels = new();
    private float[] _lastCamera = [];
    private NumVec2 _lastPlayer;
    private long _movedStamp;
    private long _frameStamp;
    private NumVec2 _mapMoved;   // how far the large map moved since the context was built

    private bool Moving => Stopwatch.GetElapsedTime(_movedStamp, _renderStamp).TotalSeconds < MovingFor;

    private RenderContext? WithFreshView(RenderContext? ctx)
    {
        _labels.BeginFrame((float)((_renderStamp - _frameStamp) / (double)Stopwatch.Frequency));
        _frameStamp = _renderStamp;
        _mapMoved = NumVec2.Zero;
        if (ctx is not { InGame: true, Active: true, AtlasOpen: false } || ReadView?.Invoke() is not { } now
            || NumVec2.Distance(now.Grid, ctx.RawPlayerGrid) is not < SameArea) return ctx;

        if (now.Grid != _lastPlayer || !now.Camera.AsSpan().SequenceEqual(_lastCamera)) _movedStamp = _renderStamp;
        (_lastPlayer, _lastCamera) = (now.Grid, now.Camera);

        var map = ctx.MapFrame;
        _mapMoved = Project(NumVec2.Zero, now.Grid, map.Center, map.Scale, -now.TerrainHeight)
            - Project(NumVec2.Zero, ctx.RawPlayerGrid, map.Center, map.Scale, -map.PlayerTerrainHeight);
        var world = new System.Numerics.Vector3(now.World.X, now.World.Y, now.World.Z);
        return ctx with
        {
            CameraMatrix = ctx.CameraMatrix is null ? null : now.Camera,
            PlayerGrid = now.Grid,
            RawPlayerGrid = now.Grid,
            PlayerWorld = world,
            RawPlayerWorld = world,
            MapFrame = map with { PlayerTerrainHeight = now.TerrainHeight },
            MiniMapFrame = ctx.MiniMapFrame with { PlayerTerrainHeight = now.TerrainHeight },
        };
    }

    private (NumVec2 Grid, float TerrainHeight) PositionNow(in MapEntityRenderItem e)
        => LiveNow(e.Entity, e.Render, e.Grid) is { } now ? (now.Grid, now.TerrainHeight) : (e.Grid, e.TerrainHeight);

    private System.Numerics.Vector3 WorldNow(nint entity, nint render, System.Numerics.Vector3 known)
        => LiveNow(entity, render, new NumVec2(known.X, known.Y) / Poe2.WorldToGridRatio) is { } now
            ? new(now.World.X, now.World.Y, now.World.Z) : known;

    private const float BarAboveHead = 11f;

    /// <summary>Just above the head of a monster, in the world.</summary>
    private System.Numerics.Vector3 BarPlace(in HpBarTarget t)
        => LiveNow(t.Entity, t.Render, new NumVec2(t.World.X, t.World.Y) / Poe2.WorldToGridRatio) is { } now
            ? new(now.World.X, now.World.Y, now.Head - BarAboveHead) : new(t.World.X, t.World.Y, t.World.Z - BarAboveHead);

    /// <summary>The bar with the health of this frame, or null once the monster is dead.</summary>
    private HpBarTarget? HealthNow(HpBarTarget t, HpBarSettings settings)
    {
        if (t.Life == 0 || ReadHealth?.Invoke(t.Entity, t.Life) is not { } now) return t;
        if (now.Health <= 0) return null;
        return t with
        {
            Frac = Math.Clamp((float)now.Health / now.MaxHealth, 0f, 1f),
            Left = now.Health + now.Shield,
            EsFrac = now.MaxShield > 0 ? Math.Clamp((float)now.Shield / now.MaxShield, 0f, 1f) : 0f,
            CanCull = settings.CanCull(t.Rarity, now.Health + now.Shield, now.MaxHealth + now.MaxShield),
        };
    }

    private Poe2Live.LivePosition? LiveNow(nint entity, nint render, NumVec2 known)
    {
        if (render == 0 || ReadPosition?.Invoke(entity, render) is not { } now) return null;
        var moved = NumVec2.Distance(now.Grid, known);
        if (moved is not < SameArea) return null;
        if (moved > 0.3f) _movedStamp = _renderStamp;   // it walks: draw as many frames as the screen shows
        return now;
    }

    /// <summary>
    /// As many frames as the screen shows while the game view moves; fewer when nothing would change. VSync only counts while
    /// nothing moves: waiting for the screen puts the overlay behind the game's own frames (measured while running: 40 to 150 fps, never steady).
    /// </summary>
    private void PaceFrames(bool drawing, bool groundPaths)
    {
        VSync = _settings.OverlayVSync && !(drawing && Moving);
        if (window is not null && Stopwatch.GetElapsedTime(_refreshStamp, _renderStamp).TotalSeconds > 5)
        {
            _refreshRate = RefreshRate.Of(window.Handle);
            _refreshStamp = _renderStamp;
        }
        FPSLimit = drawing && Moving ? Math.Max(_refreshRate, NormalFps) : groundPaths ? GroundPathFps : NormalFps;
    }

    private int _refreshRate = NormalFps;
    private long _refreshStamp;

    /// <summary>ImGui cuts text positions to whole pixels, which makes slow movement stutter. This keeps the rest.</summary>
    private static void AddTextExact(ImDrawListPtr dl, ImFontPtr font, float size, NumVec2 at, uint color, string text)
    {
        var whole = new NumVec2(MathF.Floor(at.X), MathF.Floor(at.Y));
        var rest = at - whole;
        var first = dl.VtxBuffer.Size;
        dl.AddText(font, size, whole, color, text);
        if (rest.LengthSquared() < 1e-4f) return;
        for (var i = first; i < dl.VtxBuffer.Size; i++) dl.VtxBuffer[i].pos += rest;
    }
}
