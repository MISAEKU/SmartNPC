using System.Numerics;
using PirtenHandoff;

namespace SmartNpc.Core;

/// <summary>同帧的主副 NPC 位置和行进速度。只调整自己本来要走的步子，不移动其他角色。</summary>
internal sealed class NpcSeparation
{
    internal const float Spacing = .65f;
    private const float Clearance = 2 * NpcDetour.BodyRadius;
    private const float LookAhead = .30f;
    private readonly record struct Member(NpcMotion Motion, Vector3 Position, Vector3 Velocity);
    private readonly Member[] _members = new Member[Configuration.ActorCount];

    internal void Clear()
    {
        foreach (var member in _members)
            if (member.Motion != null) member.Motion.Group = null;
        Array.Clear(_members);
    }

    internal void Add(int slot, NpcMotion motion, Vector3 position)
    {
        if (!float.IsFinite(position.LengthSquared())) return;
        _members[slot] = new(motion, position, motion.GroupVelocity);
        motion.Group = this;
    }

    // 当召唤位置完全重合时，按槽位分配不同方向，避免两个角色每帧选中相同的一侧。
    private static Vector3 Axis(int slot) => slot switch
    {
        0 => Vector3.UnitX, 1 => -Vector3.UnitX, 2 => Vector3.UnitZ, 3 => -Vector3.UnitZ,
        4 => new(.70710678f, 0, .70710678f), 5 => new(-.70710678f, 0, -.70710678f),
        _ => throw new ArgumentOutOfRangeException(nameof(slot)),
    };

    private readonly record struct Neighbour(Vector3 Away, float Distance, Vector3 Velocity);

    internal Vector3 Steer(NpcMotion self, Vector3 here, Vector3 step, float dt, Vector3? fixedGoal,
        out Vector3 alternative)
    {
        alternative = default;
        float length = step.Length();
        if (length < .000001f) return step;
        int slot = 0;
        while (slot < _members.Length && _members[slot].Motion != self) ++slot;
        if (slot == _members.Length) return step;
        Span<Neighbour> nearby = stackalloc Neighbour[Configuration.SubNpcSlotCount];
        int count = 0;
        float speed = length / dt;
        for (int i = 0; i < _members.Length; ++i)
        {
            var other = _members[i];
            if (i == slot || other.Motion == null || MathF.Abs(here.Y - other.Position.Y) > 1.2f) continue;
            var away = (here - other.Position).Flat();
            var distance = away.Length();
            if (distance > Spacing + LookAhead * (speed + other.Velocity.Length())) continue;
            // 固定站位已经被占用时靠近后站定，避免围着队友打转。
            if (fixedGoal is { } goal && distance is >= Clearance and <= Spacing && other.Velocity.LengthSquared() < .04f
                && MathF.Abs(other.Position.Y - goal.Y) <= Clearance
                && (other.Position - goal).Flat().LengthSquared() < Clearance * Clearance)
                return Vector3.Zero;
            var normal = distance > .001f ? away / distance : Vector3.Normalize(Axis(slot) - Axis(i));
            nearby[count++] = new(normal, distance, other.Velocity);
        }
        if (count == 0) return step;
        nearby = nearby[..count];
        var direction = step / length;
        var best = Evaluate(nearby, direction, length, dt, out var result);
        if (best <= 0) return step;

        // 先试小角度，迎面相遇且两侧相同时各自向右。保留另一侧，碰到墙时交由完整探地重试。
        Vector3 right = default, left = default;
        float bestRight = float.MaxValue, bestLeft = float.MaxValue;
        for (int i = 1; i <= 12; ++i)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.PI / 12);
            float turn = 1 - cos;
            if (turn > bestRight && turn > bestLeft) break;
            Vector3 straight = direction * cos, lateral = direction.Right() * sin;
            float r = turn + Evaluate(nearby, straight + lateral, length, dt, out var rStep);
            float l = turn + Evaluate(nearby, straight - lateral, length, dt, out var lStep);
            if (r < bestRight) { bestRight = r; right = rStep; }
            if (l < bestLeft) { bestLeft = l; left = lStep; }
        }
        if (best <= MathF.Min(bestLeft, bestRight)) return result;
        bool passRight = bestRight <= bestLeft;
        alternative = passRight ? left : right;
        return passRight ? right : left;
    }

    private static float Evaluate(ReadOnlySpan<Neighbour> nearby, Vector3 direction, float length,
        float dt, out Vector3 step)
    {
        // 对向时两边各用一半余量。同向可以跟随前方角色已经让出的距离。
        float allowed = length;
        foreach (var n in nearby)
        {
            float inward = -Vector3.Dot(direction, n.Away);
            if (inward > .00001f)
            {
                float room = MathF.Max(0, n.Distance - Clearance) * .5f;
                float leaving = MathF.Max(0, -Vector3.Dot(n.Away, n.Velocity)) * dt;
                allowed = MathF.Min(allowed, (room + leaving) / inward);
            }
        }
        step = direction * allowed;
        float cost = 2 * (1 - allowed / length);
        foreach (var n in nearby)
        {
            // 最接近时刻按相对速度求，平行同速时不会仅因身边有同伴而反复转向。
            var relative = step / dt - n.Velocity;
            var away = n.Away * n.Distance;
            float time = Math.Clamp(-Vector3.Dot(away, relative) / MathF.Max(.00001f, relative.LengthSquared()), 0, LookAhead);
            float miss = MathF.Max(0, Spacing - (away + time * relative).Length());
            cost += 12 * miss * miss;
            if (n.Distance < Spacing)
            {
                float separate = MathF.Min(1.25f, (Spacing - n.Distance) * 4);
                float shortfall = MathF.Max(0, separate - Vector3.Dot(relative, n.Away));
                cost += .35f * shortfall * shortfall;
            }
        }
        return cost;
    }
}
