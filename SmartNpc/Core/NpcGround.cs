using System.Numerics;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;

namespace SmartNpc.Core;

/// <summary>站立、跟随、落地和召唤使用同一套移动层材质判定。所有高度都在本次 XZ 探测。</summary>
internal static class NpcGround
{
    internal const int Pointer = 0x4000;
    internal const int Body = 0x2000;
    private const float DownRange = 20f;
    private const float FurnitureStepUp = .8f;

    // 规划和落脚复检必须查询本次的 XZ，绝不读取其它槽位上一次的高度。
    internal static float SampleFloor(Vector3 feet, NpcCollisionWorld world)
    {
        var y = FloorAt(feet, world);
        // 住宅地板缝隙下可能仍能命中很远的地形。只在没有命中或落差
        // 超出单步高度时复核。若两侧没有足够支撑，保留原来的落差。
        if (float.IsFinite(y) && y >= feet.Y - .4001f) return y;

        // 直线或肩线擦过地砖接缝时，中心射线会漏到下层。同一根射线
        // 下一帧还会落在同一处。先看近邻，再沿六条斜线查接缝两边。
        // 每圈至少两组独立对向点支撑同一平面，单侧悬崖和上下层均不能拼接。
        var near = SupportedHeight(feet, world,
            [new(.015f,0,0), new(0,0,.015f), new(.01f,0,.01f), new(.01f,0,-.01f)]);
        if (float.IsFinite(near)) return near;
        var across = SupportedHeight(feet, world,
            [new(.03f,0,.03f), new(.03f,0,-.03f), new(.014f,0,.041f), new(.014f,0,-.041f),
             new(.041f,0,.014f), new(.041f,0,-.014f)]);
        return float.IsFinite(across) ? across : y;
    }

    private static float SupportedHeight(Vector3 feet, NpcCollisionWorld world, ReadOnlySpan<Vector3> offsets)
    {
        float candidate = float.NaN;
        foreach (var offset in offsets)
        {
            var a = FloorAt(feet + offset, world);
            if (!float.IsFinite(a) || MathF.Abs(a - feet.Y) > .10f) continue;
            var b = FloorAt(feet - offset, world);
            if (!float.IsFinite(b) || MathF.Abs(a - b) > .025f) continue;
            var mid = (a + b) * .5f;
            if (MathF.Abs(mid - candidate) <= .015f) return (mid + candidate) * .5f;
            candidate = mid;
        }
        return float.NaN;
    }

    private static float FloorAt(Vector3 feet, NpcCollisionWorld world)
    {
        var y = world.SolidProbe is { } probe
            ? SolidFloor(feet, world.PlayerFloorY, probe, out _)
            : world.DistanceFloor(feet, NpcCollisionWorld.Movement);
        if (!world.HousingActive) return y;

        // 住宅的室内地板可能只在辅助层。保留旧层和没有实体的模型顶面兜底。
        var extra = world.DistanceFloor(feet, NpcCollisionWorld.Furniture);
        if (extra <= feet.Y + FurnitureStepUp && (!float.IsFinite(y) || extra > y)) y = extra;
        var box = NpcHousing.TopSurfaceAt(feet.X, feet.Z, feet.Y, feet.Y + FurnitureStepUp);
        return float.IsFinite(box) && (!float.IsFinite(y) || box > y) ? box : y;
    }

    // 移动层包含两类命中。桌面等仅有角色碰撞的物件需要有足够平的支撑面，
    // 并且脚能迈上或玩家正处于该高度。向下继续寻找，不能让横梁遮掉下层地板。
    internal static float SolidFloor(Vector3 feet, float playerY, Func<Vector3, Vector3, float, RaycastHit?> probe,
        out bool furniture)
    {
        furniture = false;
        var start = feet + Vector3.UnitY * 1.4f;
        var bottom = feet.Y - DownRange;
        for (var remaining = 9; remaining > 0 && start.Y > bottom; remaining--)
        {
            if (probe(start, -Vector3.UnitY, start.Y - bottom) is not { } hit) break;
            var y = hit.Point.Y;
            if (!float.IsFinite(y) || y > start.Y + .001f || y < bottom - .001f)
                throw new CollisionUnavailableException("Invalid surface height");
            var material = hit.Material;
            // 部分庭具同时带有两种标记。先判断脚下或玩家同高的实体面，
            // 否则站上去以后会丢失边缘支撑。双标记也可作为普通台阶，不能借
            // 可点选标记绕过高柜和侧面的限制。仅有地形标记时沿用原高度上限。
            var terrain = (material & Pointer) != 0;
            var solid = (material & Body) != 0;
            var step = terrain ? PirtenHandoff.AvoidancePlanner.StepLimit : .3001f;
            if (solid && (terrain || ((material & 31) != 0x11 && (material & 0x410) != 0x410))
                && (y <= feet.Y + step || MathF.Abs(y - playerY) <= .3501f)
                && SupportsFeet(hit))
            {
                furniture = true;
                return y;
            }
            if (!solid && terrain && y <= feet.Y + FurnitureStepUp + .01f) return y;
            start.Y = MathF.Min(start.Y, y) - .02f;
        }
        return float.NaN;
    }

    private static bool SupportsFeet(in RaycastHit hit)
    {
        Vector3 normal = hit.Normal;
        if (normal.LengthSquared() < .25f)
            normal = Vector3.Cross((Vector3)hit.V2 - hit.V1, (Vector3)hit.V3 - hit.V1);
        var squared = normal.LengthSquared();
        return float.IsFinite(squared) && squared > 1e-10f && normal.Y * normal.Y >= .36f * squared;
    }

    public static float Resolve(float x, float z, float fallback)
    {
        try
        {
            var y = NpcCollisionWorld.Instance.GroundHeight(new(x, fallback, z));
            if (float.IsFinite(y)) return y;
        }
        catch (CollisionUnavailableException) { }
        return fallback;
    }
}
