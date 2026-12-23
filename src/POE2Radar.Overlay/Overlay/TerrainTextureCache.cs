using POE2Radar.Overlay.Diagnostics;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;

namespace POE2Radar.Overlay;

/// <summary>
/// Bakes the walkable grid into an area/style-keyed transparent PNG and uploads it once. Rendering then
/// draws the whole terrain with one image quad instead of thousands of per-frame line segments.
/// Ground height is baked in: raising a cell on the map looks the same as sliding it along the grid's
/// diagonal, so each cell is moved by <see cref="HeightShift"/> and the flat quad still lines up with the game.
/// </summary>
public sealed class TerrainTextureCache
{
    // Keep the uncompressed RGBA resource comfortably below the 128 MB D3D11
    // single-resource floor used by low-memory/integrated adapters.
    private const int MaxTextureDimension = 4096;
    private const string CacheFormatVersion = "v4";
    private string _key = "";
    private Task<string?>? _bake;
    private uint _shownArea;
    private TextureRegistry.TextureHandle _shown;

    public enum State { Ready, Baking, Failed }

    /// <summary>Grid cells to slide along both axes so a flat map shows the cell at its real height.</summary>
    internal static int HeightShift(float worldHeight)
        => (int)MathF.Round(worldHeight / (2f * Core.Pathfinding.GridConstants.GridToWorld));

    internal static (int Width, int Height) GetTextureDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return (0, 0);

        var largest = Math.Max(width, height);
        if (largest <= MaxTextureDimension)
            return (width, height);

