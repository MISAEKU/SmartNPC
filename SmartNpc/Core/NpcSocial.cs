using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace SmartNpc.Core;

/// <summary>在四个槽位开始移动前决策一次。只接受本帧经创建表校验的实例。</summary>
internal sealed class NpcSocial
{
    private const int Count = 1 + Configuration.SubNpcSlotCount;
    private readonly record struct Participant(int Index, NpcHandle Npc, NpcMotion Motion, NpcAnimator Animator,
        NpcBrain Brain, Vector3 Position, float EyeHeight, bool Visible, bool Blocked, bool Weather, bool Phase, bool Gestures, NpcBrain.Persona Persona)
    {
        internal bool Allows(SocialTopic topic) => IsWeather(topic) ? Weather : !IsPhase(topic) || Phase;
        internal bool CanParticipate => Visible && !Blocked && Npc.IsAlive && !Animator.Frozen && !Animator.ExternalTakeover
            && !Motion.Calling && !Motion.ExternallyMoved && !Motion.Actor.Selected && !Motion.Actor.Anchored
            && Brain.HasSocialBalloon;
        internal bool Eligible => CanParticipate && !Npc.NeedsTeleport && Motion.AvailableForSocial
            && (!Animator.IsBusy || Brain.OwnsSocialAction);
    }

    private sealed record Request(SocialTopic Topic, float Deadline, NpcBrain?[] Present,
        int First = -1, int Second = -1, int Story = 0)
    {
        internal bool Preview => First >= 0;
        internal bool Includes(Participant p) => Present[p.Index] == p.Brain;
    }

    private sealed class Conversation(Participant a, Participant b, Request request, int story)
    {
        internal readonly Participant A = a, B = b;
        internal readonly bool Preview = request.Preview;
        internal readonly SocialTopic Topic = request.Topic;
        internal readonly int Story = story;
        internal readonly NpcSocialLines.Script Script = NpcSocialLines.Select(request.Topic, story, a.Persona, b.Persona);
        internal int Length = 2;
        internal int Next;
        internal float Wait, Elapsed;
    }

