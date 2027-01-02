namespace SmartNpc.Core;

public sealed partial class NpcMoodState
{
    public enum Activity { 静候, 行进, 休息中, 等待坐姿, 暂无有效角色, 暂停控制, 恢复中 }
    public readonly record struct Change(MoodEvent Kind, DateTime Time, double At,
        float Happiness, float Sleepiness, float LowMood, float Excitement)
    {
        public bool Changed => Happiness != 0 || Sleepiness != 0 || LowMood != 0 || Excitement != 0;
    }

    // 仅保留本角色最近八条。At 采用有效在场时间，Time 仅供显示。
    private readonly Change[] _history = new Change[8];
    private int _head;
    public int HistoryCount { get; private set; }
    public Change Recent(int index)
        => (uint)index < HistoryCount ? _history[(_head - index - 1 + _history.Length) % _history.Length]
            : throw new ArgumentOutOfRangeException(nameof(index));

    public Change? LastChange(double withinSeconds)
    {
        for (int i = 0; i < HistoryCount; ++i)
        {
            var ev = Recent(i);
            if (_elapsed - ev.At > withinSeconds) break;
            if (ev.Changed) return ev;
        }
        return null;
    }

    private void Record(MoodEvent kind, double at, double happy, double sleepy, double low, double excited)
    {
        _history[_head] = new(kind, DateTime.Now, at, (float)(_happy - happy),
            (float)(_sleepy - sleepy), (float)(_low - low), (float)(_excited - excited));
        _head = (_head + 1) % _history.Length;
        HistoryCount = Math.Min(_history.Length, HistoryCount + 1);
        LastEvent = kind;
    }

    public Activity Mode { get; private set; } = Activity.暂无有效角色;
    public bool? Night { get; private set; }
    public bool Resting => Mode is Activity.休息中 or Activity.等待坐姿;
    public float ActivitySeconds => (float)_effort;
    public float RestSeconds => (float)_rest;
    private double _effort, _rest;
    private NpcBrain.Persona _persona;

    // 性格只调节疲劳和坐姿恢复，不影响天气、互动、半衰期或无互动次数。
    internal static (double Fatigue, double Recovery) Rates(NpcBrain.Persona persona) => persona switch
    {
        NpcBrain.Persona.安静 => (1.00, 1.10),
        NpcBrain.Persona.元气 => (0.90, 1.10),
        NpcBrain.Persona.傲娇 => (1.05, 1.00),
        NpcBrain.Persona.弱气 => (1.10, 0.95),
        NpcBrain.Persona.儒雅 => (1.00, 1.05),
        NpcBrain.Persona.痞气 => (0.95, 1.00),
        NpcBrain.Persona.冷峻 => (0.95, 0.95),
        NpcBrain.Persona.憨直 => (0.90, 1.05),
        _ => (1, 1),
    };

    internal void SetActivity(NpcBrain.Persona persona, bool moving, bool afk, bool seated, bool? night)
    {
        if (!Enabled) return;
        _persona = persona;
        Night = night;
        Mode = afk ? seated && !moving ? Activity.休息中 : Activity.等待坐姿
            : moving ? Activity.行进 : Activity.静候;
        // 坐姿丢失时 TickLive 只作自然回落，不能把中断前的秒数带到下一次入座。
        if (Mode != Activity.休息中) _rest = 0;
    }

    // 一个有效分钟结算一次。白天静止会慢慢消除未结算的疲劳，夜间原地也有少量困意。
    private void TickLive(float delta, bool afk)
    {
        if (Mode is not (Activity.休息中 or Activity.行进 or Activity.静候))
        {
            Tick(delta, afk);
            return;
        }
        // 游戏帧正常只走一次。离线长样本也按发生顺序处理回落和阈值。
        double left = delta;
        while (left > 0)
        {
            var step = (float)Math.Min(1, left);
            Tick(step, afk);
            AdvanceRhythm(step);
            left -= step;
        }
    }

    private void AdvanceRhythm(double seconds)
    {
        if (Mode == Activity.休息中)
        {
            _effort = 0;
            _rest += seconds;
            if (_rest >= 60)
            {
                _rest -= 60;
                DecayTo(_elapsed);
                if (_sleepy > 20)
                    Apply(MoodEvent.坐下休息, ++_sequence);
            }
            return;
        }
        if (Mode is not (Activity.静候 or Activity.行进)) return;
        var speed = (Mode == Activity.行进 ? 1d : 0d) + (Night == true ? .5d : 0d);
        _effort = Math.Max(0, _effort + seconds * (speed == 0 ? -.5d : speed));
        if (_effort >= 60)
        {
            _effort -= 60;
            DecayTo(_elapsed);
            if (_sleepy < 100)
                Apply(Night == true ? Mode == Activity.行进 ? MoodEvent.夜间行进 : MoodEvent.夜深
                    : MoodEvent.持续行进, ++_sequence);
        }
    }

    // 轻微变化参与面板与主动问答。待机小动作依旧只看原来的强倾向。
    public Tendency Tone => CurrentTendency != Tendency.平静 ? CurrentTendency
        : Sleepiness >= 32 ? Tendency.困倦
        : LowMood >= 16 && Happiness < 50 ? Tendency.低落
        : Excitement >= 40 ? Tendency.兴奋
        : Happiness >= 55 ? Tendency.开心 : Tendency.平静;

    public bool Mild => CurrentTendency == Tendency.平静 && Tone != Tendency.平静;

    // 普通陪伴或自然疲劳不覆盖最近一次有具体语义的经历。
    internal MoodEvent? ReplyEvent()
    {
        for (int i = 0; i < HistoryCount; ++i)
        {
            var ev = Recent(i);
            if (_elapsed - ev.At > 180) break;
            if (ev.Kind is MoodEvent.有效陪伴 or MoodEvent.持续行进 or MoodEvent.夜间行进 or MoodEvent.夜深) continue;
            return ev.Kind;
        }
        return null;
    }
}
