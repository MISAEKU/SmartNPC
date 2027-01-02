using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace SmartNpc.Core;

/// <summary>在所有槽位开始移动前决策一次。只接受本帧经创建表校验的实例。</summary>
internal sealed partial class NpcSocial
{
    private const int Count = Configuration.ActorCount;
    internal const float RestSeconds = 6f, StillSeconds = .5f;
    internal const float MinSeparation = .5f, MaxSeparation = 8f, PlayerRange = 12f;
    internal static readonly string DistanceHint = $"伙伴相距 {MinSeparation}～{MaxSeparation} 米，各距玩家不超过 {PlayerRange} 米，同层且视线通畅";
    private readonly record struct Participant(int Index, NpcHandle Npc, NpcMotion Motion, NpcAnimator Animator,
        NpcBrain Brain, Vector3 Position, float EyeHeight, bool Visible, bool Blocked, bool Weather, bool Phase, bool Gestures, NpcBrain.Persona Persona)
    {
        internal bool Allows(SocialTopic topic) => IsWeather(topic) ? Weather : !IsPhase(topic) || Phase;
        internal bool CanParticipate => Visible && !Blocked && Npc.IsAlive && !Animator.Frozen && !Animator.ExternalTakeover
            && !Motion.Calling && !Motion.ExternallyMoved && !Motion.Actor.Selected && !Motion.Actor.Anchored
            && Brain.HasSocialBalloon;
        internal bool Eligible => CanParticipate && !Brain.Leaving && !Npc.NeedsTeleport && Motion.AvailableForSocial
            && (!Animator.IsBusy || Brain.OwnsSocialAction);
        internal bool NearPlayer(Vector3 player) => Vector3.DistanceSquared(player, Position) <= PlayerRange * PlayerRange;
        internal bool FacingPartner => Brain.Resting || Motion.FacingCompanion(Position);
        internal bool Speaking => Brain.IsSpeaking || NpcBalloon.Active(Npc.Address);
    }

    private sealed record Request(SocialTopic Topic, float Deadline, NpcBrain?[] Present,
        int First = -1, int Second = -1, int Story = 0)
    {
        internal MoodCast? Mood { get; init; }
        internal bool Preview => First >= 0;
        internal bool SkipCooldown { get; init; }
        internal bool Includes(Participant p) => Present[p.Index] == p.Brain;
    }

    private sealed class Conversation(Participant a, Participant b, Request request, int story, NpcSocialLines.Script script)
    {
        internal readonly Participant A = a, B = b;
        internal readonly bool Preview = request.Preview;
        internal readonly SocialTopic Topic = request.Topic;
        internal readonly int Story = story;
        internal readonly NpcSocialLines.Script Script = script;
        // 心情剧本不占停留闲聊机会，正常结束和被打断也都不写全队安静期。
        internal bool SkipCooldown = request.Mood != null || request.SkipCooldown;
        internal readonly MoodCast? Mood = request.Mood;
        internal int Length = request.Mood is { } mood ? mood.Partners.Count + 1 : 2;
        internal int Next;
        internal float Wait, Elapsed;
    }

    private readonly Participant?[] _frame = new Participant?[Count];
    private readonly NpcBrain?[] _lastBrain = new NpcBrain?[Count];
    private readonly float[] _still = new float[Count], _lastChat = new float[Count], _nextPraise = new float[Count];
    private readonly Queue<int> _recent = new();
    private readonly Queue<string>[] _said = Enumerable.Range(0, Count).Select(_ => new Queue<string>()).ToArray();
    private Request? _pending;
    private Conversation? _active;
    private float _now, _quietUntil, _idle, _walking, _retry;
    private int _lastPair;
    private uint _zone, _weather;
    private int _hour = -1, _clockSource = -1;
    private bool _stop, _restUsed;
    private Vector3 _stopPoint, _lastPlayer;
    internal string Status { get; private set; } = "等待伙伴";
    internal bool Busy => _active != null || _pending != null;

