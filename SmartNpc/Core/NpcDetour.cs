using System.Numerics;
using PirtenHandoff;
using PirtenHandoff.Contracts;

namespace SmartNpc.Core;

/// <summary>每个角色独立的局部寻路。先验证能出去的折线，再沿路走，不把一次偏转当作整条路。</summary>
internal sealed class NpcDetour(AvoidancePlanner planner, ICollisionWorld world)
{
    // 主网格步长 60 cm，平时横移 15 cm，遇到可能的门洞再细分到 3.75 cm。
    private const float Spacing = .0375f;
    private const int Stride = 16;
    private const int LateralStride = Stride / 4;
    internal const float BodyRadius = .25f;
    private const int Radius = 12 * Stride;
    private const int PerFrame = 7;
    private const int MaxProbes = 480;
    private readonly record struct Cell(int X, int Z);
    private readonly record struct Node(Vector3 Feet, Cell Parent, float Cost);
    private readonly record struct Edge(Cell From, Cell To, float Cost);
    private readonly Dictionary<Cell, Node> _visited = new();
    private readonly PriorityQueue<Edge, float> _open = new();
    private readonly Stack<Vector3> _path = new();
    private Vector3 _start, _target, _forward;
    private float _refresh, _retry, _stopRadius;
    private int _probes, _sideTrial, _forwardCells;
    private Vector3 _normal;
    private readonly List<Vector3> _left = new(18), _right = new(18);
    private bool _measured, _endLeft, _endRight, _opening;

    internal bool Searching => _open.Count > 0;
    internal bool Walking => _path.Count > 0;
    // 路径只存到墙的出口。计入出口到当前目标的直线余程，不采用带寻路惩罚的 Cost。
    internal float RemainingDistance(Vector3 from, Vector3 target)
    {
        float length = 0;
        foreach (var point in _path)
        {
            length += (point - from).Flat().Length();
            from = point;
        }
        return length + (target - from).Flat().Length();
    }

    internal void Reset()
    {
        _open.Clear();
        _visited.Clear();
        _path.Clear();
        _retry = _refresh = 0;
        _probes = _sideTrial = _forwardCells = 0;
        _measured = _endLeft = _endRight = _opening = false;
        _left.Clear();
        _right.Clear();
    }

    internal void Retarget(Vector3 target)
    {
        if ((_target - target).Flat().LengthSquared() > .0025f) Reset();
    }

    // 穿过偏心门后，后续主网格也会带上该偏移。按刚走过的边识别短横移，
    // 避免第二道门前的整步横移被误当成细分，导致无法继续向侧面搜索。
    private static int LateralSpan(Cell from, Cell to)
        => from.Z == to.Z ? Math.Abs(to.X - from.X) : 0;

    // Weighted A* with lazy collision tests. The queued edges have not been
    // traversed. Only a swept edge can create a node or become a waypoint.
    private void Expand(Cell cell, Node node)
    {
        _visited.Add(cell, node);
        if (Math.Abs(cell.X) <= Stride * 2) _forwardCells = Math.Max(_forwardCells, cell.Z);
        // 细分点只试穿过门洞。前方没有通路时不在每个细分点重复八向搜索。
        if (LateralSpan(node.Parent, cell) is > 0 and < Stride)
        {
            Queue(cell, node, 0, Stride);
            return;
        }
        for (int z = -1; z <= 1; z++)
        for (int x = -1; x <= 1; x++)
            Queue(cell, node, x * Stride, z * Stride);

        QueueLateral(cell, node, LateralStride, Stride / 2);
    }

    private void QueueLateral(Cell cell, Node node, int step, int reach)
    {
        for (int i = step; i <= reach; i += step)
        {
            Queue(cell, node, -i, 0);
            Queue(cell, node, i, 0);
        }
    }

    private Vector3 Offset(int x, int z) => (_forward.Right() * x + _forward * z) * Spacing;