        var scale = MaxTextureDimension / (double)largest;
        return (
            Math.Max(1, (int)Math.Round(width * scale)),
            Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>Get the area's texture. Baking runs in the background so entering an area never stalls the overlay.</summary>
    public State TryGet(
        ClickableTransparentOverlay.Overlay overlay,
        TextureRegistry registry,
        Poe2Live.TerrainData terrain,
        uint areaHash,
        TerrainSettings style,
        out TextureRegistry.TextureHandle handle)
    {
        handle = default;
        if (terrain.Width <= 1 || terrain.Height <= 1 || terrain.Walkable.Length < terrain.Width * terrain.Height)
            return State.Failed;

        // Let a running bake finish first, so dragging a color slider bakes one image at a time.
        if (_bake is { IsCompleted: false }) return Previous(out handle);

        var key = BuildKey(terrain, areaHash, style);
        if (key != _key || _bake is null)
        {
            _key = key;
            var baked = Bake(Path.Combine(AppContext.BaseDirectory, "cache", "terrain", key + ".png"), terrain, new TerrainSettings
            {
                InteriorColor = style.InteriorColor,
                InteriorOpacity = style.InteriorOpacity,
                EdgeColor = style.EdgeColor,
                EdgeOpacity = style.EdgeOpacity,
                EdgeThickness = style.EdgeThickness,
            });
            _bake = baked;
            if (!baked.IsCompleted) return Previous(out handle);
        }

        if (_bake.Result is not { } path || !registry.TryGet(overlay, path, out handle)) return State.Failed;
        (_shownArea, _shown) = (areaHash, handle);
        return State.Ready;

        // While a new color or thickness is baking, keep showing the old image of the same area.
        State Previous(out TextureRegistry.TextureHandle previous)
        {
            previous = _shown;
            return _shown.Id != 0 && _shownArea == areaHash ? State.Ready : State.Baking;
        }
    }

    private static Task<string?> Bake(string path, Poe2Live.TerrainData terrain, TerrainSettings style)
        => File.Exists(path)
            ? Task.FromResult<string?>(path)
            : Task.Run<string?>(() =>
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var temporary = path + ".tmp";
                    using (var image = BuildImage(terrain, style))
                        image.Save(temporary, new PngEncoder { CompressionLevel = PngCompressionLevel.BestSpeed });
                    File.Move(temporary, path, overwrite: true);
                    return path;
                }
                catch (Exception ex)
                {
                    CrashLog.Write("Terrain texture could not be saved", ex);
                    return null;
                }
            });

    private static string BuildKey(Poe2Live.TerrainData terrain, uint areaHash, TerrainSettings style)
        => $"terrain_{CacheFormatVersion}_{areaHash:X8}_{terrain.Width}x{terrain.Height}{(terrain.Heights is null ? "_flat" : "")}_{StyleHash(style):X8}";

    private static uint StyleHash(TerrainSettings style)
    {
        unchecked
        {
            var h = 2166136261u;
            AddString(style.InteriorColor);
            AddString(style.EdgeColor);
            AddInt(BitConverter.SingleToInt32Bits(style.InteriorOpacity));
            AddInt(BitConverter.SingleToInt32Bits(style.EdgeOpacity));
            AddInt(BitConverter.SingleToInt32Bits(style.EdgeThickness));
            return h;

            void AddString(string? s)
            {
                foreach (var ch in s ?? "")
                {
                    h ^= ch;
                    h *= 16777619u;
                }
            }

            void AddInt(int v)
            {
                h ^= (byte)v; h *= 16777619u;
                h ^= (byte)(v >> 8); h *= 16777619u;
                h ^= (byte)(v >> 16); h *= 16777619u;
                h ^= (byte)(v >> 24); h *= 16777619u;
            }
        }
    }

    internal static Image<Rgba32> BuildImage(Poe2Live.TerrainData terrain, TerrainSettings style)
    {
        var interior = Parse(style.InteriorColor, style.InteriorOpacity);
        var edge = Parse(style.EdgeColor, style.EdgeOpacity);
        var (sourceWidth, sourceHeight) = (terrain.Width, terrain.Height);
        var (width, height) = GetTextureDimensions(sourceWidth, sourceHeight);
        var cells = terrain.Walkable;
        var brush = Brush(Math.Clamp(style.EdgeThickness, TerrainSettings.MinEdgeThickness, TerrainSettings.MaxEdgeThickness));

        // Edge strength per pixel (0–255), kept apart from the fill so soft line borders blend over it.
        var line = new byte[width * height];
        var fill = interior.A != 0 ? new bool[width * height] : null;
        for (var y = 1; y < sourceHeight - 1; y++)
        {
            var row = y * sourceWidth;
            for (var x = 1; x < sourceWidth - 1; x++)
            {
                var i = row + x;
                if (cells[i] == 0) continue;
                var isEdge = cells[i - 1] == 0 || cells[i + 1] == 0
                    || cells[i - sourceWidth] == 0 || cells[i + sourceWidth] == 0;
                if (!isEdge && fill is null) continue;

                var shift = terrain.Heights is { } heights ? HeightShift(heights.At(x, y)) : 0;
                var px = (int)((long)(x - shift) * width / sourceWidth);
                var py = (int)((long)(y - shift) * height / sourceHeight);
                if (fill is not null && px >= 0 && py >= 0 && px < width && py < height)
                    fill[py * width + px] = true;
                if (!isEdge) continue;
                foreach (var (dx, dy, strength) in brush)
                {
                    var (bx, by) = (px + dx, py + dy);
                    if (bx < 0 || by < 0 || bx >= width || by >= height) continue;
                    ref var pixel = ref line[by * width + bx];
                    if (strength > pixel) pixel = strength;
                }
            }
        }

        var image = new Image<Rgba32>(width, height);
        image.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < height; y++)
            {
                var row = rows.GetRowSpan(y);
                for (var x = 0; x < width; x++)
                {
                    var i = y * width + x;
                    // Unlit pixels keep the line color with zero alpha, so scaling never adds a dark halo.
                    row[x] = Over(edge, line[i], fill is not null && fill[i] ? interior : edge with { A = 0 });
                }
            }
        });
        return image;
    }

    /// <summary>Round pen for the outline: solid in the middle, fading over the last cell.</summary>
    private static (int Dx, int Dy, byte Strength)[] Brush(float thickness)
    {
        var radius = thickness / 2f;
        var reach = (int)MathF.Ceiling(radius);
        var brush = new List<(int, int, byte)>();
        for (var y = -reach; y <= reach; y++)
        for (var x = -reach; x <= reach; x++)
        {
            var strength = Math.Clamp(radius + 0.5f - MathF.Sqrt(x * x + y * y), 0f, 1f);
            if (strength > 0f) brush.Add((x, y, (byte)MathF.Round(strength * 255f)));
        }
        return brush.ToArray();
    }

    private static Rgba32 Over(Rgba32 top, byte strength, Rgba32 below)
    {
        var a = top.A / 255f * (strength / 255f);
        var b = below.A / 255f * (1f - a);
        var alpha = a + b;
        if (alpha <= 0f) return below with { A = 0 };
        byte Mix(byte x, byte y) => (byte)MathF.Round((x * a + y * b) / alpha);
        return new Rgba32(Mix(top.R, below.R), Mix(top.G, below.G), Mix(top.B, below.B), (byte)MathF.Round(alpha * 255f));
    }

    private static Rgba32 Parse(string? hex, float opacity)
    {
        opacity = Math.Clamp(opacity, 0f, 1f);
        if (string.IsNullOrWhiteSpace(hex)) return new Rgba32(255, 255, 255, (byte)MathF.Round(opacity * 255f));
        hex = hex.Trim();
        if (hex.StartsWith("#", StringComparison.Ordinal)) hex = hex[1..];
        if (hex.Length != 6 || !uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
            rgb = 0xFFFFFF;

        return new Rgba32(
            (byte)((rgb >> 16) & 0xFF),
            (byte)((rgb >> 8) & 0xFF),
            (byte)(rgb & 0xFF),
            (byte)MathF.Round(opacity * 255f));
    }
}
