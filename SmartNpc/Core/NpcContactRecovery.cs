using System.Numerics;
using PirtenHandoff;

namespace SmartNpc.Core;

internal enum ContactResult
{
    Clear,
    Moved,
    Retry,
    Failed,
}

internal readonly record struct ContactStep(Vector3 Position, Vector3 Direction, float Distance);

// 松手和门在身边关闭时，脚下可能有路，但身体已与障碍部分重叠。
// 缩小的净空只用于当前这一步。路线规划和新占用的空间始终按全宽检查。
internal sealed class NpcContactRecovery(
    ICollisionWorld world,
    AvoidancePlanner planner,
    Vector3 here,
    Vector3 player,
    float deltaTime,
    bool furniture,
    bool avoidPlayer)
{
    private bool ClearsPlayer(Vector3 to) => !avoidPlayer || NpcMotion.ClearsPlayer(here, to, player);

    private const float Radius = NpcDetour.BodyRadius;
    private readonly float distance = MathF.Min(.045f, 1.35f * deltaTime);
    private bool failed;

    private bool TryStep(Vector3 dir, float length, float free, out ContactStep step, out Vector3 contact)
    {
        step = default;
        contact = default;
        var end = here + dir * length;
        if (!ClearsPlayer(end) ||
            (furniture && !NpcHousing.LeavesOverlaps(here, end))) return false;

        var scene = world as NpcCollisionWorld;
        if (scene != null && free < Radius && !scene.ClearLeadingEdge(here, dir, length, out contact))
            return false;
        // 站位容差可能让贴墙肩线从墙内发射。仅旧重叠的探针内收 0.1 mm，
        // 新占用的前缘和家具仍按全宽扫掠，落点仍按原净空复核。
        var probe = NpcDetour.Probe(here, dir, length) with { BodyRadius = free < Radius ? free - .0001f : Radius };
        if (!planner.TryStep(probe, out var feet))
        {
            failed = planner.QueryFailed;
            return false;
        }
        var next = feet.Vector();
        float rise = next.Y - here.Y;
        if (MathF.Abs(rise) > .08f || !ClearsPlayer(next) ||
            (furniture && !NpcHousing.LeavesOverlaps(here, next))) return false;
        if (scene != null && free < Radius && !scene.ClearFurnitureExit(here, dir, length, rise, out contact))
            return false;
        step = new(next, dir, length);
        return true;
    }

    // 近墙方向由脚下接触决定，玩家只参与间距检查。按距离平方倒数加权，
    // 避免远处柱角把近墙法线拉偏，尤其是墙不与世界坐标轴对齐时。
    private Vector3 WallNormal(float blocked)
    {
        const float range = .26f;
        var waist = here + Vector3.UnitY * .85f;
        var away = Vector3.Zero;
        for (int i = 0; i < 16; ++i)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.Tau / 16);
            var ray = new Vector3(sin, 0, cos);
            var wall = world.Raycast(waist, ray, range, CollisionLayer.Geometry);
            var item = world.Raycast(waist, ray, range, CollisionLayer.Furniture);
            var gap = Math.Min(wall ?? range, item ?? range);
            if (!(gap > 0) || !float.IsFinite(gap)) return default;
            away -= ray * ((range - gap) / (gap * gap));
        }
        if (away.LengthSquared() < 1e-9f && world is NpcCollisionWorld room)
            away = room.RimEscape(here, blocked);
        return away.LengthSquared() > 1e-9f ? Vector3.Normalize(away) : default;
    }

    internal ContactResult WallStep(out ContactStep step)
    {
        step = default;
        const float minimum = .001f;
        // 估算圆内若身体已能站稳，交由圆周退让。额外的 1 mm 墙距
        // 只用于普通起步，避免把沿墙可走的方向误判为必须继续退墙。
        float free = minimum, blocked = furniture ? Radius : Radius + minimum;
        if (world.CanStand(here, blocked) || !world.CanStand(here, minimum)) return ContactResult.Clear;
        for (int i = 0; i < 10; i++)
        {
            float r = (free + blocked) * .5f;
            if (world.CanStand(here, r)) free = r;
            else blocked = r;
        }
        var normal = WallNormal(blocked);
        if (normal == Vector3.Zero) return ContactResult.Retry;
        if (!ClearsPlayer(here + normal * distance))
        {
            // 被玩家和墙夹住时，沿玩家圆周切向走，墙距不能减少。
            var tangent = Vector3.Normalize((here - player).Flat().Right());
            if (Vector3.Dot(tangent, normal) < 0) tangent = -tangent;
            for (int i = 0; i < 2; ++i, tangent = -tangent)
            {
                if (TryStep(tangent, distance, free, out step, out _) &&
                    world.CanStand(step.Position, free) &&
                    (step.Position - player).Flat().LengthSquared() > (here - player).Flat().LengthSquared())
                    return ContactResult.Moved;
                if (failed) return ContactResult.Failed;
            }
            return ContactResult.Retry;
        }

        var length = distance;
        for (int attempt = 0; attempt < 4; ++attempt, length *= .5f)
        {
            if (TryStep(normal, length, free, out step, out var contact) && world.CanStand(step.Position, blocked))
                return ContactResult.Moved;
            if (failed) return ContactResult.Failed;
            if (attempt != 0 || contact.LengthSquared() < 1e-9f) continue;

            // 柱角几乎正对退墙方向时，固定转角会挤进另一面墙。
            // 两个外法向的平分线可同时远离后墙和柱角。仍需全宽扫掠且净空增大。
            var exit = normal - Vector3.Normalize(contact);
            if (exit.LengthSquared() < 1e-8f) continue;
            if (TryStep(Vector3.Normalize(exit), length, free, out step, out _) &&
                world.CanStand(step.Position, blocked)) return ContactResult.Moved;
            if (failed) return ContactResult.Failed;
        }
        return ContactResult.Retry;
    }

    internal ContactResult FurnitureStep(Vector3 desired, Vector3 away, Vector3 tangent, out ContactStep step)
    {
        step = default;
        if (away.LengthSquared() < 1e-8f) away = desired;
        away = away.LengthSquared() > 1e-8f ? Vector3.Normalize(away) : Vector3.UnitZ;
        var hasTangent = tangent.LengthSquared() > 1e-8f;
        if (hasTangent)
        {
            tangent = Vector3.Normalize(tangent);
            if (Vector3.Dot(tangent, desired) < 0) tangent = -tangent;
        }
        for (int i = 0; i < (hasTangent ? 10 : 8); ++i)
        {
            var dir = i == 8 ? tangent : -tangent;
            if (i < 8)
            {
                var turn = (i + 1) / 2 * (i % 2 == 0 ? 1 : -1);
                var (sin, cos) = MathF.SinCos(turn * MathF.PI / 4);
                dir = away * cos + away.Right() * sin;
            }
            if (TryStep(dir, distance, Radius, out step, out _)) return ContactResult.Moved;
            if (failed) return ContactResult.Failed;
        }
        return ContactResult.Retry;
    }
}