    private void Queue(Cell cell, Node node, int x, int z)
    {
        var to = new Cell(cell.X + x, cell.Z + z);
        if (Math.Abs(to.X) > Radius || Math.Abs(to.Z) > Radius || _visited.ContainsKey(to)) return;
        var offset = Offset(x, z);
        // 常规短横移让位于整步绕行。窄探针发现开口后，优先试对齐门洞的小步。
        var span = LateralSpan(cell, to);
        var penalty = span switch
        {
            > 0 and < LateralStride => LateralStride * Spacing,
            > 0 and < Stride => .9f,
            _ => 0f
        };
        var cost = node.Cost + offset.Length() + penalty;
        var left = (_target - node.Feet - offset).Flat().Length();
        // 退出凹角时先用整步找到出口。保留常规短横移作备选，不延后窄门微调。
        var retreating = cell.Z < 0 || node.Parent.Z < 0;
        var delay = retreating && span is >= LateralStride and < Stride ? 6f : 0f;
        _open.Enqueue(new(cell, to, cost), cost + 2.4f * left + delay);
    }

    internal static AvoidanceQuery Probe(Vector3 from, Vector3 direction, float length)
        => new(from.Dto(), direction.Dto(), length, BodyRadius, from.Y);

    private bool Clear(Vector3 a, Vector3 b, out Vector3 feet)
    {
        var v = (b - a).Flat();
        feet = a;
        if (v.LengthSquared() < .000001f) return true;
        if (!planner.TryStep(Probe(a, v, v.Length()), out var end)) return false;
        feet = end.Vector();
        return true;
    }

    // Once we have made headway beyond the original obstruction and have
    // a clear exit, ordinary pursuit can take over. Don't require a walkable
    // destination several rooms away to route around the first corner.
    private bool Exit(Vector3 p)
    {
        var v = (_target - p).Flat();
        var left = v.Length();
        if (left <= _stopRadius + .01f) return true;
        // 近处即可验证整个剩余路段，不必先朝墙后前进 1.55 米。
        if (left > 3 && left > (_target - _start).Flat().Length() - 1.55f) return false;
        _probes++;
        var reach = left <= 3 ? left - _stopRadius : Math.Min(left - _stopRadius, 2);
        return Clear(p, p + v * (reach / left), out _);
    }

    private void RefineOpening(Edge edge, Vector3 end)
    {
        // 只细分正前方受阻的常规采样点，避免在整面墙上反复加密。
        var cell = edge.From;
        if (edge.To.X != cell.X || edge.To.Z <= cell.Z) return;
        var node = _visited[cell];
        if (LateralSpan(node.Parent, cell) is > 0 and < LateralStride) return;

        // 最近的常规点与门中心最多相差半个横移步长。窄探针只用于筛选，
        // 不采纳它的落点。新横移和前进边仍须经 Clear 按完整身体半径验证。
        var delta = (end - node.Feet).Flat();
        const int half = LateralStride / 2;
        var probe = Probe(node.Feet, delta, delta.Length()) with { BodyRadius = BodyRadius - half * Spacing };
        _probes++;
        if (planner.TryStep(probe, out _))
        {
            _opening = true;
            QueueLateral(cell, node, 1, half);
        }
    }

    // 宽墙时，网格会把预算花在墙面附近的短横移。交错试左右两侧的整段
    // 折线，只有三段分别验过（横移、越过墙角、向目标走）才采用。
    private bool TryCorner()
    {
        int trial = _sideTrial++;
        float side = (trial % 2 == 0 ? 1 : -1) * (1.2f + trial / 2 * 1.2f);
        // 斜向接近时，单纯横移的一侧可能正对墙面，给这条试探路线留出后退空间。
        var back = Math.Min(3f, MathF.Abs(side) * .48f);
        var across = _start + _forward.Right() * side - _forward * back;
        _probes++;
        if (!Clear(_start, across, out var corner)) return false;
        _probes++;
        if (!Clear(corner, corner + _forward * (2.4f + back), out var beyond)) return false;
        var exit = (_target - beyond).Flat();
        var distance = exit.Length();
        if (distance <= _stopRadius) return false;
        _probes++;
        if (!Clear(beyond, beyond + exit * (Math.Min(2, distance - _stopRadius) / distance), out _)) return false;
        _path.Push(beyond);
        _path.Push(corner);
        _open.Clear();
        return true;
    }

