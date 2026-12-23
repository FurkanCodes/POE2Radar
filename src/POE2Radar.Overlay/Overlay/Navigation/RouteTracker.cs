using NumVec2 = System.Numerics.Vector2;
using POE2Radar.Core.Pathfinding;

namespace POE2Radar.Overlay.Navigation;

/// <summary>
/// Per-target route maintenance for the draw-only navigation overlay. ONE per selected target id.
///
/// <para>Splits navigation work into two halves: a cheap per-tick <see cref="Maintain"/> that advances a
/// cursor along the current waypoints, and <see cref="ShouldReplan"/>, which asks for a new route as soon as
/// the player or the target has moved. Planning runs on the <see cref="BackgroundReplanner"/> worker. Owned by
/// the tick thread — single-threaded, no locking.</para>
/// </summary>
public sealed class RouteTracker
{
    // ── Trigger thresholds (grid cells / seconds). ──
    private const double RetrySec          = 1.0; // wait before trying again when no route was found
    private const double StaleSec          = 2.0; // refresh while standing still, e.g. after a door appears
    private const float  PlayerMovedCells  = 2f;  // a new line costs well under a millisecond, so follow closely
    private const float  GoalMovedCells    = 2f;  // moving targets
    private const int    ForwardWindow     = 12;  // # of waypoints ahead we scan for the cursor

    /// <summary>Current smoothed waypoints (full path; <see cref="_cursor"/> marks how far we've walked).</summary>
    private List<(int x, int y)> _waypoints = new();
    private int _cursor;
    private DateTime _lastReplanUtc = DateTime.MinValue;
    private NumVec2 _lastGoal = new(float.MinValue, float.MinValue);

    private NumVec2 _plannedFrom = new(float.MinValue, float.MinValue);

    /// <summary>True while a background replan for this target is enqueued/running (set by the owner).</summary>
    public bool ReplanInFlight { get; set; }

    public RoutePlanStatus Status { get; private set; } = RoutePlanStatus.Unplanned;
    public string FailureReason { get; private set; } = "";
    public (int x, int y)? ResolvedGoal { get; private set; }
    public double LastPlanMilliseconds { get; private set; }

    /// <summary>Waypoints from the cursor onward — what the renderer draws for this target.</summary>
    public IReadOnlyList<(int x, int y)> CurrentPoints
    {
        get
        {
            if (_waypoints.Count == 0) return Array.Empty<(int x, int y)>();
            if (_cursor <= 0) return _waypoints.ToArray();
            return _waypoints.GetRange(_cursor, _waypoints.Count - _cursor);
        }
    }

    /// <summary>
    /// CHEAP per-tick maintenance: project the player onto the path and advance the cursor past
    /// waypoints already walked, scanning only a small forward window.
    /// </summary>
    public void Maintain(NumVec2 playerGrid)
    {
        if (_waypoints.Count == 0) return;

        // Find the nearest forward segment within the window and snap the cursor to its far end so
        // CurrentPoints starts near the player. We only ever move the cursor forward.
        var bestDist = float.MaxValue;
        var bestEnd = _cursor;
        var last = Math.Min(_waypoints.Count - 1, _cursor + ForwardWindow);
        for (var i = _cursor; i < last; i++)
        {
            var a = ToVec(_waypoints[i]);
            var b = ToVec(_waypoints[i + 1]);
            var d = PointSegmentDistance(playerGrid, a, b);
            if (d < bestDist) { bestDist = d; bestEnd = i; }
        }

        // Snap onto the chosen segment's start; if the player is essentially at/after the segment's
        // far endpoint, consume it too. Cursor only advances.
        if (bestEnd > _cursor) _cursor = bestEnd;
    }

    /// <summary>Is a new route worth asking for: none yet, the player or the target moved, or it is old.</summary>
    public bool ShouldReplan(NumVec2 playerGrid, NumVec2 currentGoalGrid)
    {
        var age = (DateTime.UtcNow - _lastReplanUtc).TotalSeconds;
        if (Status is RoutePlanStatus.Unplanned or RoutePlanStatus.WaitingForTerrain) return true;
        if (_waypoints.Count == 0 || Status != RoutePlanStatus.Planned) return age >= RetrySec;
        return age >= StaleSec
               || NumVec2.Distance(currentGoalGrid, _lastGoal) > GoalMovedCells
               || NumVec2.Distance(playerGrid, _plannedFrom) > PlayerMovedCells;
    }