    internal string SlotStatus(int slot)
    {
        if (_frame[slot] is not { } p) return "未召唤或正在加载";
        if (!p.Visible) return "等待角色显示";
        if (_active is { } c && (c.A.Index == slot || c.B.Index == slot || c.Mood?.Partners.Any(p => p.Index == slot) == true)) return Status;
        if (!p.Brain.HasSocialBalloon) return "请先开启头顶气泡";
        if (p.Motion.Calling) return "正在响应呼唤";
        if (!p.NearPlayer(_lastPlayer)) return $"离玩家过远，请靠近到 {PlayerRange} 米内";
        if (p.Speaking) return "等待说完当前台词";
        if (p.Animator.IsTurning) return "正在转身";
        if (!p.Eligible) return "等待移动、动作或接管结束";
        if (_still[slot] < StillSeconds) return "正在站稳";
        return p.Brain.Resting ? "歇息中，可坐着交谈" : "可以参与社交";
    }

    internal void Preview(int first, int second, SocialTopic topic, int story)
    {
        if (Busy || (uint)first >= Count || (uint)second >= Count || !Enum.IsDefined(topic)
            || (uint)story >= NpcSocialLines.Count(topic)) return;
        if (first == second) { Status = "请指定两名不同的伙伴"; return; }
        if (_frame[first] == null || _frame[second] == null)
        {
            Status = "请先召唤所选的两位伙伴";
            _retry = 3f;
            return;
        }
        _pending = new(topic, _now + 8f, [.. _lastBrain], first, second, story);
        _retry = 0;
        Status = "等待试演";
    }

    internal void Stop() => _stop = true;

    // 只清时间和本次停留的限制。保留当前的对话、气泡、站稳计时和防重复记录。
    internal void ResetCooldowns()
    {
        _quietUntil = _retry = 0;
        Array.Clear(_nextPraise);
        _restUsed = false;
        if (_active is { Preview: false } current)
            current.SkipCooldown = true;
        // 直答气泡还在显示时，伙伴接话尚未进入转身阶段。请求取消或被替换后，免冷却也随之失效。
        else if (_pending is { Preview: false } waiting)
            _pending = waiting with { SkipCooldown = true };
    }

    internal void BeginFrame()
    {
        for (int i = 0; i < Count; i++)
        {
            if (_frame[i] is { } actor)
                actor.Brain.QuietForSocial = actor.Brain.WeatherForSocial = actor.Brain.PhaseForSocial
                    = actor.Brain.SocialPraiseEnabled = false;
            _frame[i] = null;
        }
    }

    internal unsafe void Observe(int slot, NpcHandle npc, NpcMotion motion, NpcAnimator animator, NpcBrain brain,
        Vector3 position, bool blocked, bool weather, bool phase, bool gestures, float height)
    {
        if (!npc.IsAlive || !float.IsFinite(position.LengthSquared())) return;
        var eyes = height is >= .6f and <= 3f ? height * .9f : 1.15f;
        // 只在控制器核对过创建表的采样帧读取。换装重绘时对象还在，但角色可能已不可见。
        var draw = ((GameObject*)npc.Address)->DrawObject;
        _frame[slot] = new(slot, npc, motion, animator, brain, position, eyes, draw != null && draw->IsVisible,
            blocked, weather, phase, gestures, brain.CurrentPersona);
    }