    // 网格按目标方向展开，斜墙、长墙和背后紧邻另一堵墙时都可能耗尽预算。
    // 用平行腰高射线的命中差估计墙面切线。只用它选择搜索方向，不作为通行依据。
    private void MeasureWall()
    {
        _measured = true;
        var side = _forward.Right() * .18f;
        var center = _start + Vector3.UnitY * .85f;
        float? Hit(Vector3 at)
        {
            _probes += 2;
            var a = world.Raycast(at, _forward, 1.6f, CollisionLayer.Geometry);
            var b = world.Raycast(at, _forward, 1.6f, CollisionLayer.Furniture);
            return a == null ? b : b == null ? a : Math.Min(a.Value, b.Value);
        }
        var left = Hit(center - side);
        var right = Hit(center + side);
        if (left is not (>= 0 and <= 1.6f) || right is not (>= 0 and <= 1.6f))
        {
            _endLeft = _endRight = true;
            return;
        }
        _normal = Vector3.Normalize(_forward * .36f - _forward.Right() * (right.Value - left.Value));
    }

    // 两侧沿实测墙面各推进一段，依次验证能否越过障碍、能否向目标离开。
    // 先找到出口才移动，遇到死路不会贴墙来回走。整条折线按 25 cm 半径验证。
    private bool TraceWall(List<Vector3> points, int side, ref bool finished)
    {
        if (finished) return false;
        var from = points.Count == 0 ? _start : points[^1];
        _probes++;
        if (!Clear(from, from + _normal.Right() * (.6f * side), out var next))
        {
            finished = true;
            return false;
        }
        points.Add(next);
        finished = points.Count >= 18;
        _probes++;
        if (!Clear(next, next + 2.4f * _normal, out var beyond)) return false;
        var exit = (_target - beyond).Flat();
        var remaining = exit.Length() - _stopRadius;
        if (remaining > .001f)
        {
            _probes++;
            if (!Clear(beyond, beyond + Vector3.Normalize(exit) * Math.Min(remaining, 2f), out _)) return false;
        }
        _path.Push(beyond);
        for (int i = points.Count - 1; i >= 0; i--) _path.Push(points[i]);
        _open.Clear();
        return true;
    }

    // 出口和目标常常不在同一条直线上。两侧都靠墙时从最近侧壁的两个
    // 命中点恢复通道切线，按切线展开网格。命中仅用于定向，不能授予通行。
    private void AlignPassage()
    {
        var right = _forward.Right();
        var center = _start + Vector3.UnitY * .85f;
        float? Side(Vector3 p, Vector3 d)
        {
            _probes++;
            var wall = world.Raycast(p, d, 1.2f, CollisionLayer.Geometry);
            var item = world.Raycast(p, d, 1.2f, CollisionLayer.Furniture);
            return wall == null ? item : item == null ? wall : MathF.Min(wall.Value, item.Value);
        }
        if (Side(center, right) is not float a || Side(center, -right) is not float b
            || a + b > 1.2f || Math.Min(a, b) < BodyRadius) return;
        var normal = a <= b ? right : -right;
        const float span = .18f;
        if (Side(center + span * _forward, normal) is not float next) return;
        var shift = next - Math.Min(a, b);
        if (Math.Abs(shift) is > .004f and < .32f)
            _forward = Vector3.Normalize(_forward * span + normal * shift);
    }

