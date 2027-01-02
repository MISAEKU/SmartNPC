using Dalamud.Bindings.ImGui;
using SmartNpc.Core;
using static SmartNpc.UI.NpcUi;

namespace SmartNpc.UI;

public sealed unsafe partial class ConfigWindow
{
    // 只记录本次窗口的试演选择，不写入角色或队伍配置。
    private int _speaker, _listener = 1, _topic, _story;
    private static readonly string[] SocialPages = ["参与伙伴", "剧本试演", "自动开场"];
    private int _socialPage;
    private long _resetNoticeUntil;

    // 开关和结束按钮保留在滚动区上方，方便试演时随时停止。
    private void DrawSocialHeader(bool navigation = true)
    {
        var enabled = _config.SocialEnabled;
        var social = _controller.Social;
        if (Fields.Checkbox(nameof(Configuration.SocialEnabled), "启用伙伴社交", ref enabled))
        {
            _config.SocialEnabled = Edited(enabled);
            if (!enabled) social.Stop();
        }
        BesideIfFits("结束本段");
        ImGui.BeginDisabled(!social.Busy);
        if (ImGui.Button("结束本段")) social.Stop();
        ImGui.EndDisabled();
        BesideIfFits("立即重置冷却");
        if (ImGui.Button("立即重置冷却"))
        {
            social.ResetCooldowns();
            _resetNoticeUntil = Environment.TickCount64 + 2000;
        }
        Hint("清除全队社交安静期和夸奖接话冷却，允许在原地再次闲聊。当前交谈会继续，本段结束后免冷却。");
        var status = enabled ? social.Status : "全队社交已关闭，仍可调整下方设置。";
        if (Environment.TickCount64 < _resetNoticeUntil)
            Wrapped(Jade, "社交冷却已重置" + (social.Busy ? "，当前交谈将继续。" : enabled ? "。" : "，全队社交仍关闭。"));
        else Wrapped(Gold, status);
        if (navigation) _socialPage = Navigation("social", SocialPages, _socialPage, secondary: true);
    }

    private void DrawSocial(int page)
    {
        var c = _config;
        var social = _controller.Social;
        if (page == 2)
        {
            DrawSocialTriggers();
            return;
        }
        if (page == 0) Note("勾选允许参与的角色。主 NPC 未召唤时，副 NPC 之间也能交谈。");
        if (page == 0) Note(NpcSocial.DistanceHint + "，双方需开启头顶气泡。");
        var slots = new string[Configuration.ActorCount];
        for (int i = 0; i < slots.Length; i++)
        {
            var slot = i == 0 ? null : c.SubNpcs[i - 1];
            var name = NpcNaming.EffectiveName(slot?.Name ?? c.NpcName, "未命名");
            slots[i] = $"{SlotNames[i]} · {name} · {NpcPersonas.Label(slot?.Persona ?? c.Persona)}";
            if (page != 0) continue;
            if (i > 0) ImGui.Separator();
            var join = slot?.JoinSocial ?? c.JoinSocial;
            if (Fields.Checkbox(nameof(Configuration.JoinSocial), $"##socialJoin{i}", ref join))
            {
                if (slot == null) c.JoinSocial = Edited(join);
                else slot.JoinSocial = Edited(join);
            }
            ImGui.SameLine();
            Wrapped(join ? Jade : Muted, slots[i]);
            if (c.SocialEnabled && join) Note(social.SlotStatus(i));
        }

        if (page == 0) return;
        SubLabel("选择剧本");
        ImGui.BeginDisabled(social.Busy);
        if (Pick("情景", ref _topic, NpcSocialLines.Topics)) _story = 0;
        Pick("故事", ref _story, NpcSocialLines.Titles[_topic]);
        Note(NpcSocialLines.Synopsis((SocialTopic)_topic, _story));
        SubLabel("选择伙伴");
        Pick("发起人", ref _speaker, slots);
        Pick(NpcSocialLines.Listener((SocialTopic)_topic), ref _listener, slots);
        if ((SocialTopic)_topic == SocialTopic.AskMood)
            Note("这里试演普通心情问答的双人接话。开启短期情绪后，右键「询问心情」可按直答内容触发多人接话。");
        else if (NpcSocialLines.IsInteraction((SocialTopic)_topic))
            Note("试演只读两句伙伴对白。右键互动时，乙先回答你，甲接话，乙再回答甲。");
        if (ImGui.SmallButton("交换两人")) (_speaker, _listener) = (_listener, _speaker);
        BesideIfFits("试演一段");
        bool Joined(int i) => i == 0 ? c.JoinSocial : c.SubNpcs[i - 1].JoinSocial;
        NpcBrain.Persona PersonaAt(int i) => (NpcBrain.Persona)(i == 0 ? c.Persona : c.SubNpcs[i - 1].Persona);
        var problem = !c.SocialEnabled ? "开启伙伴社交后可试演。"
            : _speaker == _listener ? "请选择两名不同的伙伴。"
            : !Joined(_speaker) || !Joined(_listener) ? "请先勾选两位伙伴参与社交。"
            : NpcSocialLines.Select((SocialTopic)_topic, _story, PersonaAt(_speaker), PersonaAt(_listener)) == null
                ? "这组性格没有完整接话，请更换伙伴或交换两人。" : null;
        ImGui.BeginDisabled(problem != null);
        if (ImGui.Button("试演一段")) social.Preview(_speaker, _listener, (SocialTopic)_topic, _story);
        ImGui.EndDisabled();
        ImGui.EndDisabled();
        Note(problem ?? $"双方需在场并开启气泡。{NpcSocial.DistanceHint}。试演不受天气、时段和自动开场选项限制，不计入历史。");
    }

