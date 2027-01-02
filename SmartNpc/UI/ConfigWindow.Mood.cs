using System.Numerics;
using Dalamud.Bindings.ImGui;
using SmartNpc.Core;
using static SmartNpc.UI.NpcUi;

namespace SmartNpc.UI;

public sealed unsafe partial class ConfigWindow
{
    internal const string MoodTitle = "短期情绪与语气";

    private NpcMoodState? MoodForSlot(int slot)
        => slot == 0 ? _controller.Mood : _controller.SubNpcs?.MoodOf(slot - 1);

    private void DrawMoodSettings()
    {
        var enabled = _config.ShortTermMoodEnabled;
        if (Fields.Checkbox(nameof(Configuration.ShortTermMoodEnabled), "启用短期情绪与语气##shortMood", ref enabled))
            _config.ShortTermMoodEnabled = Edited(enabled);
        Hint("影响询问心情、台词和待机小动作。互动、天气、行进、夜晚和坐下休息都会影响状态。");
        Note(enabled ? "全队共用开关。每位角色的状态只保留到插件卸载，关闭时冻结。"
            : "全队状态已冻结。台词和动作使用原有规则，重新开启后从冻结点继续。");

        Note($"心情直答接话概率 {_config.MoodInteractionChancePercent}% · 在「伙伴社交 → 自动开场」中调整。");
        var current = MoodForSlot(_slot);
        if (current == null) { Note("等待角色初始化。"); return; }

        var snapshot = current.Current;
        SubLabel($"{SlotNames[_slot]} · 当前倾向  {ToneLabel(current)}");
        var flash = current.LastChange(5);
        if (!current.Active || flash is { } recent && (DateTime.Now - recent.Time).TotalSeconds is < 0 or > 5)
            flash = null;
        DrawMoodBar("开心", snapshot.Happiness, 0xFF7BCB8B, flash?.Happiness);
        DrawMoodBar("困倦", snapshot.Sleepiness, 0xFFB39DDB, flash?.Sleepiness);
        DrawMoodBar("低落", snapshot.LowMood, 0xFF8FA9C4, flash?.LowMood);
        DrawMoodBar("兴奋", snapshot.Excitement, 0xFF5CC8F2, flash?.Excitement);
        Note(ExplainTone(current));
        Note(ExplainClock(current));
        if (current.HistoryCount == 0) Note("最近事件　暂无");
        else Wrapped(Gold, "最近事件　" + EventText(current.Recent(0)));
        if (_config.ShowAdvancedSettings)
        {
            Note($"雨天共处 {current.RainSeconds:0} 秒    黄昏共处 {current.DuskSeconds:0} 秒");
            Note($"无互动 {snapshot.NoInteractionSeconds / 60f:0.#} 分钟    被晾着 {snapshot.NeglectPulses}/{NpcMoodState.MaxNeglectPulses} 次");
            Note($"活动折算 {current.ActivitySeconds:0.#} / 60 秒    坐姿恢复 {current.RestSeconds:0.#} / 60 秒");
        }

        if (ImGui.Button("重置当前角色##moodResetCurrent")) current.Reset();
        Hint("当前角色的四项数值和事件计时将立即恢复初始值。");
        BesideIfFits("重置全部短期状态");
        if (ImGui.Button("重置全部短期状态##moodResetAll")) _controller.ResetAllMoods();
        Hint("包括未召唤的伙伴。配置、外观、台词和关系数据保持不变。");
        Note("重置只清空本次运行中的短期状态、计时和记录。");
        if (current.HistoryCount > 0 && Header("情绪记录 · 最近 8 条", _query.Length > 0))
        {
            Note("本地时间，最新在前。增减为事件生效时的实际变化，自然回落另计。");
            for (int i = 0; i < current.HistoryCount; ++i) Note(EventText(current.Recent(i)));
        }

        bool header = false;
        for (int i = 0; i < Configuration.ActorCount; i++)
        {
            if (i == _slot || i > 0 && !_config.SubNpcs[i - 1].Enabled && !Present(i)) continue;
            var state = MoodForSlot(i);
            if (state == null) continue;
            if (!header) SubLabel("其他角色");
            header = true;
            Note($"{SlotLabel(i, false)} · {ToneLabel(state)}");
            Note($"开心 {state.Happiness:0}    困倦 {state.Sleepiness:0}    低落 {state.LowMood:0}    兴奋 {state.Excitement:0}");
        }
    }

