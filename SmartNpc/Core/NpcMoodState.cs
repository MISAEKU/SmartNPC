namespace SmartNpc.Core;

/// <summary>每个槽位持有一份，仅随插件实例存活。所有时间来自调用方传入的有效帧时长。</summary>
public sealed partial class NpcMoodState
{
    public const int DecayHalfLifeSeconds = 1800;
    public const int NeglectPulseSeconds = 600;
    public const int MaxNeglectPulses = 3;

    public enum Tendency { 平静, 开心, 兴奋, 困倦, 低落 }
    public enum MoodEvent { 雨天共处, 雨停, 黄昏共处, 被夸赞, 被摸头, 被晾着, 有效陪伴, 持续行进, 夜间行进, 夜深, 坐下休息 }

    public readonly record struct Snapshot(float Happiness, float Sleepiness, float LowMood, float Excitement,
        Tendency CurrentTendency, float NoInteractionSeconds, int NeglectPulses);

    // 用双精度累计时间和回落值，低帧率与高帧率走同一条曲线。
    private double _happy = 50, _sleepy = 20, _low = 10, _excited = 25;
    private double _elapsed, _decayedThrough, _unattended;
    private string? _identity;
    private long _sequence;
    private readonly long[] _lastToken = new long[Enum.GetValues<MoodEvent>().Length];

    public bool Enabled { get; private set; } = true;
    public float Happiness => (float)_happy;
    public float Sleepiness => (float)_sleepy;
    public float LowMood => (float)_low;
    public float Excitement => (float)_excited;
    public float NoInteractionSeconds => (float)_unattended;
    public int NeglectPulses { get; private set; }
    public MoodEvent? LastEvent { get; private set; }
    public Tendency CurrentTendency => DetermineTendency(Happiness, Sleepiness, LowMood, Excitement);
    public Snapshot Current => new(Happiness, Sleepiness, LowMood, Excitement,
        CurrentTendency, NoInteractionSeconds, NeglectPulses);

    internal void Configure(bool enabled, string? name, int persona, Guid design)
    {
        SetEnabled(enabled);
        var display = NpcNaming.EffectiveName(name, ((NpcBrain.Persona)persona).Pronoun());
        BindIdentity($"{display}|{persona}|{design:N}");
    }

    public void BindIdentity(string identity)
    {
        if (_identity != null && !string.Equals(_identity, identity, StringComparison.Ordinal))
            Reset();
        _identity = identity;
    }

    public void SetEnabled(bool enabled)
    {
        if (Enabled == enabled) return;
        Enabled = enabled;
        // 数值和计时冻结。重开后的首次采样不结算关闭期间的天气转换。
        _continuous = false;
    }

    public void Tick(float deltaSeconds, bool playerAfk = false)
    {
        if (!Enabled || !float.IsFinite(deltaSeconds) || deltaSeconds <= 0) return;
        var end = _elapsed + deltaSeconds;
        if (!playerAfk)
        {
            // 离线模拟可以一次传入一小时。依次结算经过的脉冲，再衰减剩余时长。
            var next = (NeglectPulses + 1) * NeglectPulseSeconds;
            while (NeglectPulses < MaxNeglectPulses && _unattended + deltaSeconds >= next)
            {
                DecayTo(_elapsed + next - _unattended);
                Apply(MoodEvent.被晾着, ++_sequence);
                NeglectPulses++;
                next += NeglectPulseSeconds;
            }
            _unattended += deltaSeconds;
        }
        _elapsed = end;
        if (_elapsed - _decayedThrough >= 1) DecayTo(Math.Floor(_elapsed));
    }

    private void DecayTo(double time)
    {
        if (time <= _decayedThrough) return;
        var factor = Math.Pow(0.5, (time - _decayedThrough) / DecayHalfLifeSeconds);
        _happy = 50 + (_happy - 50) * factor;
        _sleepy = 20 + (_sleepy - 20) * factor;
        _low = 10 + (_low - 10) * factor;
        _excited = 25 + (_excited - 25) * factor;
        _decayedThrough = time;
    }

    // 调用者只在现有回应成功后通知。无数值增益的问答、选中、社交也会重新计时。
    internal void NotifyInteraction(MoodEvent kind = MoodEvent.有效陪伴)
    {
        if (!Enabled || !_available) return;
        DecayTo(_elapsed);
        Apply(kind, ++_sequence);
        _unattended = 0;
        NeglectPulses = 0;
    }

    // 每种事件只保留最后一个单调递增的令牌。旧回调、重复帧都不能再次入账。
    private bool Apply(MoodEvent kind, long token)
    {
        if (!Enabled || token <= _lastToken[(int)kind]) return false;
        _lastToken[(int)kind] = token;
        var (happy, sleepy, low, excited) = kind switch
        {
            MoodEvent.持续行进 or MoodEvent.夜间行进 or MoodEvent.夜深 => (0, 1.5 * Rates(_persona).Fatigue, 0, 0),
            MoodEvent.坐下休息 => (0, -Math.Min(Math.Max(0, _sleepy - 20), 4 * Rates(_persona).Recovery), 0, 0),
            MoodEvent.雨天共处 => (-3, 2, 2, -1),
            MoodEvent.雨停 => (4, -1, -3, 2),
            MoodEvent.黄昏共处 => (5, -1, -1, 4),
            MoodEvent.被夸赞 => (8, -1, -5, 5),
            MoodEvent.被摸头 => (6, -1, -3, 2),
            MoodEvent.被晾着 => (-3, 1, 4, -2),
            _ => (0, 0, 0, 0),
        };
        var before = (_happy, _sleepy, _low, _excited);
        _happy = Math.Clamp(_happy + happy, 0, 100);
        _sleepy = Math.Clamp(_sleepy + sleepy, 0, 100);
        _low = Math.Clamp(_low + low, 0, 100);
        _excited = Math.Clamp(_excited + excited, 0, 100);
        Record(kind, _decayedThrough, before._happy, before._sleepy, before._low, before._excited);
        return true;
    }

    public void Reset()
    {
        (_happy, _sleepy, _low, _excited) = (50, 20, 10, 25);
        _elapsed = _decayedThrough = _unattended = 0;
        NeglectPulses = 0;
        LastEvent = null;
        Array.Clear(_history);
        HistoryCount = _head = 0;
        _effort = _rest = 0;
        _sequence = 0;
        Array.Clear(_lastToken);
        _environment = default;
        _continuous = false;
        _olderEvent = _newerEvent = double.NegativeInfinity;
    }

    public static Tendency DetermineTendency(float happiness, float sleepiness, float lowMood, float excitement)
    {
        if (sleepiness >= 60 && sleepiness >= excitement + 10) return Tendency.困倦;
        if (lowMood >= 55 && happiness < lowMood + 10) return Tendency.低落;
        if (excitement >= 60) return Tendency.兴奋;
        if (happiness >= 60 && lowMood < 45) return Tendency.开心;
        return Tendency.平静;
    }
}
