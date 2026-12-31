using System.Numerics;
using PirtenHandoff;

namespace SmartNpc.Core;

/// <summary>仅在跟随直路因地面不连续受阻时使用。绕行、游荡和重召唤仍使用严格的落脚检测。</summary>
internal static class FollowTerrain
{
    private const float Radius = NpcDetour.BodyRadius;

    internal static bool OnFurniture(NpcCollisionWorld scene, Vector3 point, float height)
    {
        if (scene.SolidProbe is not { } probe) return false;
        var y = NpcGround.SolidFloor(point, scene.PlayerFloorY, probe, out var furniture);
        return furniture && MathF.Abs(y - height) < .01f;
    }

    // 中心还在下层时，前缘可能已经碰到台沿。下台时要等身体后缘离开，
    // 否则下一帧的腰圈会从台内穿出。只接受真实家具面，不凭玩家高度抬脚。
    internal static float EdgeSupport(ICollisionWorld world, Vector3 end, Vector3 direction, float floor)
    {
        if (world is not NpcCollisionWorld { SolidProbe: { } probe } scene) return float.NaN;
        if (!float.IsFinite(floor)) return float.NaN;
        // 斜向靠近时先碰到台沿的可能是肩侧。外切八边形覆盖腰圈及两肩。
        var front = direction * (Radius * 1.083f);
        var side = front.Right();
        foreach (var offset in (ReadOnlySpan<Vector3>)[front, (front+side)*.707107f, (front-side)*.707107f,
            -front, (-front+side)*.707107f, (-front-side)*.707107f, side, -side])
        {
            var sample = end + offset;
            var y = NpcGround.SolidFloor(sample, scene.PlayerFloorY, probe, out var furniture);
            if (!furniture || y <= floor + AvoidancePlanner.StepLimit) continue;
            if (MathF.Abs(y - end.Y) < .08f) return y;
            if (Vector3.Dot(offset, direction) > .001f
                && AvoidancePlanner.WithinStep(scene.GroundHeight((sample + direction * .12f) with { Y = y }), y))
                return y;
        }
        return float.NaN;
    }

    // 从玩家所在高度再查一次高台。正常采样有值时优先沿脚下的地面走，避免吸到上层。
    internal static float Height(ICollisionWorld world, Vector3 point, float playerY)
    {
        var y = world.GroundHeight(point);
        if (!float.IsFinite(y) && playerY > point.Y)
            y = world.GroundHeight(point with { Y = playerY });
        return y;
    }

    internal static bool TryCross(ICollisionWorld world, Vector3 from, Vector3 direction, float step,
        float playerY, float limit, bool crossing, out float height)
    {
        height = from.Y;
        if (step <= 0) return false;
        // 从已知地面进入缺口后才允许连续无地面。刚召唤时整个场景尚未就绪仍等待加载。
        if (!crossing && !AvoidancePlanner.WithinStep(world.GroundHeight(from), from.Y)) return false;
        var side = direction.Right() * Radius;
        int count = (int)MathF.Ceiling(step / .2f);
        var previous = from;
        for (int i = 1; i <= count + 1; ++i)
        {
            var distance = i <= count ? step * i / count : step + Radius;
            var point = from + direction * distance;
            var y = Height(world, point, playerY);
            var missing = !float.IsFinite(y);
            if (!missing && !AvoidancePlanner.WithinStep(y, from.Y) && MathF.Abs(y - from.Y) > limit)
                return false;
            // 三条水平射线可能恰好分居薄顶板的上下。逐段复核竖向净空。
            // 跨上家具还需要前方有连续踏面，不能因为栏杆顶与玩家等高就翻过栏杆。
            if (!missing && world is NpcCollisionWorld { SolidProbe: not null } room)
            {
                var landing = point with { Y = y };
                if (!room.CanPass(landing, Radius)) return false;
                if (y > previous.Y + AvoidancePlanner.StepLimit && OnFurniture(room, point, y)
                    && !AvoidancePlanner.WithinStep(room.GroundHeight(landing + direction * .12f), y))
                    return false;
                if (i <= count)
                {
                    var edge = EdgeSupport(room, point, direction, y);
                    if (edge > from.Y + limit) return false;
                    if (edge > y) y = edge;
                }
            }
            if (i == count) height = missing ? playerY : y;

            // 台阶立面在较高踏面以下。只放宽地形落差，不借缺口直接穿过墙、栏杆和家具。
            // 缺地时玩家高度仅用于插值，不能在玩家头顶或脚下几米处检查当前身体。
            if (missing) y = from.Y;
            var start = previous with { Y = MathF.Max(previous.Y, y) };
            var length = (point - previous).Flat().Length();
            if (!world.ClearBody(start, direction, length, start.Y, Radius)
                || !world.ClearInterior(start, direction, length, Radius)) return false;
            for (int lane = -1; lane <= 1; ++lane)
            foreach (var h in (ReadOnlySpan<float>)[.16f, .85f, 1.6f])
            {
                var origin = start + side * lane + Vector3.UnitY * h;
                if (world.SweepRaycast(origin, direction, length, CollisionLayer.Geometry) != null ||
                    world.SweepRaycast(origin, direction, length, CollisionLayer.Furniture) != null)
                    return false;
            }
            previous = point with { Y = y };
        }
        return true;
    }
}