    private void Search(Vector3 from, Vector3 target, float retry)
    {
        if (!Searching)
        {
            if (_retry > 0) return;
            Reset();
            _target = target;
            _start = from;
            var axis = (target - from).Flat();
            _forward = axis.LengthSquared() > 1e-6f ? Vector3.Normalize(axis) : Vector3.UnitZ;
            AlignPassage();
            Expand(default, new(from, default, 0));
        }
        // 连续窄门必须在两扇门之间横移。已有前进空间时，先把每帧预算
        // 留给网格，不再从原点反复向两侧试探宽墙的整段绕行。
        var budget = _opening && _forwardCells >= Stride ? PerFrame + 1 : PerFrame;
        var stop = Math.Min(_probes + budget, MaxProbes);
        if (_forwardCells < Stride && _probes >= 36 && _sideTrial < 10 && stop - _probes >= 3 && (_target - _start).Flat().LengthSquared() > 16)
        {
            if (TryCorner()) return;
            if (planner.QueryFailed) { Reset(); return; }
        }
        // 已找到门洞时优先对齐下一道门。凹口两侧无整步空间则优先尝试退路。
        // 能横移却无法前进时，尽早沿墙扫描，避免站在宽墙前等网格搜索结束。
        var hasSide = _visited.ContainsKey(new(Stride, 0)) || _visited.ContainsKey(new(-Stride, 0));
        var inOpening = (_opening || _forwardCells >= Stride) && _measured && Vector3.Dot(_normal, _forward) > .995f;
        var traceAfter = inOpening ? 360 : hasSide ? 90 : 145;
        if (_probes >= traceAfter && (_target - _start).Flat().LengthSquared() > 9)
        {
            if (!_measured && stop - _probes >= 4) MeasureWall();
            if (_measured && stop - _probes >= 3)
            {
                if (TraceWall(_left, -1, ref _endLeft)) return;
                if (planner.QueryFailed) { Reset(); return; }
                if (stop - _probes >= 3 && TraceWall(_right, 1, ref _endRight)) return;
                if (planner.QueryFailed) { Reset(); return; }
            }
        }
        // 留一次探测给出口或门洞筛选，两者只会执行其一。
        while (_probes + 1 < stop && _open.TryDequeue(out var edge, out _))
        {
            if (_visited.ContainsKey(edge.To)) continue;
            var a = _visited[edge.From].Feet;
            var b = _start + Offset(edge.To.X, edge.To.Z);
            _probes++;
            if (!Clear(a, b, out var feet))
            {
                if (!planner.QueryFailed) RefineOpening(edge, b);
                if (planner.QueryFailed) { Reset(); return; }
                continue;
            }
            if (Exit(feet))
            {
                _path.Push(feet);
                for (var cursor = edge.From; cursor != default; cursor = _visited[cursor].Parent)
                    _path.Push(_visited[cursor].Feet);
                _open.Clear();
                return;
            }
            if (planner.QueryFailed) { Reset(); return; }
            Expand(edge.To, new(feet, edge.From, edge.Cost));
        }
        if (!Searching || _probes + 1 >= MaxProbes)
        {
            Reset();
            _retry = retry;
        }
    }

    internal bool Steer(Vector3 from, Vector3 target, float stopRadius, float dt, float duration, float cooldown,
        out Vector3 direction, out float limit)
    {
        direction = default;
        limit = 0;
        _stopRadius = stopRadius;
        _retry = Math.Max(0, _retry - dt);
        _refresh -= dt;
        var direct = (target - from).Flat();
        if (Searching || Walking)
        {
            var original = (_target - from).Flat();
            var shift = (target - _target).Flat();
            // 玩家沿墙移动时，反复丢弃搜索会永远到不了墙角。已起步的路线
            // 每段都重验。仅在折返，或旧终点已偏离且能走直路时改变方向。
            if (Vector3.Dot(original, direct) <= 0)
                Reset();
            else if (Walking && shift.LengthSquared() > 1)
                _refresh = Math.Min(_refresh, .15f);
        }
        if (!Walking) Search(from, target, cooldown);
        if (!Walking) return false;
        // A moving player may change destination. Only shortcut on a
        // complete, revalidated line, never on a short gap along a wall.
        if (_refresh <= 0)
        {
            _refresh = duration;
            var remaining = direct.Length() - _stopRadius;
            if (remaining is > .001f and <= 8 && Clear(from, from + Vector3.Normalize(direct) * remaining, out _))
            {
                Reset();
                direction = Vector3.Normalize(direct);
                limit = direct.Length();
                return true;
            }
            if (planner.QueryFailed) { Reset(); return false; }
        }
        var delta = (_path.Peek() - from).Flat();
        limit = delta.Length();
        if (limit < .001f || !Clear(from, _path.Peek(), out _))
        {
            Reset(); // A moving obstruction closed the path. Replan without a cooldown.
            return false;
        }
        direction = delta / limit;
        return true;
    }

    internal void Arrived(Vector3 actual)
    {
        if (Walking && (_path.Peek() - actual).Flat().LengthSquared() < .0001f)
            _path.Pop();
    }
}