    internal void Update(Configuration cfg, uint zone, Vector3 player, float dt, bool blocked, bool moving, uint weather)
    {
        _now += dt;
        var changed = _zone != zone;
        // 大幅位移会重置步速采样，仍然需要中止当前会话。
        moving |= !changed && Vector3.DistanceSquared(_lastPlayer, player) >= .01f;
        _lastPlayer = player;
        var hour = NpcEnvironment.SocialHour;
        var weatherEvent = changed ? null : WeatherChange(_weather, weather, hour, cfg.SocialAfterRain);
        SocialTopic? phaseEvent = changed || _clockSource != cfg.DayPhaseSource ? null : (_hour, hour) switch
        {
            (4, 5) => SocialTopic.Dawn,
            (16, 17) => SocialTopic.Dusk,
            (18, 19) => SocialTopic.Night,
            _ => null
        };
        _clockSource = cfg.DayPhaseSource;
        _hour = hour;
        _weather = weather;
        _zone = zone;
        var interruption = false;
        Participant? praised = null, addressed = null;
        SocialTopic? interaction = null;
        int moodId = 0;
        int available = 0, weatherCandidates = 0, phaseCandidates = 0;
        for (int i = 0; i < Count; i++)
        {
            var actor = _frame[i];
            if (actor?.Brain != _lastBrain[i] || changed)
            {
                _still[i] = _nextPraise[i] = _lastChat[i] = 0;
                _said[i].Clear();
                _lastBrain[i] = actor?.Brain;
            }
            if (actor is not { } p) continue;
            p.Brain.SocialPraiseEnabled = cfg.SocialEnabled && cfg.SocialPraise && !p.Blocked;
            if (p.Brain.PlayerSpoke) interruption = true;
            if (p.Brain.Praised && !p.Blocked && _now >= _nextPraise[i]) praised = p;
            if (p.Brain.InteractionTopic is { } topic && !p.Blocked)
            {
                addressed = p;
                interaction = topic;
                moodId = p.Brain.InteractionMoodId;
            }
            p.Brain.InteractionTopic = null;
            p.Brain.InteractionMoodId = 0;
            p.Brain.PlayerSpoke = p.Brain.Praised = false;
            if (!cfg.SocialEnabled && !Busy) continue;
            if (p.CanParticipate)
            {
                if (p.Weather) weatherCandidates++;
                if (p.Phase) phaseCandidates++;
            }
            _still[i] = p.Visible && p.Motion.AvailableForSocial && !p.Blocked ? _still[i] + dt : 0f;
            if (Ready(p, player)) available++;
        }

        if (_stop || changed || blocked || !cfg.SocialEnabled || zone == 0 || !float.IsFinite(player.LengthSquared()))
        {
            bool stoppingMood = _stop && (_active?.Mood != null || _pending?.Mood != null);
            Finish(cfg, false, !changed);
            _pending = null;
            _idle = _walking = 0;
            _restUsed = _stop && !changed && cfg.SocialEnabled && (!stoppingMood || _restUsed);
            _stopPoint = player;
            Status = _stop ? "已结束" : !cfg.SocialEnabled ? "已关闭" : "等待可交谈状态";
            _stop = false;
            return;
        }

        if (moving)
        {
            _walking += dt;
            _idle = 0;
            if (_walking >= 3f || Vector3.DistanceSquared(_stopPoint, player) >= 25f) _restUsed = false;
            Finish(cfg, false, true);
            if (_pending is { } queued && (queued.Preview || !IsWeather(queued.Topic) && !IsPhase(queued.Topic)))
                _pending = null;
            Status = "等待玩家停下";
        }
        else
        {
            if (_idle == 0 && !_restUsed) _stopPoint = player;
            _idle += dt;
            _walking = 0;
        }

        // 打断心情接话时，普通话题仍需遵守此前的社交安静期。
        bool redirect = interruption && _active is { Preview: false, Mood: null };
        if (interruption)
        {
            Finish(cfg, false, true);
            _pending = null;
        }
        if (_active is { } conversation)
        {
            Advance(cfg, conversation, player, dt);
            return;
        }

        if (_pending is { } pending && (_now >= pending.Deadline || !StillPresent(pending)
            || pending.Mood is { } cast && !KeepPendingMood(cfg, cast, player)
            || !pending.Preview && NpcSocialLines.IsInteraction(pending.Topic)
                && _frame[pending.Second] is { } recipient
                && (recipient.Motion.Calling || recipient.Motion.ExternallyMoved || recipient.Animator.ExternalTakeover
                    || recipient.Animator.Frozen || recipient.Motion.Actor.Selected || recipient.Motion.Actor.Anchored)
            || !pending.Preview
            && (!Enabled(cfg, pending.Topic) || !StillApplies(pending.Topic))))
        {
            _pending = null;
            _retry = 3f;
            if (pending.Preview) Status = "试演取消 · " + Status;
            else if (pending.Mood != null) Status = "本次心情接话已取消";
        }

        var previous = _pending;
        bool socialReady = _now >= _quietUntil || redirect;
        if (_pending?.Preview != true)
        {
            if (socialReady && cfg.SocialPraise && praised is { } target && !moving)
                _pending = new(SocialTopic.Praise, _now + 6f, [.. _lastBrain], Second: target.Index);
            else if (cfg.SocialInteractions && addressed is { } listener && interaction is { } action
                && !moving && listener.CanParticipate)
            {
                // 等直答气泡和坐下起手结束。坐着的伙伴可以直接接话，无需等到起身。
                var wait = MathF.Max(5f, listener.Brain.SocialSeconds) + 4f;
                if (action == SocialTopic.AskMood && moodId != 0)
                    _pending = QueueMood(cfg, listener, moodId, player, wait);
                else if (socialReady && _frame.Any(p => p is { } other && other.Index != listener.Index && other.CanParticipate
                    && NpcSocialLines.Select(action, 0, other.Persona, listener.Persona) != null))
                    _pending = new(action, _now + wait, [.. _lastBrain], Second: listener.Index);
            }
            else if (socialReady && !interruption && _pending is not { Second: >= 0 }
                && weatherEvent is { } sky && Enabled(cfg, sky) && weatherCandidates >= 2)
                _pending = new(sky, _now + 12f, [.. _lastBrain]);
            else if (socialReady && !interruption && _pending == null
                && phaseEvent is { } time && Enabled(cfg, time) && phaseCandidates >= 2)
                _pending = new(time, _now + 12f, [.. _lastBrain]);
        }

        if (_pending == null)
        {
            if (!moving && !interruption && (_retry -= dt) <= 0)
            {
                _retry = .5f;
                if (_now < _quietUntil) Status = $"安静期 · 还剩 {MathF.Ceiling(_quietUntil - _now)} 秒";
                else if (available < 2) Status = "等待两位伙伴就绪，详见「参与伙伴」";
                else if (!cfg.SocialRest || _restUsed) Status = "等待新话题";
                else if (_idle < RestSeconds) Status = $"停留闲聊 · 还需停留 {MathF.Ceiling(RestSeconds - _idle)} 秒";
                else
                {
                    // 停留是持续条件。只用当前帧选人，不占用试演入口，也不给重召的角色续播旧请求。
                    Start(new(SocialTopic.Rest, _now, _lastBrain), player);
                }
            }
            return;
        }
        if (previous != _pending) _retry = 0;
        if (_pending.Mood != null) SilenceAutomatic();
        // 等玩家停下时只预留对应的一类播报。试演不会占用自动事件。
        if (!_pending.Preview && (IsWeather(_pending.Topic) || IsPhase(_pending.Topic)))
            foreach (var actor in _frame)
                if (actor is { } p)
                {
                    p.Brain.WeatherForSocial = IsWeather(_pending.Topic) && weatherCandidates >= 2;
                    p.Brain.PhaseForSocial = IsPhase(_pending.Topic) && phaseCandidates >= 2;
                }
        if (moving || (_retry -= dt) > 0) return;
        _retry = .25f;
        Start(_pending, player);
    }

