using POE2Radar.Overlay.Diagnostics;
using System.Numerics;
using POE2Radar.Overlay.Config;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace POE2Radar.Overlay;

/// <summary>
/// GPU texture atlas for radar icons. Loads the GameHelper2 icons.png sprite sheet and uploads
/// it to the GPU. Icon names map to cells through <see cref="SpriteCatalog"/>.
/// Renderer draws icons with AddImage() + UV coordinates instead of per-frame primitive shapes.
/// <para>Thread model: <see cref="EnsureInitialized"/> must be called from the DX11/ImGui render thread.
/// <see cref="TryGet"/> is lock-free and safe from any thread once initialized.</para>
/// </summary>
public static class IconAtlas
{
    public const int IconSize = 64;
    private const string IconsFileName = "icons.png";

    private static volatile bool _initialized;
    private static nint _atlasTextureId;
    private static nint _tintTextureId;
    private static int _atlasWidth, _atlasHeight;
    private static readonly Dictionary<string, IconTexture> _map = new(StringComparer.OrdinalIgnoreCase);

    public readonly record struct IconTexture(nint TextureId, Vector2 UV0, Vector2 UV1);

    public static bool IsInitialized => _initialized;

    /// <summary>Upload sprite sheet to GPU. Must be called from DX11/ImGui thread. Idempotent.</summary>
    public static void EnsureInitialized(ClickableTransparentOverlay.Overlay overlay)
    {
        if (_initialized) return;

        var iconsPath = Path.Combine(AppContext.BaseDirectory, "Overlay", IconsFileName);
        if (!File.Exists(iconsPath))
        {
            Console.Error.WriteLine($"IconAtlas: {IconsFileName} not found at {iconsPath}");
            return;
        }

        var info = SixLabors.ImageSharp.Image.Identify(iconsPath);
        _atlasWidth = info.Width;
        _atlasHeight = info.Height;

        overlay.AddOrGetImagePointer(iconsPath, false, out _atlasTextureId, out var texW, out var texH);
        _tintTextureId = LoadTintSheet(overlay, iconsPath);

        foreach (var (name, cell) in SpriteCatalog.ShapeSpritesMap)
        {
            var (col, row) = (cell.Col, cell.Row);
            var uv0 = new Vector2(
                (float)(col * IconSize) / texW,
                (float)(row * IconSize) / texH);
            var uv1 = new Vector2(
                (float)((col + 1) * IconSize) / texW,
                (float)((row + 1) * IconSize) / texH);

            _map[name] = new IconTexture(_atlasTextureId, uv0, uv1);
        }

        _initialized = true;
        Console.WriteLine($"IconAtlas: Loaded {_map.Count} icons from {IconsFileName} ({texW}x{texH})");
    }

    /// <summary>
    /// Texture to draw a color with. White shows the icon's own art; any other color uses a grey copy of the
    /// sheet, because tinting art that already has a color only makes it darker.
    /// </summary>
    public static nint TextureFor(in IconTexture icon, uint packedColor)
        => (packedColor & 0x00FFFFFFu) == 0x00FFFFFFu || _tintTextureId == 0 ? icon.TextureId : _tintTextureId;

    private static nint LoadTintSheet(ClickableTransparentOverlay.Overlay overlay, string iconsPath)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "cache", $"icons-grey-v1-{new FileInfo(iconsPath).Length:X}.png");
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var sheet = SixLabors.ImageSharp.Image.Load<Rgba32>(iconsPath);
                ToGreyscale(sheet);
                sheet.SaveAsPng(path + ".tmp");
                File.Move(path + ".tmp", path, overwrite: true);
            }
            overlay.AddOrGetImagePointer(path, false, out var id, out _, out _);
            return id;
        }
        catch (Exception ex)
        {
            CrashLog.Write("Recolorable icons could not be prepared; icon colors will look darker", ex);
            return 0;
        }
    }

    /// <summary>Turn every icon grey and stretch its brightest part to white, so a tint shows at full strength.</summary>
    internal static void ToGreyscale(Image<Rgba32> sheet)
    {
        for (var top = 0; top < sheet.Height; top += IconSize)
        for (var left = 0; left < sheet.Width; left += IconSize)
        {
            var (right, bottom) = (Math.Min(left + IconSize, sheet.Width), Math.Min(top + IconSize, sheet.Height));
            var brightest = 1;
            for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
                if (sheet[x, y] is { A: > 127 } p) brightest = Math.Max(brightest, Math.Max(p.R, Math.Max(p.G, p.B)));
            for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
            {
                var p = sheet[x, y];
                var grey = (byte)Math.Min(255, Math.Max(p.R, Math.Max(p.G, p.B)) * 255 / brightest);
                sheet[x, y] = new Rgba32(grey, grey, grey, p.A);
            }
        }
    }

    /// <summary>Resolve sprite ref or shape name to a GPU texture. Always prefers icons.png cells.</summary>
    public static bool TryResolve(SpriteIconRef? sprite, string? shape, out IconTexture tex)
    {
        if (TryGet(sprite, out tex)) return true;
        if (TryGet(shape, out tex)) return true;
        return TryGet(SpriteCatalog.NormalMonster(), out tex);
    }

    /// <summary>Look up icon's GPU texture + UV rect. Returns false if unknown or not initialized.</summary>
    public static bool TryGet(string? iconName, out IconTexture tex)
    {
        tex = default;
        if (!_initialized || string.IsNullOrEmpty(iconName)) return false;
        return _map.TryGetValue(iconName, out tex);
    }

    /// <summary>Compute a UV rect for any sprite-sheet cell in icons.png.</summary>
    public static bool TryGet(SpriteIconRef? icon, out IconTexture tex)
    {
        tex = default;
        if (!_initialized || icon is null) return false;
        if (!string.Equals(icon.Sheet, IconsFileName, StringComparison.OrdinalIgnoreCase)) return false;

        var cell = icon.CellSize > 0 ? icon.CellSize : IconSize;
        var x0 = icon.Col * cell;
        var y0 = icon.Row * cell;
        var x1 = x0 + cell;
        var y1 = y0 + cell;
        if (x0 < 0 || y0 < 0 || x1 > _atlasWidth || y1 > _atlasHeight) return false;

        tex = new IconTexture(
            _atlasTextureId,
            new Vector2((float)x0 / _atlasWidth, (float)y0 / _atlasHeight),
            new Vector2((float)x1 / _atlasWidth, (float)y1 / _atlasHeight));
        return true;
    }

    public static IReadOnlyCollection<string> Names => _map.Keys;

    public static int AtlasWidth => _atlasWidth;
    public static int AtlasHeight => _atlasHeight;
    public static int ColCount => _atlasWidth > 0 ? _atlasWidth / IconSize : 0;
    public static int RowCount => _atlasHeight > 0 ? _atlasHeight / IconSize : 0;
    public static nint AtlasTextureId => _atlasTextureId;
}
