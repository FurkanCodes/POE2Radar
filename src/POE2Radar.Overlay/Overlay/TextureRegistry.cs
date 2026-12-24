using SixLabors.ImageSharp.Processing;

namespace POE2Radar.Overlay;

/// <summary>
/// DX/ImGui-thread texture registry for PNG files used by the overlay. Callers pass absolute paths;
/// the registry uploads each path once through ClickableTransparentOverlay and returns the texture id.
/// </summary>
public sealed class TextureRegistry
{
    private readonly Dictionary<string, TextureHandle> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedPaths = new(StringComparer.OrdinalIgnoreCase);

    public readonly record struct TextureHandle(nint Id, int Width, int Height, string Path);

    /// <param name="maxHeight">Shrinks larger pictures once with a good filter. The graphics card's own shrinking makes small icons grainy.</param>
    public bool TryGet(ClickableTransparentOverlay.Overlay overlay, string absolutePath, out TextureHandle handle, int maxHeight = 0)
    {
        handle = default;
        if (string.IsNullOrWhiteSpace(absolutePath)) return false;

        absolutePath = Path.GetFullPath(absolutePath);
        if (_byPath.TryGetValue(absolutePath, out handle)) return handle.Id != 0;
        if (_failedPaths.Contains(absolutePath)) return false;
        if (!File.Exists(absolutePath)) return false;

        try
        {
            nint id;
            uint width, height;
            if (maxHeight > 0 && SixLabors.ImageSharp.Image.Identify(absolutePath).Height > maxHeight)
            {
                using var image = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(absolutePath);
                image.Mutate(x => x.Resize(0, maxHeight, KnownResamplers.Lanczos3));
                overlay.AddOrGetImagePointer(absolutePath, image, false, out id);
                (width, height) = ((uint)image.Width, (uint)image.Height);
            }
            else overlay.AddOrGetImagePointer(absolutePath, false, out id, out width, out height);
            if (id == 0)
            {
                _failedPaths.Add(absolutePath);
                return false;
            }

            handle = new TextureHandle(id, Convert.ToInt32(width), Convert.ToInt32(height), absolutePath);
            _byPath[absolutePath] = handle;
            return true;
        }
        catch
        {
            // A bad/oversized optional image must never abort the whole ImGui map
            // pass. Remember the failure so we do not hammer the GPU every frame.
            _failedPaths.Add(absolutePath);
            return false;
        }
    }

    public bool TryGetOutputTexture(
        ClickableTransparentOverlay.Overlay overlay,
        string fileName,
        out TextureHandle handle)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Overlay", "Textures", fileName);
        return TryGet(overlay, path, out handle);
    }

    public void Forget(string absolutePath)
    {
        if (string.IsNullOrWhiteSpace(absolutePath)) return;
        absolutePath = Path.GetFullPath(absolutePath);
        _byPath.Remove(absolutePath);
        _failedPaths.Remove(absolutePath);
    }
}
