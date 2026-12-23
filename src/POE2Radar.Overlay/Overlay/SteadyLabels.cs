using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>
/// Places labels that belong to something on screen. A label moves exactly with its anchor, by parts of a pixel.
/// Only a jump next to the anchor (labels stacking up, for example) glides. Once everything stands still the label
/// settles on whole pixels, where text is sharpest.
/// </summary>
public sealed class SteadyLabels
{
    private const float Jump = 3f;             // pixels
    private const float GlideSeconds = 0.07f;
    private const float StillAfter = 0.15f;
    private const float SettleSeconds = 0.06f;

    private sealed class State
    {
        public NumVec2 Anchor, Beside, Glide;
        public float Still, Settled;
        public int Frame;
    }

    private readonly Dictionary<string, State> _states = new();
    private int _frame;
    private float _seconds;

    public void BeginFrame(float seconds)
    {
        // Labels that were not drawn last time start fresh when they come back.
        foreach (var (key, state) in _states)
            if (state.Frame != _frame) _states.Remove(key);
        _frame++;
        _seconds = Math.Clamp(seconds, 0f, 0.1f);
    }

    public NumVec2 Place(string key, NumVec2 anchor, NumVec2 wanted)
    {
        var beside = wanted - anchor;
        if (!_states.TryGetValue(key, out var s))
            _states[key] = s = new State { Anchor = anchor, Beside = beside, Still = StillAfter, Settled = 1f };
        else if (s.Frame != _frame)
        {
            var moved = beside - s.Beside;
            if (moved.Length() > Jump) s.Glide -= moved;
            s.Glide *= MathF.Exp(-_seconds / GlideSeconds);
            if (s.Glide.LengthSquared() < 0.01f) s.Glide = NumVec2.Zero;

            var still = NumVec2.DistanceSquared(anchor, s.Anchor) < 0.0004f && s.Glide == NumVec2.Zero;
            s.Still = still ? s.Still + _seconds : 0f;
            var goal = s.Still >= StillAfter ? 1f : 0f;
            s.Settled += (goal - s.Settled) * (1f - MathF.Exp(-_seconds / SettleSeconds));
            if (MathF.Abs(goal - s.Settled) < 0.01f) s.Settled = goal;
            (s.Anchor, s.Beside) = (anchor, beside);
        }
        s.Frame = _frame;

        var exact = wanted + s.Glide;
        return NumVec2.Lerp(exact, new NumVec2(MathF.Round(exact.X), MathF.Round(exact.Y)), s.Settled);
    }
}