    private static string ToneLabel(NpcMoodState m) => m.Mild ? $"轻微{m.Tone}" : m.Tone.ToString();

    private static string ExplainTone(NpcMoodState m)
    {
        if (m.Tone == NpcMoodState.Tendency.平静) return "当前数值尚未形成明显倾向。";
        if (m.Mild) return m.Tone switch
        {
            NpcMoodState.Tendency.低落 => "低落达到 16，开心低于 50，有一点失落。",
            NpcMoodState.Tendency.困倦 => "困倦达到 32，开始显出疲态。",
            NpcMoodState.Tendency.兴奋 => "兴奋达到 40，开始期待接下来的事。",
            _ => "开心达到 55，语气稍微轻快。",
        };
        return m.Tone switch
        {
            NpcMoodState.Tendency.困倦 => "困倦达到 60，且比兴奋至少高 10。",
            NpcMoodState.Tendency.低落 => "低落达到 55，开心未比低落高出 10。",
            NpcMoodState.Tendency.兴奋 => "兴奋达到 60，困倦和低落没有占上风。",
            _ => "开心达到 60，低落低于 45。",
        };
    }

    private static string ExplainClock(NpcMoodState m)
    {
        if (!m.Enabled) return "已关闭，全部计时与自然回落暂停。";
        if (!m.Active) return m.Mode switch
        {
            NpcMoodState.Activity.恢复中 => "角色恢复中，暂不计时。",
            NpcMoodState.Activity.暂停控制 => "角色控制权受限，暂不计时。",
            _ => "角色未在场或暂不可用，暂不计时。",
        };
        var rhythm = m.Mode switch
        {
            NpcMoodState.Activity.休息中 => "已坐下，每分钟缓解额外困倦。无互动计时暂停。",
            NpcMoodState.Activity.等待坐姿 => "休息中，尚未确认坐姿。无互动计时与额外恢复暂停。",
            _ => (m.Night switch { true => "艾时夜间", false => "艾时白天", _ => "艾时未知" })
                + (m.Mode == NpcMoodState.Activity.行进 ? " · 行进中，逐渐积累困倦。"
                    : m.Night == true ? " · 静候中，缓慢积累困倦。" : " · 静候中。"),
        };
        return rhythm + "自然回落生效，偏离初始值的部分每 30 分钟减半。";
    }

    private static string Delta(float value) => MathF.Abs(value) is > 0 and < .005f
        ? (value > 0 ? "+<0.01" : "−<0.01") : value.ToString("+0.##;-0.##;0");

    private static string EventText(NpcMoodState.Change ev)
    {
        var text = $"{ev.Time:HH:mm:ss}  {ev.Kind}";
        if (!ev.Changed) return text + (ev.Kind == NpcMoodState.MoodEvent.有效陪伴 ? " · 无互动计时归零" : " · 数值未变");
        if (ev.Happiness != 0) text += $"  开心 {Delta(ev.Happiness)}";
        if (ev.Sleepiness != 0) text += $"  困倦 {Delta(ev.Sleepiness)}";
        if (ev.LowMood != 0) text += $"  低落 {Delta(ev.LowMood)}";
        if (ev.Excitement != 0) text += $"  兴奋 {Delta(ev.Excitement)}";
        return text;
    }

    private static void DrawMoodBar(string label, float value, uint color, float? change)
    {
        if (change is > 0 or < 0)
        {
            label += $"  {Delta(change.Value)}";
            color = change > 0 ? 0xFF5196CD : 0xFFCB9164;
        }
        ImGui.PushStyleColor(ImGuiCol.PlotHistogram, color);
        try
        {
            ImGui.ProgressBar(value / 100f, new Vector2(-1f, ImGui.GetFrameHeight()), $"{label}  {value:0.#}");
        }
        finally { ImGui.PopStyleColor(); }
    }
}