    private static bool Raining(uint weather) => weather is 7 or 8 or 10;
    private static bool IsWeather(SocialTopic topic) => topic is SocialTopic.Rain or SocialTopic.AfterRain or SocialTopic.Snow or SocialTopic.Sunny;
    private static bool IsPhase(SocialTopic topic) => topic is SocialTopic.Dawn or SocialTopic.Dusk or SocialTopic.Night;
    private static bool Snowing(uint weather) => weather is 15 or 16;
    private static bool Dry(uint weather) => weather is >= 1 and <= 18 && !Raining(weather) && !Snowing(weather);

    // 晴日故事都有日照，限定为游戏中「碧空、晴朗」且处在插件定义的白天。
    private static bool ClearSky(uint weather) => weather is 1 or 2;
    private static bool Sunny(uint weather, int hour) => ClearSky(weather) && hour is >= 8 and < 17;

    private static SocialTopic? WeatherChange(uint previous, uint current, int hour, bool afterRain)
    {
        if (previous is 0 or > 18) return null;
        if (!Snowing(previous) && Snowing(current)) return SocialTopic.Snow;
        if (!Raining(previous) && Raining(current)) return SocialTopic.Rain;
        if (afterRain && Raining(previous) && Dry(current)) return SocialTopic.AfterRain;
        if (!ClearSky(previous) && Sunny(current, hour)) return SocialTopic.Sunny;
        return null;
    }

