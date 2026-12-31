using System.Numerics;
using PirtenHandoff;

namespace SmartNpc.Core;

/// <summary>绕行无解后的越障。Barrier 为本次需要跨过的障碍到起跳点的距离。</summary>
internal readonly record struct ObstacleJump(Vector3 Start, Vector3 Direction, float Distance, float Barrier)
{
    internal const float DetourTimeout = 3f;
    internal const float DetourTeleportSeconds = 13f;
    internal const float MaxDetourLength = 15f;
    internal const int Attempts = 3;
    internal const float Reach = 3.6f;
    internal const float Duration = .8f;
    internal const float Peak = 1.4f;
    internal const float Minimum = 1f, Maximum = 1.2f;

    // 沿身体宽度采样。下界要打中挡路的同一面，上界上方要通畅。
    // 将两个端点各向外推一个浮点单位，兼容包含/排除顶面的两种射线实现。
    internal static bool TryBarrier(ICollisionWorld world, Vector3 feet, Vector3 dir, float reach, out float barrier)
    {
        barrier = float.PositiveInfinity;
        var side = dir.Right() * NpcDetour.BodyRadius;
        var low = MathF.BitDecrement(feet.Y + Minimum);
        var high = MathF.BitIncrement(feet.Y + Maximum);
        for (int i = -1; i <= 1; i++)
        foreach (var layer in (ReadOnlySpan<CollisionLayer>)[CollisionLayer.Geometry, CollisionLayer.Furniture])
        {
            var origin = feet + side * i;
            float? Hit(float y) => world.Raycast(origin with { Y = y }, dir, reach, layer);
            if (Hit(high) != null) return false;
            var lower = Hit(low);
            var waist = Hit(feet.Y + .85f);
            var foot = Hit(feet.Y + .16f);
            if (lower == null && waist == null && foot == null) continue;
            if (lower is not float d || !float.IsFinite(d) || d < 0 || d > reach ||
                waist is float w && !(MathF.Abs(w - d) <= .05f) ||
                foot is float f && !(MathF.Abs(f - d) <= .05f)) return false;
            barrier = MathF.Min(barrier, d);
        }
        return float.IsFinite(barrier);
    }

    // 半正弦，0.4 秒到达峰顶。近目标仍以剩余距离限幅。
    internal Vector3 Step(Vector3 current, float previous, float t)
    {
        var lift = t >= 1f ? 0f : Peak * MathF.Sin(MathF.PI * t);
        return (current + Direction * (Distance * (t - previous))) with { Y = Start.Y + lift };
    }

    // 只检测这一帧脚和腰向前是否碰墙，不向上、向下探测，也不预扫后续轨迹。
    internal bool HitsWall(ICollisionWorld world, Vector3 from, Vector3 to)
    {
        const float radius = NpcDetour.BodyRadius;
        var step = (to - from).Flat().Length();
        var side = Direction.Right() * radius;
        for (int i = -1; i <= 1; i++)
        foreach (var h in (ReadOnlySpan<float>)[.08f, .85f])
        {
            var origin = from + side * i + Vector3.UnitY * h;
            if (world.Raycast(origin, Direction, step + radius, CollisionLayer.Geometry) != null ||
                world.Raycast(origin, Direction, step + radius, CollisionLayer.Furniture) != null)
                return true;
        }
        return false;
    }
}
