using System.Numerics;

namespace SmartNpc.Core;

/// <summary>按角色逐帧保留 Slappy 回拉前的根位置和朝向。只有确认释放且回到起点时才补写。</summary>
internal sealed class NpcLeadRelease
{
    private readonly record struct Pose(Vector3 Point, float Facing);
    private Pose _last, _end, _prior;
    private float _startFacing;
    private Vector3 _origin;
    private NpcHandle? _owner;
    private bool _held;
    private int _steps, _writes;
    private float _elapsed, _unchanged, _remaining;
    private const float OriginTolerance = .10f;
    private const float MinTravel = .15f;

    internal bool RootChanged { get; private set; }
    private bool Releasing => _remaining > 0;

    // 跟随可能刚在上一帧迈出一大步。回拉基准应取提交后的实际读数。
    internal void RecordPlacement(NpcHandle npc, Vector3 at, float yaw)
    {
        if (npc == _owner && !_held && !Releasing) _last = new(at, yaw);
    }

    internal void Reset()
    {
        _owner = null;
        _held = false;
        _remaining = 0;
    }

    internal bool Observe(NpcHandle handle, Vector3 at, float yaw, float dt, bool held,
        bool cleared, out Vector3 point, out float facing)
    {
        point = at;
        facing = yaw;
        var now = new Pose(at, yaw);
        if (_owner != handle)
        {
            Reset();
            _owner = handle;
            _prior = _last = now;
        }

        RootChanged = now != _last;
        if (held)
        {
            if (!_held)
            {
                _origin = _last.Point;
                _startFacing = _last.Facing;
                _steps = _writes = 0;
                _elapsed = _unchanged = _remaining = 0;
            }
            TrackReturn(at, dt);
        }
        else if (_held || _remaining > 0)
        {
            // 原版可能在解除动画锁之前开始回拉。保留回拉之前的根姿态。
            if (_held)
            {
                if (_steps < 3) _end = _last;
                _remaining = .85f;
            }
            else _remaining = MathF.Max(0, _remaining - dt);

            bool home = Vector3.DistanceSquared(at, _origin) <= OriginTolerance * OriginTolerance;
            if (!home && Vector3.DistanceSquared(at, _end.Point) > .01f * .01f)
                _remaining = 0; // 新落点优先。不能在稍后把另一段移动当作回拉。
            if (_remaining > 0 && home && cleared && _writes < 3
                && Vector3.DistanceSquared(_end.Point, _origin) > MinTravel * MinTravel)
            {
                // LetGoReal 可能稍后再次覆盖，也可能吞掉第一次写入。仅在回读仍为起点时有限重试。
                point = _end.Point;
                facing = _end.Facing;
                _writes++;
                _held = false;
                _last = _end;
                return true;
            }
        }
        _prior = _last;
        _held = held;
        _last = now;
        return false;
    }

    private void TrackReturn(Vector3 at, float dt)
    {
        var step = Vector3.Distance(at, _last.Point);
        if (step < .0001f)
        {
            _unchanged += dt;
            if (_unchanged > .15f) _steps = 0;
            return;
        }
        var interval = MathF.Min(.25f, dt + _unchanged);
        _unchanged = 0;
        var before = Vector3.Distance(_last.Point, _origin);
        var after = Vector3.Distance(at, _origin);

        // 一次性回写可能比解除动画锁早一帧。正常走回起点的最后一步很短。
        if (_steps >= 3 && before <= OriginTolerance && after < .002f) return;
        // 低帧率下，短距离回写未必超过跑速。只在精确回到起点且步长突增时补认。
        bool shortSnap = after < .002f && step > 2f * Vector3.Distance(_prior.Point, _last.Point);
        if (after <= OriginTolerance && before > MinTravel && step > MinTravel && (step > 9f * dt || shortSnap))
        {
            if (_steps < 3) _end = _last;
            _steps = 3;
            return;
        }

        // StepLed 以 exp(-5t) 向起点收敛。分别检查方向和累计衰减，允许 UI 与框架
        // 的帧长不同、隔帧写入。实际折返、拐弯和停留会放弃此前的候选点。
        if (after > 0 && after < before)
        {
            var onLine = _origin + (_last.Point - _origin) * (after / before);
            var start = _steps == 0 ? before : Vector3.Distance(_end.Point, _origin);
            var time = (_steps == 0 ? 0 : _elapsed) + interval;
            var observed = MathF.Log(start / after) / 5f;
            if (Vector3.Distance(at, onLine) <= .0015f + .04f * step
                && MathF.Abs(time - observed) <= .45f * interval + .10f * time)
            {
                if (_steps++ == 0)
                {
                    // 朝向先复位、隔帧才移动时，保留同一位置复位前的方向。
                    _end = _prior.Point == _last.Point && _last.Facing == _startFacing
                        && MathF.Abs(_prior.Facing - _startFacing) > 6f * interval ? _prior : _last;
                }
                _elapsed = time;
                return;
            }
        }
        _steps = 0;
    }
}
