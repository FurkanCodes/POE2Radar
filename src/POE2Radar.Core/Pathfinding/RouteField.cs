namespace POE2Radar.Core.Pathfinding;

/// <summary>
/// The walkable cells of one area as a graph, with a cost per cell that rises next to walls so routes keep
/// some distance where there is room. Only walkable cells take space (usually a few percent of the grid).
/// Not thread-safe: the owner may change it with <see cref="Open"/>.
/// </summary>
internal sealed class RouteGrid
{
    /// <summary>Cost factor by distance to the nearest wall in cells; index 0 = touching it.</summary>
    private static readonly byte[] WallCost = [20, 14, 11, 9];
    private const byte FreeCost = 8;

    /// <summary>Highest cost of one step, including the diagonal factor.</summary>
    internal const int MaxStepCost = 20 * RouteField.Diagonal;

    // One blocked cell of padding on every side, so neighbors never need a bounds check.
    private readonly int _stride;
    private readonly byte[] _open;
    private readonly int[] _nodeAt;
    private readonly int[] _step; // offset per direction, clockwise

    public int Width { get; }
    public int Height { get; }
    public int NodeCount { get; private set; }

    /// <summary>Padded grid index of each node.</summary>
    public int[] CellOf { get; private set; } = [];
    public byte[] Cost { get; private set; } = [];

    public RouteGrid(byte[] walkable, int width, int height, IEnumerable<PathCell>? forced)
    {
        Width = width;
        Height = height;
        _stride = width + 2;
        _step = [1, 1 + _stride, _stride, _stride - 1, -1, -1 - _stride, -_stride, 1 - _stride];
        _open = new byte[_stride * (height + 2)];
        _nodeAt = new int[_open.Length];
        for (var y = 0; y < height; y++)
            Array.Copy(walkable, y * width, _open, (y + 1) * _stride + 1, width);
        if (forced is not null)
            foreach (var c in forced)
                if (Inside(c.X, c.Y)) _open[Cell(c.X, c.Y)] = 1;
        Index();
    }

    /// <summary>Make cells walkable, such as doors. Returns false when all of them already were.</summary>
    public bool Open(IReadOnlyList<PathCell> cells)
    {
        var changed = false;
        foreach (var c in cells)
        {
            if (!Inside(c.X, c.Y) || _open[Cell(c.X, c.Y)] != 0) continue;
            _open[Cell(c.X, c.Y)] = 1;
            changed = true;
        }
        if (changed) Index();
        return changed;
    }

    /// <summary>Node of a cell, or -1 when it is blocked or outside the grid.</summary>
    public int NodeAt(int x, int y) => Inside(x, y) ? _nodeAt[Cell(x, y)] : -1;

    public PathCell Position(int node)
    {
        var cell = CellOf[node];
        return new PathCell(cell % _stride - 1, cell / _stride - 1);
    }

    /// <summary>
    /// Neighbor in direction 0-7 (even = straight, odd = diagonal), or -1. A diagonal step needs both cells beside it.
    /// </summary>
    public int Neighbor(int node, int direction)
    {
        var cell = CellOf[node];
        var next = _nodeAt[cell + _step[direction]];
        if (next < 0 || (direction & 1) == 0) return next;
        return _nodeAt[cell + _step[direction - 1]] >= 0 && _nodeAt[cell + _step[(direction + 1) & 7]] >= 0 ? next : -1;
    }

    /// <summary>Cost of the straight line between two cells, or -1 when a wall is in the way.</summary>
    public int LineCost(PathCell from, PathCell to)
    {
        int x = from.X, y = from.Y;
        int dx = Math.Abs(to.X - x), sx = x < to.X ? 1 : -1;
        int dy = -Math.Abs(to.Y - y), sy = y < to.Y ? 1 : -1;
        var err = dx + dy;
        var total = 0;
        var node = NodeAt(x, y);
        if (node < 0) return -1;
        while (x != to.X || y != to.Y)
        {
            int oldX = x, oldY = y;
            var e2 = 2 * err;
            if (e2 >= dy) { err += dy; x += sx; }
            if (e2 <= dx) { err += dx; y += sy; }
            var diagonal = x != oldX && y != oldY;
            if (diagonal && (NodeAt(x, oldY) < 0 || NodeAt(oldX, y) < 0)) return -1;
            total += Cost[node] * (diagonal ? RouteField.Diagonal : RouteField.Straight);
            node = NodeAt(x, y);
            if (node < 0) return -1;
        }
        return total;
    }

    private bool Inside(int x, int y) => (uint)x < (uint)Width && (uint)y < (uint)Height;
    private int Cell(int x, int y) => (y + 1) * _stride + x + 1;