    /// <summary>Swap in a freshly-planned path: reset the cursor, stamp the replan time + goal, clear in-flight.</summary>
    public void ApplyResult(IReadOnlyList<(int x, int y)> waypoints, NumVec2 goal)
        => ApplyResult(
            waypoints.Count > 0 ? RoutePlanStatus.Planned : RoutePlanStatus.NoPath,
            waypoints,
            goal,
            waypoints.Count > 0 ? ((int)MathF.Round(goal.X), (int)MathF.Round(goal.Y)) : null,
            waypoints.Count > 0 ? "" : "no path",
            0,
            waypoints.Count > 0 ? ToVec(waypoints[0]) : goal);

    public void ApplyResult(BackgroundReplanner.Result result, NumVec2 playerGrid)
        => ApplyResult(
            result.Status,
            result.Waypoints,
            new NumVec2(result.Goal.x, result.Goal.y),
            result.ResolvedGoal,
            result.FailureReason,
            result.PlanMilliseconds,
            new NumVec2(result.StartCell.x, result.StartCell.y));

    private void ApplyResult(
        RoutePlanStatus status,
        IReadOnlyList<(int x, int y)> waypoints,
        NumVec2 goal,
        (int x, int y)? resolvedGoal,
        string failureReason,
        double planMilliseconds,
        NumVec2 plannedFrom)
    {
        _waypoints = status == RoutePlanStatus.Planned
            ? new List<(int x, int y)>(waypoints)
            : new List<(int x, int y)>();
        _cursor = 0;
        _lastReplanUtc = DateTime.UtcNow;
        _lastGoal = goal;
        _plannedFrom = plannedFrom;
        Status = status;
        FailureReason = failureReason ?? "";
        ResolvedGoal = resolvedGoal;
        LastPlanMilliseconds = planMilliseconds;
        ReplanInFlight = false;
    }

    /// <summary>
    /// A new route is on its way. The current one stays valid and visible until it arrives.
    /// </summary>
    public void MarkReplanRequested()
    {
        ReplanInFlight = true;
        _lastReplanUtc = DateTime.UtcNow;
        if (_waypoints.Count > 0 && Status == RoutePlanStatus.Planned) return;
        Status = RoutePlanStatus.Planning;
        FailureReason = "";
    }

    /// <summary>The answer belonged to another area: ask again.</summary>
    public void DiscardReplan()
    {
        ReplanInFlight = false;
        ClearRoute(RoutePlanStatus.Unplanned, "");
    }

    public void MarkWaitingForTerrain()
    {
        ClearRoute(RoutePlanStatus.WaitingForTerrain, "waiting for terrain");
    }

    public void MarkTargetUnavailable()
    {
        ClearRoute(RoutePlanStatus.TargetUnavailable, "target unavailable");
    }

    private void ClearRoute(RoutePlanStatus status, string reason)
    {
        _waypoints.Clear();
        _cursor = 0;
        Status = status;
        FailureReason = reason;
        ResolvedGoal = null;
        LastPlanMilliseconds = 0;
        ReplanInFlight = false;
    }

    // ── Geometry helpers ───────────────────────────────────────────────────────────────────────

    private static NumVec2 ToVec((int x, int y) c) => new(c.x, c.y);

    /// <summary>Distance from point p to segment [a,b].</summary>
    private static float PointSegmentDistance(NumVec2 p, NumVec2 a, NumVec2 b)
    {
        var ab = b - a;
        var lenSq = ab.LengthSquared();
        if (lenSq < 1e-6f) return NumVec2.Distance(p, a);
        var t = Math.Clamp(NumVec2.Dot(p - a, ab) / lenSq, 0f, 1f);
        var proj = a + ab * t;
        return NumVec2.Distance(p, proj);
    }
}