    private bool StillApplies(SocialTopic topic) => topic switch
    {
        SocialTopic.Rain => Raining(_weather),
        SocialTopic.AfterRain => Dry(_weather),
        SocialTopic.Snow => Snowing(_weather),
        SocialTopic.Sunny => Sunny(_weather, _hour),
        SocialTopic.Dusk => _hour == 17,
        SocialTopic.Dawn => _hour == 5,
        SocialTopic.Night => _hour == 19,
        _ => true
    };

    // 从事件发生时的召唤实例中选人。允许在原来的伙伴中换搭档，不把旧事件交给重召的新角色。
    private bool StillPresent(Request request)
    {
        int matches = 0;
        for (int i = 0; i < Count; ++i)
        {
            if (_frame[i] is { } p && request.Includes(p)) matches++;
            else if (i == request.First || i == request.Second) return false;
        }
        return matches >= 2;
    }

    private static bool Enabled(Configuration cfg, SocialTopic topic) => topic switch
    {
        SocialTopic.Rain => cfg.SocialRain,
        SocialTopic.AfterRain => cfg.SocialAfterRain,
        SocialTopic.Snow => cfg.SocialSnow,
        SocialTopic.Sunny => cfg.SocialSunny,
        SocialTopic.Dusk => cfg.SocialDusk,
        SocialTopic.Dawn => cfg.SocialDawn,
        SocialTopic.Night => cfg.SocialNight,
        SocialTopic.Praise => cfg.SocialPraise,
        SocialTopic.Rest => cfg.SocialRest,
        _ => NpcSocialLines.IsInteraction(topic) && cfg.SocialInteractions
    };

    private void SilenceAutomatic()
    {
        foreach (var actor in _frame)
            if (actor is { } p) p.Brain.QuietForSocial = true;
    }

    // 自动开场使用全队间隔，不再叠加两人的单人台词冷却。仍等正在显示的气泡结束。
    private bool Ready(Participant actor, Vector3 player)
        => actor.Eligible && _still[actor.Index] >= StillSeconds && !actor.Speaking
            && !actor.Animator.IsTurning && actor.NearPlayer(player);

    private static bool Together(Participant a, Participant b)
    {
        var offset = b.Position - a.Position;
        var horizontal = offset.X * offset.X + offset.Z * offset.Z;
        return a.Npc.Address != b.Npc.Address && horizontal >= MinSeparation * MinSeparation
            && horizontal <= MaxSeparation * MaxSeparation
            && MathF.Abs(offset.Y) <= 1.2f && a.Motion.CanSeeCompanion(
                a.Position + Vector3.UnitY * a.EyeHeight, b.Position + Vector3.UnitY * b.EyeHeight);
    }

