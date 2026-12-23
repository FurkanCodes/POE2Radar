using POE2Radar.Core.Game;
using Xunit;
using Element = POE2Radar.Core.Game.UiElementProjection.Element;
using Point = POE2Radar.Core.Game.UiElementProjection.Point;
using Rect = POE2Radar.Core.Game.UiElementProjection.Rect;

namespace POE2Radar.Core.Tests;

public sealed class ItemSlotGeometryTests
{
    // 2560x1600 makes every UI scale 1, so the numbers are the ones from the game's memory.
    private const float W = 2560, H = 1600;

    private static Element At(nint self, nint parent, float x, float y, float w, float h)
        => new(self, parent, 1u << Poe2.UiElement.FlagVisibleBit, x, y, 0, 0, 1f, 2, w, h);

    private static bool TryRect(nint tile, Element[] elements, out Rect rect, float scroll = 0, nint scrolled = 0)
        => ItemSlotGeometry.TryGetRect(
            tile,
            (nint a, out Element e) => { e = elements.FirstOrDefault(x => x.Self == a); return e.Self != 0; },
            (nint a, out Point p) => { p = a == scrolled ? new Point(0, scroll) : default; return true; },
            W, H, new ItemSlotGeometry.Scan(), out rect);

    [Fact]
    public void SpecialTab_UsesTheSlotFrame()
    {
        // Greater Regal Orb in the currency tab: 47 slot widths away from its slot.
        Assert.True(TryRect(3, [At(1, 0, 25, 230, 936, 936), At(2, 1, 209, 240, 78, 78), At(3, 2, 3666, 0, 78, 78)], out var rect));
        Assert.Equal(new Rect(234, 470, 78, 78), rect);
    }

    [Fact]
    public void NormalTab_KeepsTheTilePosition()
    {
        Assert.True(TryRect(2, [At(1, 0, 25, 230, 864, 864), At(2, 1, 72, 360, 72, 72)], out var rect));
        Assert.Equal(new Rect(97, 590, 72, 72), rect);
    }

    [Fact]
    public void ScrolledTab_MovesTilesAndHidesTheOnesOutOfView()
    {
        // The gem tab: 2829 of content in an area of 826, scrolled down by 2000.
        Element[] tab = [At(1, 0, 50, 280, 892, 826), At(2, 1, 0, -8, 849, 2829), At(3, 2, 71, 2400, 71, 71), At(4, 2, 71, 100, 71, 71)];

        Assert.True(TryRect(3, tab, out var low, -2000, 1));
        Assert.Equal(new Rect(121, 672, 71, 71), low);
        Assert.False(TryRect(4, tab, out _, -2000, 1));

        Assert.False(TryRect(3, tab, out _));
        Assert.True(TryRect(4, tab, out var high));
        Assert.Equal(372, high.Y);
    }

    [Theory]
    [InlineData(1440, 140, 281, true)]  // two-handed sword at 3440x1440
    [InlineData(2160, 210, 421, true)]  // the same at 4K
    [InlineData(1080, 53, 53, true)]
    [InlineData(1440, 70, 400, false)]
    [InlineData(1440, 10, 10, false)]
    public void SlotSize_FollowsTheWindow(float windowHeight, float w, float h, bool expected)
        => Assert.Equal(expected, ItemSlotGeometry.LooksLikeSlot(new Rect(100, 100, w, h), 3440, windowHeight));
}
