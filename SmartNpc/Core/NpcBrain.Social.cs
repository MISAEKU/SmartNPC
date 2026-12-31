namespace SmartNpc.Core;

public sealed unsafe partial class NpcBrain
{
    internal bool WeatherForSocial { get; set; }
    internal bool PhaseForSocial { get; set; }
    internal bool QuietForSocial { get; set; }
    internal bool PlayerSpoke { get; set; }
    internal SocialTopic? InteractionTopic { get; set; }
    internal bool Praised { get; set; }
    internal bool SocialPraiseEnabled { get; set; }

    // 附录只列出女性的原回应。未参与社交时以及男性角色，继续取各自的单人语料。
    private string[]? PraiseReplies(string[]? normal, bool emote)
    {
        if (!SocialPraiseEnabled || normal is not { Length: > 0 }) return normal;
        var table = emote ? NpcSocialLines.EmotePraise : NpcSocialLines.AskPraise;
        return (uint)CurrentPersona < table.Length ? table[(int)CurrentPersona] : normal;
    }

    internal bool HasSocialBalloon => BalloonEnabledOverride ?? BalloonTuning.Enabled;
    internal float SocialSeconds => Math.Clamp(BalloonSecondsOverride ?? BalloonTuning.Seconds, .5f, 30f);

    private object? _socialSpeaker;
    private long? _socialAction;
    internal bool OwnsSocialAction => _socialAction.HasValue && _socialAction == animator.ActionRevision;

    internal bool SpeakSocial(string line, object session, bool gesture)
    {
        if (!HasSocialBalloon || !TrySpeakLine(line, false, null, -1, null, session)) return false;
        if (gesture && !Resting && animator is { Frozen: false, ExternalTakeover: false, IsBusy: false, IsTurning: false })
        {
            var action = NpcGesture.Decide(CurrentPersona, line, GestureChanceOverride);
            if (action != null && animator.Play(action, NpcGesture.DurationFor(action)))
                _socialAction = animator.ActionRevision;
        }
        return true;
    }

    internal void EndSocial(object session, bool validated, bool applyCooldown)
    {
        if (_socialSpeaker == session)
        {
            _socialSpeaker = null;
            CancelSpeaking();
        }
        if (_npc is { IsAlive: true } npc) NpcBalloon.CloseFor(npc.Address, session, validated);
        if (validated && OwnsSocialAction && animator is { IsBusy: true, Frozen: false, ExternalTakeover: false })
            animator.Stop();
        _socialAction = null;
        if (applyCooldown)
            _dialogue.Evaluate(new(LineCooldownSeconds, LineCooldownMaxSeconds, false, "Social"), _elapsed);
    }
}
