namespace POE2Radar.Core.Game;

/// <summary>
/// Finds where an item tile is really shown on screen. The tile's own position is not enough:
/// <list type="bullet">
/// <item>In the special stash tabs (currency, essence, runes, gems) every tile sits alone in a slot
/// frame, and its own position carries one slot width for every item before it. The frame is right.</item>
/// <item>A scrolling tab keeps its scroll position on the visible area, not on the tiles, and tiles
/// scrolled out of that area still count as visible.</item>
/// </list>
/// </summary>
internal static class ItemSlotGeometry
{
    /// <summary>A frame holds one tile, so it is about the size of the tile.</summary>
    private const float MaxFrameToTile = 1.6f;
    private const float MinFrameToTile = 0.9f;

    /// <summary>Content this much taller than the element around it is scrolled, not just a border.</summary>
    private const float MinScrolledContent = 1.05f;

    internal delegate bool TryReadScroll(nint address, out UiElementProjection.Point scroll);

    /// <summary>What the elements around a tile do to it: how far it is scrolled, and the part of the screen it can show in.</summary>
    internal readonly record struct Surroundings(float ShiftX, float ShiftY, float Top, float Bottom)
    {
        public static readonly Surroundings None = new(0f, 0f, float.NegativeInfinity, float.PositiveInfinity);
    }

    /// <summary>Caches for one scan. The elements move, so never keep them longer.</summary>
    internal sealed class Scan
    {
        public readonly Dictionary<nint, UiElementProjection.Element> Elements = new(512);
        public readonly Dictionary<nint, UiElementProjection.Point> Parents = new(256);
        public readonly Dictionary<nint, Surroundings> Surroundings = new(256);
    }

    /// <summary>False when the tile has no usable size or is scrolled out of view.</summary>
    internal static bool TryGetRect(
        nint tile,
        UiElementProjection.TryReadElement read,
        TryReadScroll readScroll,
        float windowWidth,
        float windowHeight,
        Scan scan,
        out UiElementProjection.Rect rect)
    {
        if (!Project(tile, out rect) || !scan.Elements.TryGetValue(tile, out var element)) return false;

        if (element.Parent != 0 && element.Parent != tile
            && Project(element.Parent, out var parent) && IsFrameOfMisplacedTile(parent, rect))
            rect = parent;

        var around = GetSurroundings(element.Parent, 0);
        rect = new UiElementProjection.Rect(rect.X + around.ShiftX, rect.Y + around.ShiftY, rect.W, rect.H);
        var center = rect.Y + rect.H * 0.5f;
        return center >= around.Top && center <= around.Bottom;

        bool Project(nint address, out UiElementProjection.Rect projected)
            => UiElementProjection.TryGetRect(
                address, read, windowWidth, windowHeight, scan.Elements, scan.Parents, out projected);

        bool Read(nint address, out UiElementProjection.Element found)
        {
            if (scan.Elements.TryGetValue(address, out found)) return true;
            if (address == 0 || !read(address, out found)) return false;
            scan.Elements[address] = found;
            return true;
        }

        // For the children of `address`. Its own scroll moves them; the ones further out move everything.
        Surroundings GetSurroundings(nint address, int depth)
        {
            if (address == 0 || depth > 64) return Surroundings.None;
            if (scan.Surroundings.TryGetValue(address, out var known)) return known;
            if (!Read(address, out var self)) return Surroundings.None;

            var outer = self.Parent == address ? Surroundings.None : GetSurroundings(self.Parent, depth + 1);
            if (self.Parent != 0 && self.Parent != address && Read(self.Parent, out var viewport)
                && IsScrolledInside(self, viewport)
                && Project(self.Parent, out var view))
            {
                var scale = UiElementProjection.ScalePair(
                    viewport.ScaleIndex, viewport.LocalScaleMultiplier, windowWidth, windowHeight);
                var scroll = readScroll(self.Parent, out var value) && float.IsFinite(value.X) && float.IsFinite(value.Y)
                    ? value
                    : default;
                outer = new Surroundings(
                    outer.ShiftX + scroll.X * scale.X,
                    outer.ShiftY + scroll.Y * scale.Y,
                    MathF.Max(outer.Top, view.Y + outer.ShiftY),
                    MathF.Min(outer.Bottom, view.Y + view.H + outer.ShiftY));
            }

            scan.Surroundings[address] = outer;
            return outer;
        }
    }

    /// <summary>A parent of the tile's size that does not contain the tile: the slot the tile belongs in.</summary>
    internal static bool IsFrameOfMisplacedTile(UiElementProjection.Rect parent, UiElementProjection.Rect tile)
    {
        if (!About(parent.W, tile.W) || !About(parent.H, tile.H)) return false;
        var center = tile.Center;
        return center.X < parent.X || center.X > parent.X + parent.W
            || center.Y < parent.Y || center.Y > parent.Y + parent.H;

        static bool About(float frame, float size) => frame >= size * MinFrameToTile && frame <= size * MaxFrameToTile;
    }

    /// <summary>
    /// Item slots are sized by the height of the window: one cell is about 5 % of it, a two-handed
    /// weapon is four cells tall.
    /// </summary>
    internal static bool LooksLikeSlot(UiElementProjection.Rect rect, float windowWidth, float windowHeight)
    {
        if (rect.X < -5f || rect.Y < -5f || rect.X > windowWidth + 5f || rect.Y > windowHeight + 5f)
            return false;
        var max = MathF.Max(260f, windowHeight * 0.24f);
        if (rect.W < 18f || rect.H < 18f || rect.W > max || rect.H > max)
            return false;
        var ratio = rect.W / rect.H;
        return ratio is > 0.22f and < 4.5f;
    }

    private static bool IsScrolledInside(UiElementProjection.Element content, UiElementProjection.Element viewport)
        => viewport.SizeH > 100f && content.SizeH > viewport.SizeH * MinScrolledContent;
}