    private readonly Participant?[] _frame = new Participant?[Count];
    private readonly NpcBrain?[] _lastBrain = new NpcBrain?[Count];
    private readonly float[] _still = new float[Count], _lastChat = new float[Count], _nextPraise = new float[Count];
    private readonly Queue<int> _recent = new();
    private readonly Queue<string>[] _said = [new(), new(), new(), new()];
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
        if (_active is { } c && (c.A.Index == slot || c.B.Index == slot)) return Status;
        if (!p.Brain.HasSocialBalloon) return "请先开启头顶气泡";
        if (p.Motion.Calling) return "正在响应呼唤";
        if (!p.Eligible || p.Brain.IsSpeaking || p.Animator.IsTurning || _still[slot] < 2f)
            return "等待空闲并站稳";
        return "可以参与社交";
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
        Participant? praised = null;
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
            p.Brain.PlayerSpoke = p.Brain.Praised = false;
            if (!cfg.SocialEnabled && !Busy) continue;
            if (p.CanParticipate)
            {
                if (p.Weather) weatherCandidates++;
                if (p.Phase) phaseCandidates++;
            }
            _still[i] = p.Visible && p.Motion.AvailableForSocial && !p.Blocked ? _still[i] + dt : 0f;
            if (p.Eligible && _still[i] >= 2f) available++;
        }

        if (_stop || changed || blocked || !cfg.SocialEnabled || zone == 0 || !float.IsFinite(player.LengthSquared()))
        {
            Finish(cfg, false, !changed);
            _pending = null;
            _idle = _walking = 0;
            _restUsed = false;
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

        // 安静期内达到停留阈值即略过本次，不能在倒计时结束时补说。
        if (_idle >= 20f && (_now < _quietUntil || _active is { Preview: false })) _restUsed = true;
        bool redirect = interruption && _active is { Preview: false };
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
            || !pending.Preview
            && (!Enabled(cfg, pending.Topic) || !StillApplies(pending.Topic))))
        {
            _pending = null;
            _retry = 3f;
            if (pending.Preview) Status = "试演取消 · " + Status;
        }

        var previous = _pending;
        if (_pending?.Preview != true && (_now >= _quietUntil || redirect))
        {
            if (cfg.SocialPraise && praised is { } target && !moving)
                _pending = new(SocialTopic.Praise, _now + 6f, [.. _lastBrain], Second: target.Index);
            else if (!interruption && _pending?.Topic != SocialTopic.Praise
                && weatherEvent is { } sky && Enabled(cfg, sky) && weatherCandidates >= 2)
                _pending = new(sky, _now + 12f, [.. _lastBrain]);
            else if (!interruption && _pending is null or { Topic: SocialTopic.Rest }
                && phaseEvent is { } time && Enabled(cfg, time) && phaseCandidates >= 2)
                _pending = new(time, _now + 12f, [.. _lastBrain]);
            else if (!interruption && cfg.SocialRest && _idle >= 20f && !_restUsed && _pending == null && available >= 2)
            {
                _restUsed = true;
                _pending = new(SocialTopic.Rest, _now + 24f, [.. _lastBrain]);
            }
        }

        if (_pending == null)
        {
            if (!moving && (_retry -= dt) <= 0)
            {
                _retry = .5f;
                Status = _now < _quietUntil ? $"安静期 · 还剩 {MathF.Ceiling(_quietUntil - _now)} 秒"
                    : available < 2 ? "等待两名空闲且已开启气泡的伙伴" : "等待话题";
            }
            return;
        }
        if (previous != _pending) _retry = 0;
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
        _ => cfg.SocialRest
    };

    private void SilenceAutomatic()
    {
        foreach (var actor in _frame)
            if (actor is { } p) p.Brain.QuietForSocial = true;
    }

    private bool Ready(Participant actor, Request request, Vector3 player)
    {
        if (!request.Includes(actor) || !actor.Eligible || _still[actor.Index] < 2f || actor.Brain.IsSpeaking
            || actor.Animator.IsTurning || NpcBalloon.Active(actor.Npc.Address)
            || Vector3.DistanceSquared(player, actor.Position) > 64f) return false;
        return request.Preview || actor.Allows(request.Topic)
            && (request.Topic == SocialTopic.Praise || actor.Brain.AutomaticReady);
    }

    private static bool Together(Participant a, Participant b)
    {
        var offset = b.Position - a.Position;
        var horizontal = offset.X * offset.X + offset.Z * offset.Z;
        return a.Npc.Address != b.Npc.Address && horizontal is >= .64f and <= 16f
            && MathF.Abs(offset.Y) <= 1.2f && a.Motion.CanSeeCompanion(
                a.Position + Vector3.UnitY * a.EyeHeight, b.Position + Vector3.UnitY * b.EyeHeight);
    }

    private void Start(Request request, Vector3 player)
    {
        float best = float.MaxValue;
        Participant first = default, second = default;
        int story = -1, length = 2;
        string? skipped = null;
        Status = "等待两人站稳、说完话并开启气泡";
        foreach (var left in _frame)
        {
            if (left is not { } a || !Ready(a, request, player)
                || request.First >= 0 && a.Index != request.First) continue;
            foreach (var right in _frame)
            {
                if (right is not { } b || a.Index == b.Index || !Ready(b, request, player)
                    || request.Second >= 0 && b.Index != request.Second) continue;
                if (!Together(a, b)) { Status = "需要相距 0.8～4 米、同层且视线通畅"; continue; }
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
                var ending = duration + opening <= 20f && request.Topic != SocialTopic.Praise;
                // 同一搭档换人开口后可能还有新台词。先确认这一方向可用，再计入轮换。
                var candidate = PickStory(request, a, b, ending);
                if (candidate < 0)
                {
                    skipped = "近期已说过这些话题";
                    continue;
                }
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
        _active = new Conversation(first, second, request, story) { Length = length };
        SilenceAutomatic();
        Look(first, second);
        Look(second, first);
        Status = $"{first.Brain.Name} 与 {second.Brain.Name} · 正在转身";
    }

    private int PickStory(Request request, Participant a, Participant b, bool ending)
    {
        var n = NpcSocialLines.Count(request.Topic);
        if (request.Preview) return request.Story;
        var start = Random.Shared.Next(n);
        for (int i = 0; i < n; i++)
        {
            var story = (start + i) % n;
            if (_recent.Contains(NpcSocialLines.Number(request.Topic, story))) continue;
            var lines = NpcSocialLines.Select(request.Topic, story, a.Persona, b.Persona);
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
        current = _frame[original.Index].GetValueOrDefault();
        return current.Npc == original.Npc && current.Brain == original.Brain && current.Persona == original.Persona
            && current.Eligible && Vector3.DistanceSquared(current.Position, player) <= 64f;
    }

    private void Advance(Configuration cfg, Conversation c, Vector3 player, float dt)
    {
        c.Elapsed += dt;
        c.Wait -= dt;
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
            || !a.Motion.FacingCompanion(a.Position) || !b.Motion.FacingCompanion(b.Position)) return;
        if (c.Next >= c.Length || c.Script.Line(c.Next) is not { } line)
        {
            Finish(cfg, true, true);
            return;
        }
        var actor = c.Next == 1 ? b : a;
        if (!actor.Brain.SpeakSocial(line, c, cfg.SocialGestures && actor.Gestures && c.Next == 1))
        {
            Finish(cfg, false, true);
            return;
        }
        if (!c.Preview)
        {
            if (c.Next == 0)
            {
                if (c.Topic == SocialTopic.Praise) _nextPraise[b.Index] = _now + 60f;
                _lastPair = Pair(a, b);
                _lastChat[a.Index] = _lastChat[b.Index] = _now;
                _recent.Enqueue(NpcSocialLines.Number(c.Topic, c.Story));
                if (_recent.Count > 3) _recent.Dequeue();
            }
            var history = _said[actor.Index];
            history.Enqueue(line);
            if (history.Count > 6) history.Dequeue();
        }
        c.Next++;
        var topic = NpcSocialLines.Topics[(int)c.Topic];
        Status = $"{a.Brain.Name} 与 {b.Brain.Name} · {topic} · {NpcSocialLines.Titles[(int)c.Topic][c.Story]} · {actor.Brain.Name} 发言 {c.Next}/{c.Length}";
        c.Wait = MathF.Max(2.2f, actor.Brain.SocialSeconds) + .4f;
    }

    private void Finish(Configuration cfg, bool completed, bool validated)
    {
        if (_active is not { } c) return;
        _active = null;
        var spoken = !c.Preview && c.Next > 0;
        Release(c.A);
        Release(c.B);
        if (spoken)
        {
            int min = Math.Clamp(cfg.SocialMinSeconds, 30, 1800);
            int max = Math.Clamp(cfg.SocialMaxSeconds, min, 1800);
            _quietUntil = _now + (completed ? Random.Shared.Next(min, max + 1) : 30);
        }
        Status = completed ? "交谈结束" : "交谈已中断";

        void Release(Participant original)
        {
            original.Animator.InConversation = false;
            original.Motion.LookAtCompanion(null);
            var safe = validated && _frame[original.Index] is { } now && now.Npc == original.Npc
                && now.Brain == original.Brain && now.Npc.IsAlive && !now.Animator.Frozen && !now.Animator.ExternalTakeover
                && !now.Motion.ExternallyMoved && !now.Motion.Actor.Selected && !now.Motion.Actor.Anchored;
            original.Brain.EndSocial(c, safe, spoken);
        }
    }
}
