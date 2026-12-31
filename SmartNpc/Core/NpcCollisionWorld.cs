using System.Numerics;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using PirtenHandoff;

namespace SmartNpc.Core;

/// <summary>主副 NPC 共用的场景适配器。原生射线只在 Framework 更新线程调用。</summary>
internal sealed class NpcCollisionWorld(
    Func<Vector3, Vector3, float, int, float?> cast, Func<bool> hasHousing) : ICollisionWorld
{
    internal static readonly NpcCollisionWorld Instance = CreateNative();
    internal static NpcCollisionWorld CreateNative() => new(NpcAvoidance.CastDistance, () => NpcHousing.Active)
        { SolidProbe = NpcAvoidance.SolidRay };
    internal Func<Vector3, Vector3, float, RaycastHit?>? SolidProbe { get; init; }
    internal float PlayerFloorY { get; set; } = float.NaN;
    private Vector3? Leaving { get; init; }
    internal NpcCollisionWorld ForExit(Vector3 feet) => new(cast, hasHousing)
        { Leaving = feet, SolidProbe = SolidProbe, PlayerFloorY = PlayerFloorY };

    internal const int Movement = 1;
    internal const int Furniture = 2 | 8;
    internal const int Indoor = Movement | Furniture;
    internal bool HousingActive => hasHousing();
    // 住宅区道路上的 2|8 命中不一定阻挡玩家。室外只用游戏移动层检测墙体，
    // 庭具仍检查扫描到的实体范围，向下寻找桥面、地板也仍可用 2|8。
    internal int BodyMask => HousingActive && !NpcHousing.Outdoor ? Indoor : Movement;

    public float? Raycast(Vector3 origin, Vector3 direction, float length, CollisionLayer layer)
        => CastRay(origin, direction, length, layer, includeEstimated: true);

    // 步行时 ClearBody 已按每段真实地面扫过估算圆。合并的水平射线
    // 若再按起点高度检查一次，下坡时会把已经离开的楼层当成墙。
    public float? SweepRaycast(Vector3 origin, Vector3 direction, float length, CollisionLayer layer)
        => CastRay(origin, direction, length, layer, includeEstimated: false);

    private float? CastRay(Vector3 origin, Vector3 direction, float length, CollisionLayer layer, bool includeEstimated)
    {
        if (layer == CollisionLayer.Geometry) return cast(origin, direction, length, Movement);
        if (!HousingActive) return null;
        var hit = NpcHousing.Outdoor ? null : cast(origin, direction, length, Furniture);
        var item = NpcHousing.TraceSegment(origin, direction, length, 0, Leaving, includeEstimated);
        return item <= length && (hit is null || item < hit) ? item : hit;
    }

    internal float DistanceFloor(Vector3 feet, int mask)
    {
        var from = feet + Vector3.UnitY * .81f;
        return cast(from, -Vector3.UnitY, 20, mask) is { } d ? from.Y - d : float.NaN;
    }

    public float GroundHeight(Vector3 point) => NpcGround.SampleFloor(point, this);

    internal bool AirClear(Vector3 from, Vector3 direction, float step, float rise)
    {
        var solid = BodyMask;
        if (HousingActive && NpcHousing.Outdoor &&
            NpcHousing.BlocksBody(from, direction, step, NpcDetour.BodyRadius, Leaving, rise)) return false;
        var side = direction.Right() * 0.25f;
        for (int i = -1; i <= 1; i++)
        {
            var at = from + i * side;
            foreach (var h in (ReadOnlySpan<float>)[0.16f, 0.85f, 1.6f])
                if (cast(at + Vector3.UnitY * h, direction, step + 0.25f, solid) != null)
                    return false;
        }
        return rise <= 0 || cast(from + Vector3.UnitY * 1.6f, Vector3.UnitY, rise + 0.12f, solid) == null;
    }

    public bool CanPass(Vector3 feet, float radius)
        => cast(feet + Vector3.UnitY * .08f, Vector3.UnitY, 1.65f, BodyMask) == null;

    // 细柱可能整个落在中心线与肩线之间。长边补齐腰高纵向采样，
    // 25 cm 半径时每 2.5 cm 一根。短步保留末端腰圈，不重复扫描内部。
    private const int Lanes = 10;
    public bool ClearBody(Vector3 start, Vector3 direction, float distance, float endY, float radius)
        => !HousingActive || !NpcHousing.BlocksBody(start, direction, distance, radius, Leaving, rise: endY - start.Y);

    public bool ClearInterior(Vector3 feet, Vector3 direction, float distance, float radius)
    {
        var solid = BodyMask;
        if (distance <= .1f) return true;
        var side = direction.Right() * (radius / Lanes);
        var waist = feet + Vector3.UnitY * .85f;
        for (int i = 1 - Lanes; i < Lanes; i++)
        {
            if (i == 0) continue;
            var p = waist + side * i;
            if (cast(p, direction, distance, solid) != null) return false;
        }
        return true;
    }

    // 腰部外切十六边形，半径 25 cm 时顶点多出不到 5 mm。方向固定在
    // 世界坐标上，转向不会改变站位。只在落点封口，沿途由两肩连续扫掠。
    private static readonly (Vector3 Start, Vector3 Direction)[] Rim = BuildRim();
    private static readonly float Edge = 2 * MathF.Tan(MathF.PI / 16);

    private static (Vector3, Vector3)[] BuildRim()
    {
        var edges = new (Vector3, Vector3)[16];
        for (var i = 0; i < edges.Length; i++)
        {
            var (x, z) = MathF.SinCos(i * MathF.Tau / edges.Length);
            var normal = new Vector3(x, 0, z);
            var along = normal.Right();
            edges[i] = (normal - along * MathF.Tan(MathF.PI / edges.Length), along);
        }
        return edges;
    }

    // 预计算单位圆平行弦，覆盖完全落在外圈内部、会漏过径向射线的细柱。
    private static readonly (float X, float Half)[] Chords = Enumerable.Range(1 - Lanes, 2 * Lanes - 1)
        .Select(i => (float)i / Lanes).Select(x => (x, MathF.Sqrt(1 - x * x))).ToArray();

    // 两根径向射线之间可能只有一截柱角擦到腰圈。复用最小受阻外圈，
    // 从实际接触点计算退让方向，仍需通过地面、玩家距离和落脚复检。
    internal Vector3 RimEscape(Vector3 feet, float radius)
    {
        var waist = feet + Vector3.UnitY * .85f;
        var away = HousingActive ? NpcHousing.BoxEscape(feet, radius) : Vector3.Zero;
        if (away.LengthSquared() > 1e-9f) return away;
        foreach (var (offset, direction) in Rim)
        {
            var start = waist + offset * radius;
            var geometry = Raycast(start, direction, radius * Edge, CollisionLayer.Geometry);
            var item = Raycast(start, direction, radius * Edge, CollisionLayer.Furniture);
            var hit = Math.Min(geometry ?? float.MaxValue, item ?? float.MaxValue);
            if (hit <= radius * Edge) away -= offset * radius + direction * hit;
        }
        return away;
    }

    // 退让最多 4.5 cm。平行弦之间和两肩外侧仍可能漏掉柱角，给落点
    // 的前半圆加外切边。32 边形的外扩量在 25 cm 半径下小于 1.21 mm。
    private static readonly (float X, float Z)[] FrontNormals = Enumerable.Range(-7, 15)
        .Select(i => MathF.SinCos(i * MathF.PI / 16)).ToArray();
    private static readonly float HalfEdge = NpcDetour.BodyRadius * MathF.Tan(MathF.PI / 32);

    // 只在贴墙起步时使用。返回相对原中心的接触点，保留近正前方柱角的
    // 方位，供运动层在退墙方向和障碍切线之间选步。
    internal bool ClearLeadingEdge(Vector3 feet, Vector3 direction, float step, out Vector3 contact)
    {
        // 远离原点时，落点和射线起点各有一次浮点舍入。前缘向外补两格，
        // 原有重叠仍用真实半径判定，避免把新碰到的门角当作旧接触。
        var scale = Math.Max(Math.Abs(feet.X), Math.Abs(feet.Z));
        var radius = NpcDetour.BodyRadius + 2 * (MathF.BitIncrement(scale) - scale);
        var side = direction.Right();
        var solid = BodyMask;
        var travel = direction * step;

        // 先查正前方，封路时无需逐条扫描两肩。
        if (Blocked(direction * radius, direction, step, out contact)) return false;
        // 两肩各保留前半条切边。后半条已由沿步长的肩线覆盖，
        // 高帧率的短步若仍扫满整条切边，会探到起点身后。
        var shoulder = side * radius;
        if (Blocked(travel - shoulder, direction, HalfEdge, out contact)) return false;
        foreach (var (x, z) in FrontNormals)
        {
            var tangent = side * z - direction * x;
            var edge = travel + (side * x + direction * z) * radius - tangent * HalfEdge;
            if (Blocked(edge, tangent, 2 * HalfEdge, out contact)) return false;
        }
        if (Blocked(travel + shoulder + direction * HalfEdge, -direction, HalfEdge, out contact)) return false;
        foreach (var (x, half) in Chords)
            if (x != 0 && Blocked((side * x + direction * half) * radius, direction, step, out contact))
                return false;
        return !Blocked(shoulder, direction, step, out contact)
            && !Blocked(-shoulder, direction, step, out contact);

        bool Blocked(Vector3 offset, Vector3 ray, float length, out Vector3 point)
        {
            foreach (var height in (ReadOnlySpan<float>)[.16f, .85f, 1.6f])
            {
                var origin = feet + Vector3.UnitY * height;
                if (cast(origin + offset, ray, length, solid) is not { } hit) continue;
                // 内角起步时外圈可能已在两面墙内。沿同一方向分别从新旧
                // 中心复测，只有原先就接触且净空未变小的方向才允许退出。
                point = offset + ray * hit;
                var radial = Vector3.Normalize(point - travel);
                if (cast(origin, radial, NpcDetour.BodyRadius, solid) is { } before && before > 0 &&
                    (cast(origin + travel, radial, radius, solid) is not { } after || after >= before - .0001f))
                    continue;

                // 落点外圈先碰到的可能是柱面外侧。步长越大，直接用它
                // 推算的侧移角度就越偏。沿该深度从中线向外再探一次，
                // 取靠近中线的边缘。此射线只修正选路，不会放行受阻步。
                var across = Vector3.Dot(point, side);
                if (MathF.Abs(across) > .0001f)
                {
                    var lateral = side * Math.Sign(across);
                    var centre = direction * (Vector3.Dot(point, direction) + .0001f);
                    if (cast(origin + centre, lateral, MathF.Abs(across), solid) is { } edge)
                        point = centre + lateral * edge;
                }
                return true;
            }
            point = default;
            return false;
        }
    }

    // 退墙前缘的原生射线只能判断当前高度。取得落点后再按完整半径
    // 扫过缓存家具，避免上坡时肩部撞到薄板，或下坡时被身后的楼层拦住。
    internal bool ClearFurnitureExit(Vector3 feet, Vector3 direction, float step, float rise, out Vector3 contact)
    {
        contact = default;
        return !HousingActive || !NpcHousing.BlocksSweep(feet, direction, step, NpcDetour.BodyRadius,
            Leaving, rise, true, out contact);
    }

    public bool CanStand(Vector3 feet, float radius) => CanLand(feet, radius, Vector3.UnitZ, 0);

    public bool CanLand(Vector3 feet, float radius, Vector3 forward, float approach)
    {
        if (!CanPass(feet, radius)) return false;
        var solid = BodyMask;
        var waist = feet + Vector3.UnitY * .85f;
        // 整段家具碰撞已经按实际地面高度检查。独立站位查询还须检查脚下圆盘。
        if (approach == 0 && HousingActive &&
            NpcHousing.BlocksBody(feet, forward, 0, radius, Leaving)) return false;
        foreach (var (offset, direction) in Rim)
            if (cast(waist + offset * radius, direction, radius * Edge, solid) != null) return false;

        // 同高长步把腰圈的平行弦向后延至本段起点，避免重复打 18 根射线。
        // 缓存家具已按整段圆盘扫过的范围统一检查。
        var side = forward.Right() * radius;
        foreach (var (x, half) in Chords)
        {
            var centre = waist + side * x;
            var front = half * radius;
            var back = Math.Max(front, approach);
            if (cast(centre - forward * back, forward, front + back, solid) != null) return false;
        }
        return true;
    }
}