    private void Index()
    {
        var count = 0;
        for (var i = 0; i < _open.Length; i++) _nodeAt[i] = _open[i] != 0 ? count++ : -1;
        NodeCount = count;
        CellOf = new int[count];
        for (var i = 0; i < _open.Length; i++)
            if (_nodeAt[i] >= 0) CellOf[_nodeAt[i]] = i;

        // Peel the walkable area from its walls inward, one ring of cells per distance.
        Cost = new byte[count];
        Array.Fill(Cost, FreeCost);
        var ring = new List<int>();
        for (var node = 0; node < count; node++)
            foreach (var d in _step)
                if (_nodeAt[CellOf[node] + d] < 0) { Cost[node] = WallCost[0]; ring.Add(node); break; }
        for (var distance = 1; distance < WallCost.Length; distance++)
        {
            var next = new List<int>();
            foreach (var node in ring)
                foreach (var d in _step)
                {
                    var n = _nodeAt[CellOf[node] + d];
                    if (n < 0 || Cost[n] != FreeCost) continue;
                    Cost[n] = WallCost[distance];
                    next.Add(n);
                }
            ring = next;
        }
    }
}

/// <summary>
/// Cost from every reachable cell to one target. Built once per target; a route from any position is then
/// just a walk downhill, so following a moving player costs next to nothing.
/// </summary>
internal sealed class RouteField
{
    internal const int Straight = 5;
    internal const int Diagonal = 7; // 7/5 = 1.4, close to the square root of 2
    private const int MaxSegmentCells = 100;
    private const int Unreached = int.MaxValue;

    private readonly RouteGrid _grid;
    private readonly int[] _cost;

    public RouteField(RouteGrid grid, IEnumerable<int> goals)
    {
        _grid = grid;
        _cost = new int[grid.NodeCount];
        Array.Fill(_cost, Unreached);

        // Costs are small whole numbers, so a ring of buckets sorts them without a heap.
        var buckets = new List<int>[RouteGrid.MaxStepCost + 1];
        for (var i = 0; i < buckets.Length; i++) buckets[i] = new List<int>();
        var waiting = 0;
        foreach (var goal in goals)
        {
            if (_cost[goal] == 0) continue;
            _cost[goal] = 0;
            buckets[0].Add(goal);
            waiting++;
        }

        for (var cost = 0; waiting > 0; cost++)
        {
            var bucket = buckets[cost % buckets.Length];
            for (var i = 0; i < bucket.Count; i++)
            {
                var node = bucket[i];
                waiting--;
                if (_cost[node] != cost) continue; // a cheaper way was found after this was queued
                for (var direction = 0; direction < 8; direction++)
                {
                    var next = grid.Neighbor(node, direction);
                    if (next < 0) continue;
                    var total = cost + StepCost(next, direction);
                    if (total >= _cost[next]) continue;
                    _cost[next] = total;
                    buckets[total % buckets.Length].Add(next);
                    waiting++;
                }
            }
            bucket.Clear();
        }
    }

    public bool Reaches(int node) => _cost[node] != Unreached;

    /// <summary>
    /// Waypoints from a reachable node to the target. They are chosen from the target backwards, so while the
    /// player walks only the first one changes and the rest of the line stays still.
    /// </summary>
    public List<PathCell> Route(int start)
    {
        var nodes = new List<int> { start };
        for (var node = start; _cost[node] > 0;)
        {
            var next = -1;
            for (var direction = 0; direction < 8 && next < 0; direction++)
            {
                var candidate = _grid.Neighbor(node, direction);
                if (candidate >= 0 && _cost[candidate] != Unreached
                    && _cost[candidate] + StepCost(node, direction) == _cost[node])
                    next = candidate;
            }
            if (next < 0) break;
            nodes.Add(next);
            node = next;
        }

        var result = new List<PathCell> { _grid.Position(nodes[^1]) };
        for (var current = nodes.Count - 1; current > 0;)
        {
            var to = _grid.Position(nodes[current]);
            var pick = current - 1;
            for (var i = Math.Max(0, current - MaxSegmentCells); i < current - 1; i++)
            {
                // A shortcut must not cost more than the route it replaces, or it would cut back to the walls.
                var line = _grid.LineCost(_grid.Position(nodes[i]), to);
                var along = _cost[nodes[i]] - _cost[nodes[current]];
                if (line < 0 || line > along + along / 50) continue;
                pick = i;
                break;
            }
            result.Add(_grid.Position(nodes[pick]));
            current = pick;
        }
        result.Reverse();
        return result;
    }

    /// <summary>The cell nearest to <paramref name="target"/> that can be walked to from <paramref name="start"/>.</summary>
    public static int NearestReachable(RouteGrid grid, int start, PathCell target)
    {
        var seen = new bool[grid.NodeCount];
        var stack = new Stack<int>();
        stack.Push(start);
        seen[start] = true;
        var best = start;
        var bestDistance = long.MaxValue;
        while (stack.TryPop(out var node))
        {
            var p = grid.Position(node);
            long dx = p.X - target.X, dy = p.Y - target.Y;
            var distance = dx * dx + dy * dy;
            if (distance < bestDistance) (best, bestDistance) = (node, distance);
            for (var direction = 0; direction < 8; direction++)
            {
                var next = grid.Neighbor(node, direction);
                if (next < 0 || seen[next]) continue;
                seen[next] = true;
                stack.Push(next);
            }
        }
        return best;
    }

    private int StepCost(int node, int direction)
        => _grid.Cost[node] * ((direction & 1) == 0 ? Straight : Diagonal);
}
