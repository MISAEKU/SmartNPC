namespace SmartNpc.Core;

public sealed unsafe partial class NpcBrain
{
    internal void UpdateMood(NpcMotion motion, uint zone, float distance, float height, float delta,
        bool afk, bool recovering)
    {
        if (recovering || !CanControl(motion))
        {
            Mood.PauseControl(recovering);
            return;
        }

        var weather = NpcEnvironment.SocialWeatherId == 0 ? NpcLines.Weather.未知 : NpcEnvironment.Weather;
        Mood.SetActivity(CurrentPersona, motion.IsMoving, afk,
            animator.AfkSitActive && animator.PoseLoopActive && !animator.IsWalking, NpcEnvironment.MoodNight);
        Mood.Sample(zone, weather, NpcEnvironment.MoodDusk, distance, height, delta, afk);
    }

    private void NotifyMoodInteraction(NpcMoodState.MoodEvent kind = NpcMoodState.MoodEvent.有效陪伴)
    {
        if (animator is not { Frozen: true } and not { ExternalTakeover: true })
            Mood.NotifyInteraction(kind);
    }

    // 不给待机动作增加任何触发点，仍由原来的人格小动作计时器决定何时尝试。
    internal NpcMoodState.Tendency IdleTendency
        => Mood.Active ? Mood.CurrentTendency : NpcMoodState.Tendency.平静;
}