    private void Start(Request request, Vector3 player)
    {
        if (request.Mood is { } mood)
        {
            StartMood(request, mood, player);
            return;
        }
        float best = float.MaxValue;
        Participant first = default, second = default;
        int story = -1, length = 2;
        NpcSocialLines.Script script = default;
        string? skipped = null;
        bool CanStart(Participant p) => request.Includes(p) && Ready(p, player)
            && (request.Preview || p.Allows(request.Topic));
        Status = "等待两位伙伴就绪，详见「参与伙伴」";
        foreach (var left in _frame)
        {
            if (left is not { } a || !CanStart(a)
                || request.First >= 0 && a.Index != request.First) continue;
            foreach (var right in _frame)
            {
                if (right is not { } b || a.Index == b.Index || !CanStart(b)
                    || request.Second >= 0 && b.Index != request.Second) continue;
                if (!Together(a, b)) { Status = DistanceHint; continue; }
                var score = _lastChat[a.Index] + _lastChat[b.Index] + Random.Shared.NextSingle() * .01f;
                if (Pair(a, b) == _lastPair) score += 2 * _now + 1;
                if (score >= best) continue;
                var opening = MathF.Max(2.2f, a.Brain.SocialSeconds) + .4f;
                var duration = opening + MathF.Max(2.2f, b.Brain.SocialSeconds) + .4f;
                if (duration > 20f)
                {
                    skipped = "两句超过 20 秒，请缩短气泡时间";
                    continue;
                }
                var ending = duration + opening <= 20f && request.Topic != SocialTopic.Praise && !NpcSocialLines.IsInteraction(request.Topic);
                // 同一搭档换人开口后可能还有新台词。先确认这一方向可用，再计入轮换。
                var candidate = PickStory(request, a, b, ending);
                if (candidate < 0)
                {
                    skipped = "近期已说过这些话题";
                    continue;
                }
                if (NpcSocialLines.Select(request.Topic, candidate, a.Persona, b.Persona) is not { } selected)
                {
                    skipped = "这组性格没有完整接话，请更换伙伴或交换两人";
                    continue;
                }
                script = selected;
                best = score;
                first = a;
                second = b;
                story = candidate;
                length = ending ? 3 : 2;
            }
        }
        if (story < 0 && skipped == null) return;
        _pending = null;
        if (skipped != null && story < 0) { Status = skipped; _retry = 4; return; }
        _active = new Conversation(first, second, request, story, script) { Length = length };
        SilenceAutomatic();
        Look(first, second);
        Look(second, first);
        var state = first.Brain.Resting && second.Brain.Resting ? "准备交谈" : "正在转身";
        Status = $"{first.Brain.Name} 与 {second.Brain.Name} · {state}";
    }

    private int PickStory(Request request, Participant a, Participant b, bool ending)
    {
        var n = NpcSocialLines.Count(request.Topic);
        // 每个右键话题只有一篇剧本，由玩家重新触发。仍遵守全队开场间隔。
        if (request.Preview || NpcSocialLines.IsInteraction(request.Topic)) return request.Story;
        var start = Random.Shared.Next(n);
        for (int i = 0; i < n; i++)
        {
            var story = (start + i) % n;
            if (_recent.Contains(NpcSocialLines.Number(request.Topic, story))) continue;
            if (NpcSocialLines.Select(request.Topic, story, a.Persona, b.Persona) is not { } lines) continue;
            if (_said[a.Index].Contains(lines.Opening) || _said[b.Index].Contains(lines.Reply)
                || ending && lines.Ending != null && _said[a.Index].Contains(lines.Ending)) continue;
            return story;
        }
        return -1;
    }

    private static int Pair(Participant a, Participant b) => (1 << a.Index) | (1 << b.Index);

    private void Look(Participant self, Participant other)
    {
        self.Animator.InConversation = true;
        // 坐着时保持原朝向。站立的伙伴仍然要转向对方。
        if (self.Brain.Resting) return;
        var id = other.Npc.EntityId;
        // 任意第三个槽也可能共用相同 ID。无法确定对象时只依靠双方坐标转身。
        if (id == 0xE0000000) id = 0;
        if (id != 0)
            foreach (var slot in _frame)
                if (slot is { } p && p.Index != other.Index && p.Npc.EntityId == id) { id = 0; break; }
        self.Motion.LookAtCompanion(other.Position, id);
    }

    private bool StillHere(Participant original, Vector3 player, out Participant current)
    {
        return SameActor(original, out current) && current.Eligible && current.NearPlayer(player);
    }

