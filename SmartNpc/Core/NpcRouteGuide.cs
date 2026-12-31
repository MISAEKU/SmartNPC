using System.Numerics;
using PirtenHandoff;

namespace SmartNpc.Core;

/// <summary>每个 NPC 独立保存最近的玩家脚印，直路被挡时才尝试接入，不能把脚印当成通行证明。</summary>
internal sealed class NpcRouteGuide(AvoidancePlanner planner, IPathProvider? provider)
{
    private const int Capacity = 128;
    private readonly List<Vector3> _trail = new(Capacity);
    private readonly PathFollower? _mesh = provider == null ? null : new(provider);
    private int _next = -1;
    private float _retry, _recheck, _stationary;
    internal bool Following => _next >= 0 || _mesh?.RemainingNodes > 0;
    internal bool FollowingMtr => _next < 0 && _mesh?.RemainingNodes > 0 && provider is NpcMeshPaths { Source: "MTR" };
    internal bool Waiting => _mesh?.Waiting == true;

    internal float RemainingDistance(Vector3 from, Vector3 target)
    {
        if (_next < 0) return _mesh?.RemainingDistance ?? 0;
        // TryGuide 不走最后两个脚印。已抄近路跳过的脚印也不应计入剩余长度。
        float length = 0;
        for (var i = _next; i <= _trail.Count - 3; i++)
        {
            var point = _trail[i];
            length += (point - from).Flat().Length();
            from = point;
        }
        return length + (target - from).Flat().Length();
    }
    internal string Status => _next >= 0 ? "沿玩家经过的路线绕行"
        : !Following ? "重新直接跟随"
        : FollowingMtr ? "沿 MTR 步行路线绕行" : "沿 vnavmesh 步行路线绕行";

    internal void Reset()
    {
        _trail.Clear();
        _mesh?.Reset();
        _next = -1;
        _retry = _recheck = _stationary = 0;
    }

    internal void Sample(Vector3 position, float dt)
    {
        _retry = Math.Max(0, _retry - dt);
        _recheck -= dt;
        if (_trail.Count > 0)
        {
            var gap = Vector3.DistanceSquared(position, _trail[^1]);
            if (gap < .09f)
            {
                _stationary += dt;
                if (_stationary < 10 || _next >= 0 || _trail.Count == 1) return;
                _trail.Clear();
            }
            if (gap > 4) Reset(); // 断开的采样不能用直线连接。
        }
        if (_trail.Count == Capacity)
        {
            _trail.RemoveAt(0);
            if (_next >= 0) _next--;
        }
        _stationary = 0;
        _trail.Add(position);
    }

    internal void Pause(float dt)
    {
        _next = -1;
        _recheck = 0;
        _mesh?.Pause(dt);
    }

    // 用短段跟随本地脚印。玩家折返或门重新打开时，验证整条直路后可提前回队。
    internal bool TryGuide(Vector3 from, Vector3 target, float dt, float recheck, out Vector3 dir, out float limit)
    {
        dir = default;
        limit = 0;
        if (Following && _recheck <= 0)
        {
            _recheck = recheck;
            if ((target - from).Flat().LengthSquared() <= 64 && Clear(from, target))
            {
                Pause(dt);
                return Aim(from, target, out dir, out limit);
            }
            if (planner.QueryFailed) return false;
        }

        if (_mesh != null && _next < 0)
        {
            var via = _mesh.Via(from.Dto(), target.Dto(), dt);
            if (_mesh.RemainingNodes > 0)
            {
                var point = via.Vector();
                var distance = (point - from).Flat().Length();
                var probe = Vector3.Lerp(from, point, Math.Min(1f, 1.25f / distance));
                if (Clear(from, probe)) return Aim(from, point, out dir, out limit);
                _mesh.Pause(0);
                if (planner.QueryFailed) return false;
            }
        }
        if (_retry > 0 || _trail.Count < 4) return false;
        if (_next >= 0 && (_trail[_next] - from).Flat().LengthSquared() > .04f)
        {
            // 执行中只复查当前一段。不能每帧把目标再向前推三个点。
            if (Clear(from, _trail[_next])) return Aim(from, _trail[_next], out dir, out limit);
            _next = -1;
            if (planner.QueryFailed) return false;
        }
        if (_next < 0)
        {
            float best = 25;
            for (int i = 0; i < _trail.Count - 2; i++)
            {
                var d = Vector3.DistanceSquared(from, _trail[i]);
                if (d <= best) { best = d; _next = i; }
            }
            if (_next < 0) return false;
        }

        while (_next < _trail.Count && (_trail[_next] - from).Flat().LengthSquared() <= .04f) _next++;
        // 避免追到玩家脚下。远端只试有限个点，转角处逐步收短，禁止抄近路穿墙。
        for (int i = Math.Min(_next + 3, _trail.Count - 3); i >= _next; i--)
        {
            var point = _trail[i];
            if (!Clear(from, point))
            {
                if (planner.QueryFailed) return false;
                continue;
            }
            _next = i;
            _mesh?.Pause(0);
            return Aim(from, point, out dir, out limit);
        }
        _next = -1;
        _retry = .35f;
        return false;
    }

    private bool Clear(Vector3 from, Vector3 point)
    {
        var delta = (point - from).Flat();
        return delta.LengthSquared() > 1e-6f
            && planner.TryStep(NpcDetour.Probe(from, delta, delta.Length()), out var feet)
            && MathF.Abs(feet.Y - point.Y) <= .6f;
    }

    private static bool Aim(Vector3 from, Vector3 point, out Vector3 dir, out float limit)
    {
        var delta = (point - from).Flat();
        limit = delta.Length();
        dir = delta / limit;
        return true;
    }
}
