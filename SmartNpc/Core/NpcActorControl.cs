using System.Numerics;

namespace SmartNpc.Core;

/// <summary>每位在场 NPC 的临时演员设置。面板只发出请求，位置和动画仍由框架帧提交。</summary>
internal sealed class NpcActorControl
{
    private Vector3 _origin;
    private float _yaw;
    internal bool Ready { get; set; }
    internal bool Selected { get; set; }
    internal bool Anchored { get; private set; }
    internal Vector3 OffsetCm;
    internal float TurnDegrees;
    internal bool LookAtPlayer;
    internal string ActionName = "";
    internal ushort Timeline;

    internal void Reset()
    {
        Selected = Anchored = LookAtPlayer = false;
        OffsetCm = default;
        TurnDegrees = 0;
        ActionName = "";
        Timeline = 0;
    }

    // 总是相对选定时的根姿态。连续拖动滑块不能累加偏移或改变轴向。
    internal (Vector3 Position, float Rotation) Target(Vector3 current, float rotation)
    {
        if (!Anchored)
        {
            _origin = current;
            _yaw = rotation;
            Anchored = true;
        }

        static float Limit(float value, float max)
            => float.IsFinite(value) ? Math.Clamp(value, -max, max) : 0f;

        var offset = new Vector3(Limit(OffsetCm.X, 300), Limit(OffsetCm.Y, 300), Limit(OffsetCm.Z, 300));
        var world = _origin + Vector3.Transform(offset * .01f, Quaternion.CreateFromAxisAngle(Vector3.UnitY, _yaw));
        var facing = MathF.IEEERemainder(_yaw + Limit(TurnDegrees, 180) * MathF.PI / 180f, MathF.Tau);
        return (world, facing);
    }
}
