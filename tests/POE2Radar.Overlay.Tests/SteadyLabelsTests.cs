using System.Numerics;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class SteadyLabelsTests
{
    private const float Frame = 1f / 360f;
    private static readonly Vector2 Beside = new(14, -7);

    private static Vector2 Next(SteadyLabels labels, Vector2 anchor, Vector2 beside)
    {
        labels.BeginFrame(Frame);
        return labels.Place("a", anchor, anchor + beside);
    }

    [Fact]
    public void MovingLabel_FollowsItsAnchorByPartsOfAPixel()
    {
        var labels = new SteadyLabels();
        var anchor = new Vector2(100.3f, 50.7f);
        for (var i = 0; i < 200; i++) Next(labels, anchor += new Vector2(0.35f, 0.2f), Beside);

        for (var i = 0; i < 50; i++)
        {
            anchor += new Vector2(0.35f, 0.2f);
            Assert.InRange(Vector2.Distance(anchor + Beside, Next(labels, anchor, Beside)), 0f, 0.01f);
        }
    }

    [Fact]
    public void StandingStill_SettlesOnWholePixelsWithoutAJump()
    {
        var labels = new SteadyLabels();
        var anchor = new Vector2(100.4f, 50.4f);
        for (var i = 0; i < 100; i++) Next(labels, anchor += new Vector2(0.35f, 0f), Beside);

        var last = Next(labels, anchor, Beside);
        for (var i = 0; i < 400; i++)
        {
            var now = Next(labels, anchor, Beside);
            Assert.InRange(Vector2.Distance(last, now), 0f, 0.1f);
            last = now;
        }
        Assert.Equal(new Vector2(MathF.Round(last.X), MathF.Round(last.Y)), last);
    }

    [Fact]
    public void LabelsStackingUp_GlideWhileTheAnchorIsStillFollowed()
    {
        var labels = new SteadyLabels();
        var anchor = new Vector2(100, 50);
        for (var i = 0; i < 100; i++) Next(labels, anchor, Beside);

        var stacked = Beside + new Vector2(0, 40);
        Assert.InRange(Next(labels, anchor, stacked).Y, 43f, 46f);
        for (var i = 0; i < 300; i++) Next(labels, anchor, stacked);
        Assert.Equal(83f, Next(labels, anchor, stacked).Y);
    }

    [Fact]
    public void LabelThatWasGone_ComesBackInPlace()
    {
        var labels = new SteadyLabels();
        Next(labels, Vector2.Zero, Beside);
        labels.BeginFrame(Frame);

        Assert.Equal(new Vector2(514, 493), Next(labels, new Vector2(500, 500), Beside));
    }
}
