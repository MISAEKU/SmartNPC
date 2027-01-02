using Dalamud.Plugin.Services;

namespace SmartNpc.Core;

/// <summary>玩家活动只采样一次。休息计时、姿势和行为状态由各自的 NPC 持有。</summary>
internal sealed class NpcAfkRest
{
    internal bool Active { get; private set; }
    internal bool Manual { get; private set; }
    internal bool Automatic => Active && !Manual;
    private float _idle, _timeout, _retry;
    private ushort _row, _loop;
    private bool _wasEnabled;
    private float _nearestGap = float.PositiveInfinity;

    // 换区、销毁时只清托管状态。不要通过可能已经失效的地址清动画。
    internal void Reset(NpcBehavior? behaviour = null)
    {
        if (Active && behaviour != null) behaviour.Enabled = _wasEnabled;
        Active = Manual = false;
        _idle = _timeout = _retry = 0;
        _row = _loop = 0;
        _nearestGap = float.PositiveInfinity;
    }

    internal void Update(bool activity, float delta, bool enabled, float timeout,
        NpcMotion motion, NpcBehavior behaviour, NpcBrain brain, NpcAnimator animator, float playerDistance)
    {
        // 原地等待不受活动或距离影响。避免自动挂机坐姿吞掉返回时的应答。
        if (motion.WaitingHere)
        {
            Reset(behaviour);
            return;
        }

        // 主动歇息由玩家与本槽的水平距离决定，不消费挂机计时或玩家活动。
        if (brain.Resting)
        {
            // 宽队形入座时可能已在半径外。等玩家继续拉远才起身，走近后恢复正常阈值。
            if (float.IsFinite(playerDistance)) _nearestGap = Math.Min(_nearestGap, playerDistance);
            var radius = behaviour.FollowAgainDistance;
            var limit = _nearestGap > radius ? _nearestGap + .05f : radius;
            if (float.IsFinite(playerDistance) && playerDistance > limit)
                brain.EndRest();
            else
            {
                motion.CancelCall();
                if (!Active) Sit(behaviour, animator);
                Manual = true;
                return;
            }
        }
        if (Manual) Reset(behaviour);

        // 道别期间不触发自动挂机，已坐下的伙伴可以坐着告别。
        if (brain.Leaving)
        {
            Reset(behaviour);
            return;
        }

        // 关闭、修改等待时间、外部接管都结束当前休息。释放后要重新计时。
        if (!enabled || activity || motion.Calling || _timeout != timeout || animator.ExternalTakeover
            || motion.ExternallyMoved || motion.Actor.Selected || motion.Actor.Anchored)
        {
            if (Active) brain.CancelSpeaking();
            Reset(behaviour);
            _timeout = timeout;
            return;
        }

        if (Active || animator.Frozen) return;
        _idle += delta;
        if (_idle < timeout || motion.IsJumping) return;

        brain.CancelSpeaking();
        Sit(behaviour, animator);
    }

    private void Sit(NpcBehavior behaviour, NpcAnimator animator)
    {
        Active = true;
        _wasEnabled = behaviour.Enabled;
        behaviour.Enabled = false;
        _row = animator.FindEmoteRow("坐下到地上", "地面坐下", "坐在地上", "坐下");
        if (_row != 0) _loop = animator.EmoteLoopTimelineOf(_row);
    }

    // 运动层已确认当帧控制权及步态，再碰坐姿。首轮 3 秒后复核，之后每 2 秒复核。
    internal void ApplyPose(NpcAnimator animator, float delta, IPluginLog log, int slot)
    {
        animator.ManualSit = Manual;
        if (animator.ExternalTakeover || animator.Frozen) return;
        if (!Active)
        {
            animator.ExitAfkSit();
            return;
        }
        if (animator.IsWalking) return;
        bool first = _retry == 0;
        if (!first && (_retry -= delta) > 0) return;
        _retry = first ? 3f : 2f;
        if (_row == 0 || _loop == 0)
        {
            if (first) log.Warning("[SmartNpc] 槽 {0} 未找到坐姿，保持停步。", slot);
            return;
        }
        if (!animator.AfkSitActive || !animator.PoseLoopActive)
            animator.EnterAfkSit(_row, _loop);
    }
}