    private void DrawSocialTriggers()
    {
        var c = _config;
        SubLabel("天气与时段");
        bool Toggle(string key, string title, bool value) => Fields.Checkbox(key, title, ref value) ? Edited(value) : value;
        c.SocialRain = Toggle(nameof(Configuration.SocialRain), "开始下雨", c.SocialRain);
        BesideIfFits("雨停", checkBox: true);
        c.SocialAfterRain = Toggle(nameof(Configuration.SocialAfterRain), "雨停", c.SocialAfterRain);
        BesideIfFits("落雪", checkBox: true);
        c.SocialSnow = Toggle(nameof(Configuration.SocialSnow), "落雪", c.SocialSnow);
        BesideIfFits("晴日", checkBox: true);
        c.SocialSunny = Toggle(nameof(Configuration.SocialSunny), "晴日", c.SocialSunny);
        Hint("白天 8～16 时从其他已知天气转为碧空或晴朗。雨后转晴优先讲雨停故事。");
        Note("双方需开启天气台词。只响应天气变化，进图时不触发。");
        c.SocialDawn = Toggle(nameof(Configuration.SocialDawn), "清晨", c.SocialDawn);
        BesideIfFits("黄昏", checkBox: true);
        c.SocialDusk = Toggle(nameof(Configuration.SocialDusk), "黄昏", c.SocialDusk);
        BesideIfFits("入夜", checkBox: true);
        c.SocialNight = Toggle(nameof(Configuration.SocialNight), "入夜", c.SocialNight);
        Note("双方需开启时段台词。沿用时段来源，进入 5 时、17 时或 19 时触发。");
        SubLabel("交谈与动作");
        c.SocialRest = Toggle(nameof(Configuration.SocialRest), "停留闲聊", c.SocialRest);
        Hint($"玩家停留 {NpcSocial.RestSeconds} 秒、伙伴站稳 {NpcSocial.StillSeconds} 秒即可尝试。未开口会重试。原地闲聊一次后，可点「立即重置冷却」再聊。");
        BesideIfFits("夸奖接话", checkBox: true);
        c.SocialPraise = Toggle(nameof(Configuration.SocialPraise), "夸奖接话", c.SocialPraise);
        Hint("保留被夸者对玩家的原回应，另一位伙伴随后接话。");
        c.SocialInteractions = Toggle(nameof(Configuration.SocialInteractions), "右键互动接话", c.SocialInteractions);
        Hint("招呼、天气、时间、心情、道谢、摸头、歇息。只影响伙伴接话，保留对玩家的直接回应。");
        var chance = c.MoodInteractionChancePercent;
        if (Fields.SliderInt(nameof(Configuration.MoodInteractionChancePercent), "心情直答接话概率", ref chance, 0, 100, "%d%%"))
            c.MoodInteractionChancePercent = Edited(chance);
        Hint("开启短期情绪与右键互动接话后，全队每次询问只抽一次。不同性格的在场伙伴依次接话，最后由被问者回应。");
        Note("心情接话独立判定，社交冷却期间也能触发，结束或中断均不改变原冷却。");
        Note("0% 仅直答。100% 时符合参与、气泡和距离条件的伙伴依次接话，每种性格一句。");
        c.SocialGestures = !Toggle(nameof(Configuration.SocialGestures), "仅说话和互看", !c.SocialGestures);
        Hint("勾选后不做社交小动作。语音、口型、气泡仍使用各自的设置。");

        SubLabel("开场间隔");
        int min = c.SocialMinSeconds, max = c.SocialMaxSeconds;
        if (ImGui.BeginCombo("间隔预设", (min, max) switch
            { (300, 480) => "安静", (120, 240) => "日常", (60, 100) => "活跃", _ => "自定义" }))
        {
            if (ImGui.Selectable("安静 · 5～8 分钟")) (min, max) = (300, 480);
            if (ImGui.Selectable("日常 · 2～4 分钟")) (min, max) = (120, 240);
            if (ImGui.Selectable("活跃 · 60～100 秒")) (min, max) = (60, 100);
            ImGui.EndCombo();
        }
        if (ParameterHelp.Hovered) ParameterHelp.Choice("SocialPreset", $"{min}～{max} 秒");
        Fields.InputInt(nameof(Configuration.SocialMinSeconds), "最短间隔（秒）", ref min, 30, max);
        Fields.InputInt(nameof(Configuration.SocialMaxSeconds), "最长间隔（秒）", ref max, min, 1800);
        max = Math.Clamp(max, min, 1800);
        if (min != c.SocialMinSeconds || max != c.SocialMaxSeconds)
            (c.SocialMinSeconds, c.SocialMaxSeconds) = Edited((min, max));
        Note("从上段结束时起算，可自定义 30～1800 秒。等当前气泡结束即可参与，无需等待单人台词冷却。");
    }

    private static bool Pick(string label, ref int selected, string[] options)
    {
        if (!ImGui.BeginCombo(label, options[selected])) return false;
        int old = selected;
        for (int i = 0; i < options.Length; i++)
            if (ImGui.Selectable($"{options[i]}##choice{i}", i == selected)) selected = i;
        ImGui.EndCombo();
        return old != selected;
    }
}
