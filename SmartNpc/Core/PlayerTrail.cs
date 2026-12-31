using System.Numerics;

namespace SmartNpc.Core;

// 按路程保存玩家足迹，而非按帧数延迟。转身、镜头摆动和停步都不推进队列。
internal sealed class PlayerTrail
{
    private readonly Vector3[] _points = new Vector3[64];
    private int _head, _count;
    private Vector3 _initial, _lastPlayer, _lastOffset;
    private Vector2? _lastFormation;
    public void Reset() => _count = 0;

    // 返回 true 表示已有轨迹中断，首次采样和主动重置不算跳变。
    public bool Sample(Vector3 player, Vector3 facing, Vector3 velocity)
    {
        player.Y = 0;
        var gap = Vector3.DistanceSquared(player, _points[_head]);
        // 没有有效速度的大幅坐标更新不是连续行走，不能在两点之间虚构一段弯道。
        var relocated = _count > 0 && (gap > 4f || gap > .25f && velocity.LengthSquared() < .01f);
        if (_count == 0 || relocated)
        {
            _lastFormation = null;
            _count = 1;
            _points[_head] = player;
            _initial = facing;
        }
        else if (gap >= .0064f)
        {
            _head = (_head + 1) % _points.Length;
            _points[_head] = player;
            _count = Math.Min(_count + 1, _points.Length);
        }
        return relocated;
    }

    private Vector3 Behind(Vector3 end, float distance)
    {
        var index = _head;
        for (int i = 0; i < _count; i++)
        {
            var point = _points[index];
            var span = Vector3.Distance(point, end);
            if (distance <= span && span > .00001f)
                return Vector3.Lerp(end, point, distance / span);
            distance -= span;
            end = point;
            index = (index + _points.Length - 1) % _points.Length;
        }
        // 新召唤时没有完整历史。只用第一次观测的方向补足尚未走过的部分。
        return end - _initial * distance;
    }

    public (Vector3 Point, Vector3 Direction, Vector3 Pace) Follow(Vector3 player, Vector2 formation, bool avoidPlayer)
    {
        var end = player with { Y = 0 };
        // 弯道让跟随者走到拐点再转。大间距、并排与前方站位也按实际路线取切线。
        float delay = Math.Clamp(formation.Y, .65f, 2.2f);
        var center = Behind(end, delay);
        var ahead = Behind(end, delay - .55f);
        var along = ahead - Behind(end, delay + .55f);
        // 急折返时弦长趋零。用出弯段判断避障方向，随动速度经过零再反向。
        // 召唤朝向只在 Behind 缺失历史时补足路径，不能影响已经走过的弯道。
        var tangent = along.LengthSquared() > 1e-6f ? along : ahead - center;
        if (tangent.LengthSquared() < 1e-6f)
            tangent = _count < 2 ? _initial : _points[_head] - _points[(_head + _points.Length - 1) % _points.Length];
        var forward = Vector3.Normalize(tangent);
        var pace = along / MathF.Max(.55f, along.Length());
        var offset = center - end + pace * (delay - formation.Y)
            + new Vector3(along.Z, 0, -along.X) * (formation.X / 1.1f);
        // 不避让时允许零间距和穿过圆心。此时不能使用按半径归一化的转角限制。
        if (!avoidPlayer)
        {
            _lastFormation = null;
            return (player + offset, forward, pace);
        }
        if (offset.LengthSquared() < .81f)
            offset = offset.LengthSquared() > .01f ? Vector3.Normalize(offset) * .9f : -forward * .9f;

        if (_lastFormation == formation)
            offset = LimitOffset(_lastOffset, offset, 3.5f * Vector3.Distance(end, _lastPlayer));
        _lastFormation = formation;
        _lastPlayer = end;
        _lastOffset = offset;
        return (player + offset, forward, pace);
    }

    // 正后方目标在折返中可能穿过圆心。直接归一化会在一帧内换边，
    // 线性插值又会穿过玩家。按玩家走过的距离限制转角和半径的合成变化。
    private static Vector3 LimitOffset(Vector3 previous, Vector3 next, float budget)
    {
        if (Vector3.DistanceSquared(previous, next) <= budget * budget) return next;
        if (budget == 0) return previous;

        float from = previous.Length(), to = next.Length();
        var right = new Vector3(previous.Z, 0, -previous.X);
        float cross = Vector3.Dot(right, next);
        float angle = MathF.Atan2(MathF.Abs(cross) < 1e-6f ? 0f : cross, Vector3.Dot(previous, next));
        float arc = MathF.Max(from, to) * angle;
        float delta = to - from;
        float t = budget / MathF.Sqrt(arc * arc + delta * delta);
        var (sin, cos) = MathF.SinCos(t * angle);
        return (previous * cos + right * sin) * ((from + t * delta) / from);
    }
}
