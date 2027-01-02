using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using PirtenHandoff;

namespace SmartNpc.Core;

public sealed unsafe partial class NpcMotion
{
    private const float CallDistance = .6f;
    private const float CallArrival = .01f;

    // 每个实例只接收自己的呼唤。重复点击覆盖旧请求，换区、接管和销毁不保留请求。
    private sealed class CallOrder
    {
        internal bool? Teleport;
        internal float Elapsed, Retry, Hold;
        internal Vector3 Player, Destination;
        internal float Rotation;
        internal bool HasDestination;
    }

    private CallOrder? _call;
    internal bool Calling => _call != null;
    internal bool FacingCaller => _call is { Hold: > 0f };

    internal void CancelCall() => _call = null;

    internal void RequestCall()
    {
        if (!WaitingHere && !ExternallyMoved && !Actor.Selected && !Actor.Anchored)
            _call = new CallOrder();
    }

    // 与常规跟随相同，以玩家和 NPC 的水平距离判定。只在首次有效帧判断一次。
    // 玩家转身或走动时可以重新计算前方站位，但步行途中不会变成瞬移。
    private void AdvanceCall(CallOrder order, NpcHandle npc, GameObject* go, Vector3 current,
        NpcAnimator animator, float dt)
    {
        npc.NeedsTeleport = false;
        if (!PlayerPosition.Dto().Valid() || !float.IsFinite(PlayerRotation) || animator.Frozen)
        {
            Halt(false);
            _call = null;
            return;
        }

        if (order.Teleport == null)
        {
            order.Teleport = (current - PlayerPosition).Flat().LengthSquared() > 100f;
            animator.ExitAfkSit();
            if (animator.IsBusy) animator.Stop();
            Halt(false);
            CancelRecovery();
            ResetObstruction();
            _planner.Reset();
            _detour.Reset();
            _guide.Reset();
            _watchdogTime = _wallRetry = 0;
            _secondarySeconds = 0;
            _crossingGap = _settlingFeet = false;
        }

        Paused = false;
        if (order.Hold > 0)
        {
            // 短暂停留供玩家交互，玩家离开时立即交还普通行为。
            if ((order.Hold -= dt) <= 0 || Vector3.DistanceSquared(PlayerPosition, order.Player) > .36f)
            {
                _call = null;
                Halt(false);
                return;
            }
            if (animator.CanTurnInPlace) FacePoint(npc, current, PlayerPosition, dt);
            return;
        }

        if ((order.Elapsed += dt) > 20f)
        {
            Halt(false);
            _detour.Reset();
            _call = null;
            _navigation = "呼唤结束，未能到达玩家前方";
            return;
        }

        order.Retry -= dt;
        var nearGoal = order.HasDestination && (order.Destination - current).Flat().LengthSquared() < .04f;
        if (order.Retry <= 0 || nearGoal && (order.Player != PlayerPosition || order.Rotation != PlayerRotation)
            || Vector3.DistanceSquared(PlayerPosition, order.Player) > .04f
            || MathF.Abs(NormalizeAngle(PlayerRotation - order.Rotation)) > .1f)
        {
            order.Player = PlayerPosition;
            order.Rotation = PlayerRotation;
            order.Retry = .25f;
            order.HasDestination = TryCallDestination(out order.Destination);
        }
        if (!order.HasDestination)
        {
            Halt(_planner.QueryFailed);
            _navigation = "等待前方安全落点";
            return;
        }

        var point = order.Destination;
        if (order.Teleport == true)
        {
            var back = PlayerPosition - point;
            _restYaw = CurrentRotation = npc.DesiredRotation = MathF.Atan2(back.X, back.Z);
            MoveTo(npc, point, CurrentRotation);
        }
        else if ((point - current).Flat().LengthSquared() > CallArrival * CallArrival)
        {
            // 使用与游荡相同的局部步行和避障规则，不启动跟随的距离、卡住或越障回出生点逻辑。
            var goal = new MoveGoal(point, Gait.行走, point.Y, .7f, 0f) { IsRoam = true };
            UpdateCore(npc, go, current, goal, CurrentRotation, dt, animator);
            return;
        }
        else if (MathF.Abs(point.Y - current.Y) > .5f)
        {
            Halt(false);
            _navigation = "前方高度不可达";
            return;
        }

        Halt(false);
        _detour.Reset();
        order.Hold = 5f;
        order.Player = PlayerPosition;
        if (order.Teleport == false)
        {
            // 收齐最后一厘米的水平误差，脚下高度仍由步行贴地逻辑决定。
            var end = point with { Y = current.Y };
            if (end != current) MoveTo(npc, end, CurrentRotation);
            if (animator.CanTurnInPlace) FacePoint(npc, end, PlayerPosition, dt);
        }
    }

    private bool TryCallDestination(out Vector3 landing)
    {
        var front = new Vector3(MathF.Sin(PlayerRotation), 0, MathF.Cos(PlayerRotation));
        // 只接受正前方 0.6 米的安全落点，受阻时等待重试。
        if (_planner.TryStep(NpcDetour.Probe(PlayerPosition, front, CallDistance), out var feet)
            && MathF.Abs(feet.Y - PlayerPosition.Y) <= .8f)
        {
            landing = feet.Vector();
            return true;
        }
        landing = default;
        return false;
    }

    private void FacePoint(NpcHandle npc, Vector3 current, Vector3 target, float dt)
    {
        var back = target - current;
        RotateTowards(npc, MathF.Atan2(back.X, back.Z), dt, Gait.站立);
        _restYaw = CurrentRotation;
        CommitFacing(npc, current);
    }
}
