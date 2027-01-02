namespace SmartNpc.Core;

public sealed partial class NpcMoodState
{
    public const int RainExposureSeconds = 45;
    public const int DuskSharedSeconds = 20;
    public const float SharedPresenceDistance = 12;
    public const float RainPresenceDistance = 25;
    private const float SameLevel = 1.2f; // 与伙伴社交的同层判据一致。

    private struct Exposure
    {
        public uint Territory;
        public bool Raining, RainSettled, RainRewarded;
        public bool? Dusk;
        public bool DuskEligible;
        public double RainSeconds, DuskSeconds;
        public long RainToken, DuskToken;
    }

    private Exposure _environment;
    private double _olderEvent = double.NegativeInfinity, _newerEvent = double.NegativeInfinity;
    private bool _continuous, _sampled, _available = true;
    public float RainSeconds => (float)_environment.RainSeconds;
    public float DuskSeconds => (float)_environment.DuskSeconds;
    internal bool Active => Enabled && _available;

    // 对象表校验失败、换区、重建等提前返回路径也会到这里。不跨无效帧累计共处。
    internal void EndFrame()
    {
        if (!_sampled) Suspend();
        _sampled = false;
    }

    internal void Suspend()
    {
        _available = false;
        Mode = Activity.暂无有效角色;
        if (!Enabled) return;
        _rest = 0;
        _continuous = false;
        _environment.RainSeconds = _environment.DuskSeconds = 0;
    }

    internal void PauseControl(bool recovering)
    {
        Suspend();
        _sampled = true;
        Mode = recovering ? Activity.恢复中 : Activity.暂停控制;
    }

    internal void Sample(uint territory, NpcLines.Weather weather, bool? dusk, float distance,
        float heightDifference, float delta, bool afk)
    {
        if (territory == 0 || !float.IsFinite(distance) || distance < 0 ||
            !float.IsFinite(heightDifference) || !float.IsFinite(delta) || delta <= 0 || delta > 86400)
        {
            Suspend();
            return;
        }
        _sampled = _available = true;
        if (!Enabled) return;
        TickLive(delta, afk);

        ref var env = ref _environment;
        if (env.Territory != territory)
        {
            env = new Exposure { Territory = territory };
            _continuous = false;
        }

        // 首次有效样本仅建立基线。雨停/雨天优先于同一帧的黄昏。
        var sameLevel = MathF.Abs(heightDifference) <= SameLevel;
        var nearby = sameLevel && distance <= RainPresenceDistance;
        var rain = weather == NpcLines.Weather.雨;
        if (weather == NpcLines.Weather.未知)
        {
            env.RainSeconds = 0;
            env.Raining = false; // 未知不代表雨停，也不重发已经结算过的雨天。
        }
        else if (!rain)
        {
            if (_continuous && env.Raining && env.RainRewarded && nearby)
                Award(MoodEvent.雨停, env.RainToken);
            env.Raining = env.RainSettled = env.RainRewarded = false;
            env.RainSeconds = 0;
        }
        else
        {
            if (!env.Raining && !env.RainSettled) env.RainToken = ++_sequence;
            if (!nearby) env.RainSeconds = 0;
            else if (_continuous && env.Raining && !env.RainSettled)
            {
                env.RainSeconds = Math.Min(RainExposureSeconds, env.RainSeconds + delta);
                if (env.RainSeconds >= RainExposureSeconds)
                {
                    env.RainSettled = true;
                    env.RainRewarded = Award(MoodEvent.雨天共处, env.RainToken);
                }
            }
            env.Raining = true;
        }

        // 仅从有效的非黄昏读数进入黄昏时创建令牌，进区、临时读数缺失和重开都不补发。
        if (dusk != true)
        {
            env.DuskSeconds = 0;
            env.DuskEligible = false;
        }
        else if (env.Dusk != true)
        {
            env.DuskEligible = _continuous && env.Dusk == false;
            if (env.DuskEligible) env.DuskToken = ++_sequence;
        }
        else if (!sameLevel || distance > SharedPresenceDistance) env.DuskSeconds = 0;
        else if (_continuous && env.DuskEligible)
        {
            env.DuskSeconds = Math.Min(DuskSharedSeconds, env.DuskSeconds + delta);
            if (env.DuskSeconds >= DuskSharedSeconds)
            {
                env.DuskEligible = false;
                Award(MoodEvent.黄昏共处, env.DuskToken);
            }
        }
        env.Dusk = dusk;
        _continuous = true;
    }

    private bool Award(MoodEvent kind, long token)
    {
        // 滑动窗口最多两次，被限流的转换也消耗机会，稍后不补发。
        if (_elapsed - _olderEvent < 60) return false;
        DecayTo(_elapsed);
        if (!Apply(kind, token)) return false;
        (_olderEvent, _newerEvent) = (_newerEvent, _elapsed);
        return true;
    }
}
