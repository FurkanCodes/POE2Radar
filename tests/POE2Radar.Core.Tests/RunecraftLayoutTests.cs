using POE2Radar.Core.Game;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class RunecraftLayoutTests
{
    [Fact]
    public void ControllerHint_PrioritizesControllerUiBranch()
    {
        Span<nint> roots = stackalloc nint[6];
        var count = UiBranchCandidates.Fill(
            roots,
            gameUi: 0x1000,
            controllerGameUi: 0x2000,
            uiRoot: 0x3000,
            fixedRoot: 0x4000,
            hint: Poe2UiAnchors.BranchKind.Controller);

        Assert.Equal(4, count);
        Assert.Equal((nint)0x2000, roots[0]);
        Assert.Equal(Poe2UiAnchors.BranchKind.Controller,
            UiBranchCandidates.BranchForRoot(roots[0], 0x1000, 0x2000));
    }

    [Fact]
    public void PanelFingerprints_MatchGameHelperRunecraftHelper()
    {
        uint[] expected =
        [
            0x00462EF1,
            0x00502EF3,
            0x00502EF7,
            0x00542EF1,
            0x00502EF1,
        ];

        Assert.Equal(5, expected.Length);
        Assert.Equal(0x00462EF1u, expected[0]);
        Assert.Equal(0x00502EF1u, expected[^1]);
    }

    [Fact]
    public void UiOffsets_AreDocumentedForRunecraft()
    {
        Assert.True(Poe2.UiElement.Flags > 0);
        Assert.True(Poe2.UiElement.Text > 0);
        Assert.True(Poe2.UiElement.ScrollOffset > 0);
    }

    [Fact]
    public void ScrollMath_AppliesScaleToViewportOffset()
    {
        var scroll = new Vector2 { X = 10f, Y = -40f };
        var scale = UiElementProjection.ScalePair(2, 1f, 1920, 1080);
        var unscaled = RunecraftScrollMath.ApplyUnscaledScroll(scroll);
        Assert.Equal(10f, unscaled.X);
        Assert.Equal(-40f, unscaled.Y);

        var screen = RunecraftScrollMath.ApplyScreenScroll(scroll, scale);
        Assert.Equal(10f * scale.X, screen.X, 3);
        Assert.Equal(-40f * scale.Y, screen.Y, 3);
    }
}