    private void Advance(Configuration cfg, Conversation c, Vector3 player, float dt)
    {
        c.Elapsed += dt;
        c.Wait -= dt;
        if (c.Mood is { } mood)
        {
            AdvanceMood(cfg, c, mood, player);
            return;
        }
        if (!StillHere(c.A, player, out var a) || !StillHere(c.B, player, out var b)
            || !c.Preview && (!Enabled(cfg, c.Topic) || !a.Allows(c.Topic) || !b.Allows(c.Topic))
            || c.Elapsed > (c.Next == 0 ? 2.5f : 24f)
            || !Together(a, b))
        {
            Finish(cfg, false, true);
            return;
        }
        SilenceAutomatic();
        Look(a, b);
        Look(b, a);
        if (c.Wait > 0 || a.Animator.IsBusy || b.Animator.IsBusy || a.Animator.IsTurning || b.Animator.IsTurning
            || NpcBalloon.Active(a.Npc.Address) || NpcBalloon.Active(b.Npc.Address)
            || !a.FacingPartner || !b.FacingPartner) return;
        if (c.Next >= c.Length || c.Script.Line(c.Next) is not { } line)
        {
            Finish(cfg, true, true);
            return;
        }
        var actor = c.Next == 1 ? b : a;
        var topic = NpcSocialLines.Topics[(int)c.Topic];
        var title = $"{a.Brain.Name} 与 {b.Brain.Name} · {topic} · {NpcSocialLines.Titles[(int)c.Topic][c.Story]}";
        SpeakTurn(cfg, c, actor, line, title, c.Next == 1);
    }

    private void SpeakTurn(Configuration cfg, Conversation c, Participant actor, string line, string title, bool gesture)
    {
        if (!actor.Brain.SpeakSocial(line, c, cfg.SocialGestures && actor.Gestures && gesture, c.Preview))
        {
            Finish(cfg, false, true);
            return;
        }
        if (!c.Preview)
        {
            if (c.Next == 0)
            {
                if (!c.SkipCooldown)
                {
                    _restUsed = true; // 真正说出第一句才消耗本次停留的机会。
                    if (c.Topic == SocialTopic.Praise) _nextPraise[c.B.Index] = _now + 60f;
                }
                _lastPair = Pair(c.A, c.B);
                _lastChat[c.A.Index] = _lastChat[c.B.Index] = _now;
                // 心情直答有自己的编号空间，不能挤占同号普通剧本的防重复名额。
                _recent.Enqueue(c.Mood is { } cast ? -cast.Id : NpcSocialLines.Number(c.Topic, c.Story));
                if (_recent.Count > 3) _recent.Dequeue();
            }
            if (c.Mood != null) _lastChat[actor.Index] = _now;
            var history = _said[actor.Index];
            history.Enqueue(line);
            if (history.Count > 6) history.Dequeue();
        }
        c.Next++;
        Status = $"{title} · {actor.Brain.Name} 发言 {c.Next}/{c.Length}";
        c.Wait = MathF.Max(2.2f, actor.Brain.SocialSeconds) + .4f;
    }

    private void Finish(Configuration cfg, bool completed, bool validated)
    {
        if (_active is not { } c) return;
        _active = null;
        var spoken = !c.Preview && c.Next > 0;
        if (c.Mood is { } cast)
        {
            for (int i = 0; i < cast.Partners.Count; i++)
                Release(cast.Partners[i], i < c.Next);
        }
        else Release(c.A);
        Release(c.B);
        if (spoken && !c.SkipCooldown)
        {
            int min = Math.Clamp(cfg.SocialMinSeconds, 30, 1800);
            int max = Math.Clamp(cfg.SocialMaxSeconds, min, 1800);
            _quietUntil = _now + (completed ? Random.Shared.Next(min, max + 1) : 30);
        }
        Status = completed ? "交谈结束" : "交谈已中断";

        void Release(Participant original, bool participated = true)
        {
            original.Animator.InConversation = false;
            original.Motion.LookAtCompanion(null);
            var safe = validated && _frame[original.Index] is { } now && now.Npc == original.Npc
                && now.Brain == original.Brain && now.Npc.IsAlive && !now.Animator.Frozen && !now.Animator.ExternalTakeover
                && !now.Motion.ExternallyMoved && !now.Motion.Actor.Selected && !now.Motion.Actor.Anchored;
            original.Brain.EndSocial(c, safe, spoken && participated);
        }
    }
}
