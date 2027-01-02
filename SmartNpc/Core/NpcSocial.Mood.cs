using System.Numerics;

namespace SmartNpc.Core;

internal sealed partial class NpcSocial
{
    private sealed record MoodCast(int Id, NpcMoodExchanges.Exchange Script, Participant Author, List<Participant> Partners);

    private bool SameActor(Participant original, out Participant current)
    {
        current = _frame[original.Index].GetValueOrDefault();
        return current.Npc == original.Npc && current.Brain == original.Brain && current.Persona == original.Persona;
    }

    private bool MoodValid(Configuration cfg, MoodCast cast)
        => cfg.ShortTermMoodEnabled && cfg.MoodInteractionChancePercent > 0
            && SameActor(cast.Author, out var author) && author.CanParticipate && author.Brain.Mood.Active;

    private bool KeepPendingMood(Configuration cfg, MoodCast cast, Vector3 player)
    {
        if (!MoodValid(cfg, cast)) return false;
        // 退出、重召或被接管后不补播旧话。短暂的动作、转身和气泡仍可等到开场时再判断。
        for (int i = cast.Partners.Count - 1; i >= 0; --i)
            if (!SameActor(cast.Partners[i], out var p) || !p.CanParticipate || !p.NearPlayer(player))
                cast.Partners.RemoveAt(i);
        return cast.Partners.Count > 0;
    }

    // 只在直答发出的那一帧抽签一次。等气泡、等转身和后续各句均不再抽签。
    private Request? QueueMood(Configuration cfg, Participant author, int id, Vector3 player, float wait)
    {
        if (!cfg.ShortTermMoodEnabled || !author.Brain.Mood.Active || !author.NearPlayer(player)
            || cfg.MoodInteractionChancePercent <= 0 || NpcMoodExchanges.Find(id, author.Persona) is not { } script)
            return null;

        var listeners = new List<Participant>(Count - 1);
        foreach (var slot in _frame)
            if (slot is { } p && p.CanParticipate && p.NearPlayer(player) && script.Response(p.Persona) != null
                && Together(p, author))
                listeners.Add(p);
        if (listeners.Count == 0) return null;
        if (cfg.MoodInteractionChancePercent < 100 && author.Brain.LineRandom.Next(100) >= cfg.MoodInteractionChancePercent)
        {
            Status = $"心情直答 {id:000} · 本次只说直答";
            return null;
        }

        Status = $"心情直答 {id:000} · 等待伙伴接话";
        return new(SocialTopic.AskMood, _now + wait, [.. _lastBrain], Second: author.Index)
        {
            Mood = new(id, script, author, listeners)
        };
    }

    private void StartMood(Request request, MoodCast cast, Vector3 player)
    {
        if (!SameActor(cast.Author, out var author) || !Ready(author, player)) return;

        // 只从听见直答的实例中选人。同一性格取首个就绪槽，按剧本的性格总序发言。
        var partners = new List<Participant>(cast.Partners.Count);
        foreach (var original in cast.Partners)
        {
            if (!StillHere(original, player, out var p) || !Ready(p, player) || !Together(p, author)
                || partners.Any(other => other.Persona == p.Persona)) continue;
            partners.Add(p);
        }
        if (partners.Count == 0) return;

        partners.Sort((left, right) => left.Persona.CompareTo(right.Persona));
        _pending = null;
        var selected = cast with { Partners = partners };
        _active = new Conversation(partners[0], author, request with { Mood = selected }, 0, default);
        foreach (var p in partners) Look(p, author);
        Look(author, partners[0]);
        Status = $"心情直答 {cast.Id:000} · {partners.Count} 位伙伴准备接话";
    }

    private void AdvanceMood(Configuration cfg, Conversation c, MoodCast cast, Vector3 player)
    {
        // 多人可超过普通两人剧本的 20 秒。每句按该槽气泡时长等待，转身另给限时。
        if (!MoodValid(cfg, cast) || !cfg.SocialInteractions || !StillHere(cast.Author, player, out var author)
            || c.Wait < -5f)
        {
            Finish(cfg, false, true);
            return;
        }

        SilenceAutomatic();
        bool waiting = c.Wait > 0 || author.Speaking || author.Animator.IsBusy || author.Animator.IsTurning;
        Participant partner = default;
        var index = Math.Min(c.Next, cast.Partners.Count - 1);
        for (int i = 0; i < cast.Partners.Count; ++i)
        {
            if (!StillHere(cast.Partners[i], player, out var p) || !Together(p, author))
            {
                Finish(cfg, false, true);
                return;
            }
            Look(p, author);
            if (i == index) partner = p;
            waiting |= p.Speaking || p.Animator.IsBusy;
        }
        if (waiting) return;
        if (c.Next == c.Length)
        {
            Finish(cfg, true, true);
            return;
        }
        Look(author, partner);
        if (partner.Animator.IsTurning || !partner.FacingPartner || !author.FacingPartner) return;

        var echo = c.Next == cast.Partners.Count;
        var actor = echo ? author : partner;
        var line = echo ? cast.Script.Echo : cast.Script.Response(partner.Persona)!;
        SpeakTurn(cfg, c, actor, line, $"心情互动 {cast.Id:000} · {(echo ? "回声" : "接话")}", echo);
    }
}
