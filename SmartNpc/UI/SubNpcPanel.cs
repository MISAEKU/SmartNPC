using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using SmartNpc.Core;
using static SmartNpc.UI.NpcUi;

namespace SmartNpc.UI;

/// <summary>
/// 单个副 NPC 的角色设置。
///
/// <para>外观、台词、待机姿势使用一次复制。带可空覆盖值的分组可以恢复跟随主 NPC，
/// 编辑后仅覆盖当前项。语音和气泡单独按组继承。</para>
///
/// <para>改动即时生效（主循环 PushRuntimeSettings 每帧直推）；改动后 1.5 秒自动落盘。</para>
/// </summary>
public sealed unsafe class SubNpcPanel
{
    private readonly Configuration _config;
    private readonly NpcController _controller;
    private readonly int _slot;
    internal SettingFields Fields { get; }
    private int _lastPersona = -1;

    public SubNpcPanel(int slot, Configuration config, NpcController controller)
    {
        _slot       = slot;
        Fields = new(config, slot + 1) { DescribeEdit = label => DescribeEdit?.Invoke(label) };
        _config     = config;
        _controller = controller;
    }

    private SubNpcSetting S
        => _config.SubNpcs[Math.Clamp(_slot, 0, _config.SubNpcs.Count - 1)];

    private Configuration M => _config;

    /// <summary>任何会改配置的控件都调一下：1.5 秒后自动落盘。</summary>
    private void Touch() => _controller.QueueSave();
    internal Action<string>? DescribeEdit { get; init; }

    internal void DrawSlotSwitch()
    {
        var s = S;
        var enabled = s.Enabled;
        if (Fields.Checkbox(nameof(SubNpcSetting.Enabled), "启用槽位", ref enabled))
        { s.Enabled = enabled; Touch(); }
        Hint("启用后允许召唤。取消勾选不会送走已在场的伙伴。启动选项在「全局设置」。");
    }

    internal void DrawCopySettings(bool expanded = false)
    {
        if (!expanded && !Header("复制主 NPC 设置", false)) return;
        Note("保留名字和站位，覆盖性格、称谓、外观、台词和待机姿势。移动、视线、演员、动画、语音和气泡等设置将沿用主 NPC。");
        ImGui.BeginDisabled(_controller.SubNpcs == null);
        try
        {
            if (ImGui.Button("确认复制到当前副槽", new Vector2(-1f, 0f)))
            {
                DescribeEdit?.Invoke("复制主 NPC 设置");
                _controller.SubNpcs?.CopyFromMain(_slot);
            }
        }
        finally { ImGui.EndDisabled(); }
    }

    internal void DrawSection(ActorSection section)
    {
        var s = S;
        switch (section)
        {
            case ActorSection.Identity: DrawBasics(s); break;
            case ActorSection.Appearance: DrawDesign(s); break;
            case ActorSection.Follow: DrawFollow(s); break;
            case ActorSection.Avoidance: DrawAvoid(s); break;
            case ActorSection.Pose: DrawIdlePose(s); break;
            case ActorSection.Idle: DrawIdleRhythm(s); break;
            case ActorSection.Dialogue: DrawLines(s); break;
            case ActorSection.Voice: DrawVoiceBalloon(s); break;
            case ActorSection.Actions: DrawActions(); break;
            case ActorSection.ActorControl: DrawSlappy(s); break;
            case ActorSection.Animation: DrawAnim(s); break;
        }
    }

    // ── 通用小组件 ──────────────────────────────────────────────

    private void MainSettingsButton(string label, string key, string tip, Action apply)
    {
        if (ImGui.Button($"{label}##fmb{key}", new Vector2(-1f, 0f)))
        { DescribeEdit?.Invoke(label); apply(); Touch(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
        ImGui.Spacing();
    }

    // ── 基本信息（名字不跟随主 —— 名字是这个 NPC 的身份）──────────

    private void DrawBasics(SubNpcSetting s)
    {
        var name = s.Name ?? string.Empty;
        if (ImGui.InputText($"显示名字##wname{_slot}", ref name, 24))
        { s.Name = name; Touch(); }
        ParameterHelp.Choice(nameof(SubNpcSetting.Name), string.IsNullOrEmpty(name) ? "留空" : name);

        var picked = PersonaPicker(s.Persona, ref _lastPersona);
        if (picked >= 0) { s.Persona = picked; Touch(); }
        ImGui.Spacing();

        var title = s.PlayerTitle ?? string.Empty;
        if (ImGui.InputText($"玩家称谓##wtitle{_slot}", ref title, 24))
        { s.PlayerTitle = title; Touch(); }
        ParameterHelp.Choice(nameof(Configuration.PlayerTitle), string.IsNullOrEmpty(title) ? "主人" : title);
    }

    // ── 外观与召唤（设计 + 「跟随主」按钮）───────────────────────

    private void DrawDesign(SubNpcSetting s)
    {
        if (_controller.SubNpcs is { } manager)
            MainSettingsButton("复制主 NPC 的外观设计", $"design{_slot}",
                "只复制设计，之后仍可单独换。主 NPC 未选设计时，下次召唤使用玩家外观。",
                () => manager.CopyMainDesign(_slot));

        DesignPicker(_controller, s.GlamourerDesignId, _slot, s.GlamourerDesignName);

        // v0.18.69.23 四轮补漏：换区自动重召唤（可空覆盖，null = 主配置值）。
        // 主页放在「外观与召唤」组，副页同位。
        var autoRespawn = s.AutoRespawnAfterZoneChange ?? M.AutoRespawnAfterZoneChange;
        if (Fields.Checkbox(nameof(Configuration.AutoRespawnAfterZoneChange), $"换区后自动召唤##wautorespawn{_slot}", ref autoRespawn))
        { s.AutoRespawnAfterZoneChange = autoRespawn; Touch(); }
        Hint(Tips.Respawn);
    }

    // ── 性格与台词（开关/节奏照主页文案与量程；组按钮 = 抄主配置）──

    private void DrawLines(SubNpcSetting s)
    {
        MainSettingsButton("复制主 NPC 的台词设置",
            $"lines{_slot}",
            Tips.CopyGroup,
            () =>
            {
                s.AutoChatter          = M.AutoChatter;
                s.AvoidRepeatedLines   = M.AvoidRepeatedLines;
                s.WeatherLines         = M.WeatherLines;
                s.WeatherNameLines     = M.WeatherNameLines;
                s.SpecialWeatherLines  = M.SpecialWeatherLines;
                s.DayPhaseLines        = M.DayPhaseLines;
                s.CombatLines          = M.CombatLines;
                s.TouchLines           = M.TouchLines;
                s.JobLines             = M.JobLines;
                s.SceneReactions       = M.SceneReactions;
                s.EmoteReactions       = M.EmoteReactions;
                s.LineCooldownSeconds  = M.LineCooldownSeconds;
                s.LineCooldownMaxSeconds = M.LineCooldownMaxSeconds;
                s.CloseTouchDistance   = M.CloseTouchDistance;
                s.GestureChancePercent = M.GestureChancePercent;
            });

        var chatter = s.AutoChatter;
        if (Fields.Checkbox(nameof(Configuration.AutoChatter), $"自动闲聊##wchatter{_slot}", ref chatter))
        { s.AutoChatter = chatter; Touch(); }

        var avoidRepeat = s.AvoidRepeatedLines;
        if (Fields.Checkbox(nameof(Configuration.AvoidRepeatedLines), $"台词防重复##avoidRepeat{_slot}", ref avoidRepeat))
        { s.AvoidRepeatedLines = avoidRepeat; Touch(); }
        Hint(Tips.Repeat);

        var weather = s.WeatherLines;
        if (Fields.Checkbox(nameof(Configuration.WeatherLines), $"天气台词##ww{_slot}", ref weather)) { s.WeatherLines = weather; Touch(); }
        BesideIfFits("时段台词", checkBox: true);
        var dayPhase = s.DayPhaseLines;
        if (Fields.Checkbox(nameof(Configuration.DayPhaseLines), $"时段台词##wdp{_slot}", ref dayPhase)) { s.DayPhaseLines = dayPhase; Touch(); }
        BesideIfFits("战斗台词", checkBox: true);
        var combat = s.CombatLines;
        if (Fields.Checkbox(nameof(Configuration.CombatLines), $"战斗台词##wc{_slot}", ref combat)) { s.CombatLines = combat; Touch(); }
        var touch = s.TouchLines;
        if (Fields.Checkbox(nameof(Configuration.TouchLines), $"互动台词##wt{_slot}", ref touch)) { s.TouchLines = touch; Touch(); }
        Hint(Tips.Interaction);

        BesideIfFits("换职业台词", checkBox: true);
        var job = s.JobLines;
        if (Fields.Checkbox(nameof(Configuration.JobLines), $"换职业台词##wjob{_slot}", ref job)) { s.JobLines = job; Touch(); }
        Hint(Tips.Job);

        var wName = s.WeatherNameLines;
        if (Fields.Checkbox(nameof(Configuration.WeatherNameLines), $"使用游戏天气名称##wwn{_slot}", ref wName)) { s.WeatherNameLines = wName; Touch(); }
        Hint(Tips.Weather);

        BesideIfFits("副本特殊天气台词", checkBox: true);
        var wSpecial = s.SpecialWeatherLines;
        if (Fields.Checkbox(nameof(Configuration.SpecialWeatherLines), $"副本特殊天气台词##wwsp{_slot}", ref wSpecial)) { s.SpecialWeatherLines = wSpecial; Touch(); }
        Hint(Tips.SpecialWeather);

        var scene = s.SceneReactions;
        if (Fields.Checkbox(nameof(Configuration.SceneReactions), $"对战斗 / 生产有反应##wscene{_slot}", ref scene))
        { s.SceneReactions = scene; Touch(); }

        // 量程与主页一致（0~60 / 0.05~6 / 0~100）。
        if (Fields.Advanced)
        {
            var cooldown = s.LineCooldownSeconds;
            if (Fields.SliderFloat(nameof(Configuration.LineCooldownSeconds), $"台词最短间隔##wcd{_slot}", ref cooldown, 0f, 60f, "%.0f 秒"))
            { s.LineCooldownSeconds = cooldown; Touch(); }
            Hint(Tips.Cooldown);

            var cooldownMax = MathF.Max(s.LineCooldownMaxSeconds, s.LineCooldownSeconds);
            if (Fields.SliderFloat(nameof(Configuration.LineCooldownMaxSeconds), $"台词最长间隔##wcdmax{_slot}", ref cooldownMax, cooldown, Configuration.MaxLineIntervalSeconds, "%.0f 秒"))
            { s.LineCooldownMaxSeconds = Math.Clamp(cooldownMax, cooldown, Configuration.MaxLineIntervalSeconds); Touch(); }

            var closeDist = s.CloseTouchDistance;
            if (Fields.SliderFloat(nameof(Configuration.CloseTouchDistance), $"贴近触发距离##wclose{_slot}", ref closeDist, 0.05f, 8f, "%.2f 米"))
            { s.CloseTouchDistance = closeDist; Touch(); }
            Hint(Tips.Close);

            var gChance = s.GestureChancePercent;
            if (Fields.SliderFloat(nameof(Configuration.GestureChancePercent), $"说话时做动作的概率##wgch{_slot}", ref gChance, 0f, 100f, "%.0f%%"))
            { s.GestureChancePercent = gChance; Touch(); }
            Hint(Tips.Gesture);
        }

        var emoteReact = s.EmoteReactions;
        if (Fields.Checkbox(nameof(Configuration.EmoteReactions), $"回应表情动作##wemote{_slot}", ref emoteReact))
        { s.EmoteReactions = emoteReact; Touch(); }
        Hint(Tips.Emote);

        var manager = _controller.SubNpcs;
        if (DrawSamples(manager?.InteractionBrain(_slot) != null) is { } topic)
            manager?.TrySpeak(_slot, topic);
    }

    // ── 待机姿势（与主页「待机姿势」小节同款：下拉 + 节奏 + 组按钮）──

    private void DrawIdlePose(SubNpcSetting s)
    {
        MainSettingsButton("复制主 NPC 的待机姿势",
            $"idle{_slot}",
            Tips.CopyGroup,
            () =>
            {
                s.IdleEmoteRowId    = M.IdleEmoteRowId;
                s.IdleEmoteName     = M.IdleEmoteName;
                s.IdleAutoRandom    = M.IdleAutoRandom;
                s.IdleRelaxSeconds  = M.IdleRelaxSeconds;
                s.IdleSwitchSeconds = M.IdleSwitchSeconds;
            });

        var choices = _controller.GetIdleEmotes();

        var idleName = "游戏默认待机";
        if (s.IdleEmoteRowId != 0)
        {
            var match = choices.FirstOrDefault(c => c.EmoteRowId == s.IdleEmoteRowId);
            idleName = match?.Name
                       ?? (string.IsNullOrEmpty(s.IdleEmoteName) ? $"#{s.IdleEmoteRowId}" : s.IdleEmoteName);
        }

        if (ImGui.BeginCombo($"待机姿势##widle{_slot}", idleName))
        {
            if (ImGui.Selectable($"游戏默认待机##widleNone{_slot}", s.IdleEmoteRowId == 0))
            {
                s.IdleEmoteRowId = 0;
                s.IdleEmoteName  = string.Empty;
                Touch();
            }

            foreach (var c in choices)
            {
                if (!ImGui.Selectable($"{c.Name}##widle{_slot}_{c.EmoteRowId}", c.EmoteRowId == s.IdleEmoteRowId))
                    continue;
                s.IdleEmoteRowId = c.EmoteRowId;
                s.IdleEmoteName  = c.Name;
                Touch();
            }

            ImGui.EndCombo();
        }

        ParameterHelp.Choice(nameof(Configuration.IdleEmoteRowId), idleName);
        // 量程与主页一致（0~120 / 5~300）。
        var autoRandom = s.IdleAutoRandom;
        if (Fields.Checkbox(nameof(Configuration.IdleAutoRandom), $"随机切换姿势##wrandom{_slot}", ref autoRandom))
        { s.IdleAutoRandom = autoRandom; Touch(); }

        if (!Fields.Advanced) return;
        var relax = Math.Clamp(s.IdleRelaxSeconds, 0f, 120f);
        if (Fields.SliderFloat(nameof(Configuration.IdleRelaxSeconds), $"待机前等待##wrelax{_slot}", ref relax, 0f, 120f, "%.0f 秒"))
        { s.IdleRelaxSeconds = Math.Clamp(relax, 0f, 600f); Touch(); }
        Hint(Tips.IdleDelay);

        if (s.IdleAutoRandom)
        {
            var switchSec = Math.Clamp(s.IdleSwitchSeconds, 5f, 300f);
            if (Fields.SliderFloat(nameof(Configuration.IdleSwitchSeconds), $"随机切换间隔##wswitch{_slot}", ref switchSec, 5f, 300f, "%.0f 秒"))
            { s.IdleSwitchSeconds = Math.Clamp(switchSec, 5f, 600f); Touch(); }
        }
        else Fields.ExplainHidden("随机切换间隔", "先开启「随机切换姿势」。");
    }

    // ── 跟随与瞬移（量程 1:1 照主页「跟随与瞬移」组）──────────────

    private void DrawFollow(SubNpcSetting s)
    {
        MainSettingsButton("沿用主 NPC 设置",
            $"follow{_slot}",
            Tips.InheritGroup,
            () =>
            {
                s.FollowEnabled = null;
                s.MirrorPlayerJump = null;
                s.ArriveDistance = s.VerticalArriveDistance = s.RunDistance = null;
                s.SecondaryArriveDistance = null;
                s.SpeedScale           = null;
                s.FollowStrength       = null;
                s.FollowHeightLimit    = null;
                s.FollowRadius         = null;
                s.FollowAgainDistance  = null;
                s.WalkDistance         = null;
                s.TeleportDistance     = null;
                s.TeleportHeight       = null;
                s.StuckTeleportSeconds = null;
            });

        SubLabel("跟随");
        var follow = s.FollowEnabled ?? M.FollowEnabled;
        if (Fields.Checkbox(nameof(Configuration.FollowEnabled), $"启用跟随##followEnabled{_slot}", ref follow))
        { s.FollowEnabled = follow; Touch(); }

        Hint(Tips.Follow);
        var mirror = s.MirrorPlayerJump ?? M.MirrorPlayerJump;
        if (Fields.Checkbox(nameof(Configuration.MirrorPlayerJump), $"跟随玩家一起跳跃##mirrorJump{_slot}", ref mirror))
        { s.MirrorPlayerJump = mirror; Touch(); }
        if (s.MirrorPlayerJump.HasValue)
        {
            BesideIfFits("沿用主 NPC 跟跳");
            if (ImGui.SmallButton($"沿用主 NPC 跟跳##mirrorReset{_slot}"))
            { s.MirrorPlayerJump = null; Touch(); }
        }
        Hint(Tips.MirrorJump);
        var side = Math.Clamp(s.FollowSide, -6f, 6f);
        var behind = Math.Clamp(s.FollowBehind, -6f, 6f);
        if (ConfigWindow.DrawFormationPreset($"sub{_slot}", ref side, ref behind))
        {
            s.FollowSide = side;
            s.FollowBehind = behind;
            Touch();
        }
        if (!Fields.Advanced)
        {
            ConfigWindow.DrawFormation(M, s);
            return;
        }
        if (Fields.SliderFloat(nameof(SubNpcSetting.FollowSide), $"侧向站位##wside{_slot}", ref side, -6f, 6f, "%.2f 米"))
        { s.FollowSide = side; Touch(); }
        Hint(Tips.Side);

        // 站位是这个槽位自己的（各槽错开用），没有跟随语义。量程与主页一致（-6~6，负值=站前面）。
        if (Fields.SliderFloat(nameof(Configuration.FollowBehind), $"身后距离##wbehind{_slot}", ref behind, -6f, 6f, "%.2f 米"))
        { s.FollowBehind = behind; Touch(); }
        Hint(Tips.Behind);
        ConfigWindow.DrawFormation(M, s);
        var heightLimit = s.FollowHeightLimit ?? M.FollowHeightLimit;
        if (ConfigWindow.DrawFollowHeight(Fields, _slot.ToString(), ref heightLimit))
        { s.FollowHeightLimit = heightLimit; Touch(); }
        if (s.FollowHeightLimit.HasValue)
        {
            BesideIfFits("沿用主 NPC 落差");
            if (ImGui.SmallButton($"沿用主 NPC 落差##heightReset{_slot}"))
            { s.FollowHeightLimit = null; Touch(); }
        }
        var radius = s.FollowRadius ?? M.FollowRadius;
        if (ConfigWindow.DrawFollowRadius(Fields, _slot.ToString(), ref radius))
        { s.FollowRadius = Math.Clamp(radius, 0f, Configuration.MaxFollowRadius); Touch(); }

        // 量程与主页一致：重新跟随 1~15、跟随强度 0.5~2.5、速度倍率 0.6~1.5、迟滞带 0.5~30。
        var followAgain = s.FollowAgainDistance ?? M.FollowAgainDistance;
        if (Fields.SliderFloat(nameof(Configuration.FollowAgainDistance), $"重新跟随距离##wfag{_slot}", ref followAgain, 1f, 15f, "%.1f 米"))
        { s.FollowAgainDistance = followAgain; Touch(); }
        Hint(Tips.CatchUp);

        var followStr = s.FollowStrength ?? M.FollowStrength;
        if (Fields.SliderFloat(nameof(Configuration.FollowStrength), $"跟随强度##wfs{_slot}", ref followStr, 0.5f, 2.5f, "%.2f"))
        { s.FollowStrength = followStr; Touch(); }
        Hint(Tips.Strength);

        ConfigWindow.DrawFollowReadout(_controller.SubNpcs?.MotionOf(_slot));
        var scale = s.SpeedScale ?? M.SpeedScale;
        if (Fields.SliderFloat(nameof(Configuration.SpeedScale), $"速度倍率##wscale{_slot}", ref scale, 0.6f, 1.5f, "%.2f×"))
        { s.SpeedScale = scale; Touch(); }
        Hint(Tips.Speed);

        var lag = s.WalkDistance ?? M.WalkDistance;
        var run = Math.Max(lag + 0.8f, s.RunDistance ?? M.RunDistance);
        var arrive = s.ArriveDistance ?? M.ArriveDistance;
        if (Fields.SliderFloat(nameof(Configuration.ArriveDistance), $"到位距离##arrive{_slot}", ref arrive, 0.5f, Math.Min(8f, run), "%.1f 米"))
        { s.ArriveDistance = arrive; Touch(); }
        ConfigWindow.DrawArrivalTip(arrive, radius);
        var vertical = s.VerticalArriveDistance ?? M.VerticalArriveDistance;
        if (ConfigWindow.DrawVerticalArrival(Fields, _slot.ToString(), ref vertical))
        { s.VerticalArriveDistance = vertical; Touch(); }
        if (s.VerticalArriveDistance.HasValue)
        {
            BesideIfFits("沿用主 NPC 垂直到位距离");
            if (ImGui.SmallButton($"沿用主 NPC 垂直到位距离##verticalReset{_slot}"))
            { s.VerticalArriveDistance = null; Touch(); }
        }
        var secondary = s.SecondaryArriveDistance ?? M.SecondaryArriveDistance;
        if (ConfigWindow.DrawSecondaryArrival(Fields, _slot.ToString(), ref secondary))
        { s.SecondaryArriveDistance = secondary; Touch(); }
        if (s.SecondaryArriveDistance.HasValue)
        {
            BesideIfFits("沿用主 NPC 次到位距离");
            if (ImGui.SmallButton($"沿用主 NPC 次到位距离##secondaryReset{_slot}"))
            { s.SecondaryArriveDistance = null; Touch(); }
        }
        if (Fields.SliderFloat(nameof(Configuration.RunDistance), $"开始跑步距离##run{_slot}", ref run, lag + 0.8f, 40f, "%.1f 米"))
        { s.RunDistance = run; Touch(); }
        if (Fields.SliderFloat(nameof(Configuration.WalkDistance), $"转回步行距离##wlag{_slot}", ref lag, 0.5f, Math.Min(30f, run - 0.8f), "%.1f 米"))
        { s.WalkDistance = lag; Touch(); }

        Hint(Tips.Run);

        SubLabel("瞬移");

        // 量程与主页一致：瞬移 3~60、高差 4~40、卡住 0~15。
        var teleport = s.TeleportDistance ?? M.TeleportDistance;
        if (Fields.SliderFloat(nameof(Configuration.TeleportDistance), $"瞬移距离##wtele{_slot}", ref teleport, 2f, 60f, "%.0f 米"))
        { s.TeleportDistance = teleport; Touch(); }
        Hint(Tips.Teleport);

        var tpHeight = s.TeleportHeight ?? M.TeleportHeight;
        if (Fields.SliderFloat(nameof(Configuration.TeleportHeight), $"瞬移高度差##wtph{_slot}", ref tpHeight, 4f, 40f, "%.0f 米"))
        { s.TeleportHeight = tpHeight; Touch(); }
        Hint(Tips.Height);

        var stuckTp = s.StuckTeleportSeconds ?? M.StuckTeleportSeconds;
        if (Fields.SliderFloat(nameof(Configuration.StuckTeleportSeconds), $"卡住后瞬移##wstk{_slot}", ref stuckTp, 0f, 15f, "%.1f 秒"))
        { s.StuckTeleportSeconds = stuckTp; Touch(); }
        Hint(Tips.Stuck);
    }

    // ── 演员控制与 Slappy ───────────────────────────────────────

    private void DrawSlappy(SubNpcSetting s)
    {
        MainSettingsButton("沿用主 NPC 设置",
            $"slappy{_slot}",
            Tips.InheritGroup,
            () => { s.ExternalControlEnabled = s.ShareSlappyActor = null; });

        Note(s.ExternalControlEnabled.HasValue || s.ShareSlappyActor.HasValue
            ? "此槽有独立设置" : "沿用主 NPC 设置");
        var manager = _controller.SubNpcs;
        ConfigWindow.DrawSlappyControl(Fields, _controller, M, s, manager?.CompatibilityText(_slot) ?? "未连接",
            manager?.MotionOf(_slot), manager?.AnimatorOf(_slot), _slot + 1);
    }

    // ── 绕障（量程 1:1 照主页「绕障」组）─────────────────────────

    private void DrawAvoid(SubNpcSetting s)
    {
        MainSettingsButton("沿用主 NPC 设置",
            $"avoid{_slot}",
            Tips.InheritGroup,
            () =>
            {
                s.AvoidNpcs = s.AvoidPlayer = s.AllowJump = s.AvoidanceEnabled = null;
                s.DetourDuration   = null;
                s.DetourCooldown   = null;
            });

        var avoidNpcs = s.AvoidNpcs ?? M.AvoidNpcs;
        if (Fields.Checkbox(nameof(Configuration.AvoidNpcs), $"NPC 互相避让##avoidNpcs{_slot}", ref avoidNpcs))
        { s.AvoidNpcs = avoidNpcs; Touch(); }
        Hint(Tips.AvoidNpcs);

        var avoidPlayer = s.AvoidPlayer ?? M.AvoidPlayer;
        if (Fields.Checkbox(nameof(Configuration.AvoidPlayer), $"玩家避让##avoidPlayer{_slot}", ref avoidPlayer))
        { s.AvoidPlayer = avoidPlayer; Touch(); }
        Hint(Tips.AvoidPlayer);

        var avoid = s.AvoidanceEnabled ?? M.AvoidanceEnabled;
        if (Fields.Checkbox(nameof(Configuration.AvoidanceEnabled), $"墙体避障##wavd{_slot}", ref avoid))
        { s.AvoidanceEnabled = avoid; Touch(); }
        Hint(Tips.Avoid);

        var jump = s.AllowJump ?? M.AllowJump;
        if (Fields.Checkbox(nameof(Configuration.AllowJump), $"允许越障跳跃##jump{_slot}", ref jump))
        { s.AllowJump = jump; Touch(); }
        Hint(Tips.ObstacleJump);

        if (!Fields.Advanced) return;
        var detourDur = s.DetourDuration ?? M.DetourDuration;
        if (Fields.SliderFloat(nameof(Configuration.DetourDuration), $"检查直线路径##wdet{_slot}", ref detourDur, 0.3f, 3f, "%.1f 秒"))
        { s.DetourDuration = detourDur; Touch(); }
        Hint(Tips.Direct);

        var detourCd = s.DetourCooldown ?? M.DetourCooldown;
        if (Fields.SliderFloat(nameof(Configuration.DetourCooldown), $"寻路重试间隔##wdc{_slot}", ref detourCd, 0f, 3f, "%.1f 秒"))
        { s.DetourCooldown = detourCd; Touch(); }
        Hint(Tips.Retry);
    }

    // ── 站定节奏与视线（量程 1:1 照主页同名组：游荡/小动作/头部视线/目标交互）──
    // v0.18.69.23 四轮：头部视线一族补齐（之前误删，用户指出）——
    // 实现走 SubNpcManager.ApplyHeadLook（与主 NPC 同一套状态机，状态按槽位独立）。

    private void DrawIdleRhythm(SubNpcSetting s)
    {
        MainSettingsButton("沿用主 NPC 设置",
            $"idleR{_slot}",
            Tips.InheritGroup,
            () =>
            {
                s.IdleActions = null;
                s.AfkModeEnabled = null;
                s.AfkTimeoutSeconds = null;
                s.RoamRange                = null;
                s.RoamMin                  = null;
                s.RoamIntervalMin = s.RoamIntervalMax = null;
                s.IdleGestureMin           = null;
                s.IdleGestureMax           = null;
                s.BlockGesturesWhileMoving = null;
                s.CameraHeadLook           = null;
                s.AlwaysGazeAtPlayer       = null;
                s.NeverGazeAtPlayer        = null;
                s.GazeLookPercent          = null;
                s.GazeLookMin              = null;
                s.GazeLookMax              = null;
                s.GazeAwayMin              = null;
                s.GazeAwayMax              = null;
                s.HeadTurnLimitDeg         = null;
                s.TurnChancePercent        = null;
                s.TargetableByPlayer       = null;
            });

        SubLabel("游荡与小动作");
        var actions = s.IdleActions ?? M.IdleActions;
        if (Fields.Checkbox(nameof(Configuration.IdleActions), $"待机小动作##actions{_slot}", ref actions))
        { s.IdleActions = actions; Touch(); }

        // 量程与主页一致：游荡 1~20、小动作 1~60 / 2~180。
        if (Fields.Advanced)
        {
            var roamMax = s.RoamRange ?? M.RoamRange;
            if (Fields.SliderFloat(nameof(Configuration.RoamRange), $"游荡范围##wrr{_slot}", ref roamMax, 1f, 20f, "%.1f 米"))
            { s.RoamRange = roamMax; Touch(); }
            ConfigWindow.DrawRoamHint(M.LookAroundAfter);
            int rMin = s.RoamIntervalMin ?? M.RoamIntervalMin, rMax = s.RoamIntervalMax ?? M.RoamIntervalMax;
            if (ConfigWindow.DrawRoamInterval(Fields, ref rMin, ref rMax))
            { (s.RoamIntervalMin, s.RoamIntervalMax) = (rMin, rMax); Touch(); }
            if (s.RoamIntervalMin != null && ImGui.SmallButton($"间隔沿用主 NPC##roamInherit{_slot}"))
            { s.RoamIntervalMin = s.RoamIntervalMax = null; Touch(); }

            var gMin = s.IdleGestureMin ?? M.IdleGestureMin;
            if (Fields.SliderFloat(nameof(Configuration.IdleGestureMin), $"小动作最短间隔##wgmn{_slot}", ref gMin, 1f, 60f, "%.0f 秒"))
            { s.IdleGestureMin = MathF.Max(1f, gMin); Touch(); }

            var gMax = MathF.Max(gMin + 1f, s.IdleGestureMax ?? M.IdleGestureMax);
            if (Fields.SliderFloat(nameof(Configuration.IdleGestureMax), $"小动作最长间隔##wgmx{_slot}", ref gMax, MathF.Max(2f, gMin + 1f), 180f, "%.0f 秒"))
            { s.IdleGestureMax = MathF.Max((s.IdleGestureMin ?? M.IdleGestureMin) + 1f, gMax); Touch(); }
        }

        var blockMoving = s.BlockGesturesWhileMoving ?? M.BlockGesturesWhileMoving;
        if (Fields.Checkbox(nameof(Configuration.BlockGesturesWhileMoving), $"移动时不做动作##wbm{_slot}", ref blockMoving))
        { s.BlockGesturesWhileMoving = blockMoving; Touch(); }
        Hint(Tips.Moving);

        // ── 头部视线（v0.18.69.23 四轮补齐；量程与文案 1:1 照主页「头部视线」小节）──
        SubLabel("头部视线");

        // v0.18.32 最终语义（与主页一致，优先级从高到低）：
        //   「始终不注视玩家」   = 最高优先级：勾=完全不看，上面两项失效（置灰）。
        //   「站定时用头/视线看」= 纯移动闸门：勾=走动时收回视线；
        //   「始终注视玩家」     = 注视频率：勾=一直看；不勾=按占比轮流看你/移开。
        var never = s.NeverGazeAtPlayer ?? M.NeverGazeAtPlayer;

        if (never)
            ImGui.BeginDisabled();

        var head = s.CameraHeadLook ?? M.CameraHeadLook;
        if (Fields.Checkbox(nameof(Configuration.CameraHeadLook), $"站定时转头注视##wheadlook{_slot}", ref head))
        { s.CameraHeadLook = head; Touch(); }
        Hint(Tips.Standing);

        var alwaysGaze = s.AlwaysGazeAtPlayer ?? M.AlwaysGazeAtPlayer;
        if (Fields.Checkbox(nameof(Configuration.AlwaysGazeAtPlayer), $"始终注视玩家##walwaysgaze{_slot}", ref alwaysGaze))
        { s.AlwaysGazeAtPlayer = alwaysGaze; Touch(); }
        Hint(Tips.Gaze);

        // 自然张望参数（「始终注视玩家」不勾选时生效）。量程与主页一致。
        if (Fields.Advanced && !alwaysGaze && !never)
        {
            var lookPct = s.GazeLookPercent ?? M.GazeLookPercent;
            if (Fields.SliderFloat(nameof(Configuration.GazeLookPercent), $"注视概率##wgazepct{_slot}", ref lookPct, 0f, 100f, "%.0f%%"))
            { s.GazeLookPercent = lookPct; Touch(); }

            var lookMin = s.GazeLookMin ?? M.GazeLookMin;
            if (Fields.SliderFloat(nameof(Configuration.GazeLookMin), $"最短注视时间##wgazelookmin{_slot}", ref lookMin, 1f, 60f, "%.0f 秒"))
            { s.GazeLookMin = MathF.Max(1f, lookMin); Touch(); }

            var lookMax = MathF.Max(lookMin, s.GazeLookMax ?? M.GazeLookMax);
            if (Fields.SliderFloat(nameof(Configuration.GazeLookMax), $"最长注视时间##wgazelookmax{_slot}", ref lookMax, MathF.Max(2f, lookMin), 120f, "%.0f 秒"))
            { s.GazeLookMax = MathF.Max(lookMin, lookMax); Touch(); }

            var awayMin = s.GazeAwayMin ?? M.GazeAwayMin;
            if (Fields.SliderFloat(nameof(Configuration.GazeAwayMin), $"最短移开时间##wgazeawaymin{_slot}", ref awayMin, 1f, 60f, "%.0f 秒"))
            { s.GazeAwayMin = MathF.Max(1f, awayMin); Touch(); }

            var awayMax = MathF.Max(awayMin, s.GazeAwayMax ?? M.GazeAwayMax);
            if (Fields.SliderFloat(nameof(Configuration.GazeAwayMax), $"最长移开时间##wgazeawaymax{_slot}", ref awayMax, MathF.Max(2f, awayMin), 120f, "%.0f 秒"))
            { s.GazeAwayMax = MathF.Max(awayMin, awayMax); Touch(); }

        }
        else Fields.ExplainHidden("注视概率、最短注视时间、最长注视时间、最短移开时间、最长移开时间",
            "先关闭「始终注视玩家」和「始终不注视玩家」。");

        if (never)
            ImGui.EndDisabled();

        if (Fields.Checkbox(nameof(Configuration.NeverGazeAtPlayer), $"始终不注视玩家##wnevergaze{_slot}", ref never))
        { s.NeverGazeAtPlayer = never; Touch(); }
        Hint(Tips.Never);

        // 量程与主页一致：转幅 20~160、转身概率 0~100。
        if (Fields.Advanced)
        {
            var headLimit = s.HeadTurnLimitDeg ?? M.HeadTurnLimitDeg;
            if (Fields.SliderFloat(nameof(Configuration.HeadTurnLimitDeg), $"最大转头角度##wheadlimit{_slot}", ref headLimit, 20f, 160f, "%.0f°"))
            { s.HeadTurnLimitDeg = headLimit; Touch(); }
            Hint(Tips.TurnLimit);

            var chance = s.TurnChancePercent ?? M.TurnChancePercent;
            if (Fields.SliderFloat(nameof(Configuration.TurnChancePercent), $"超出角度时转身概率##wturnchance{_slot}", ref chance, 0f, 100f, "%.0f%%"))
            { s.TurnChancePercent = chance; Touch(); }
            Hint(Tips.TurnChance);
        }

        SubLabel("挂机模式");
        var afk = s.AfkModeEnabled ?? M.AfkModeEnabled;
        if (Fields.Checkbox(nameof(Configuration.AfkModeEnabled), $"挂机时坐下##afkmode{_slot}", ref afk))
        { s.AfkModeEnabled = afk; Touch(); }
        Hint("挂机时坐下并暂停自动说话。移动、状态变化或做表情动作时恢复。");
        var afkSecs = s.AfkTimeoutSeconds ?? M.AfkTimeoutSeconds;
        if (Fields.InputFloat(nameof(Configuration.AfkTimeoutSeconds), $"挂机等待（秒）##afksecs{_slot}", ref afkSecs, 10f, 60f, "%.0f"))
        { s.AfkTimeoutSeconds = Math.Clamp(afkSecs, 1f, 3600f); Touch(); }
        Hint("可填 1 到 3600 秒，修改后重新计时。");
        if (s.AfkModeEnabled != null || s.AfkTimeoutSeconds != null)
        {
            if (ImGui.SmallButton($"沿用主 NPC 挂机设置##afkReset{_slot}"))
            { s.AfkModeEnabled = null; s.AfkTimeoutSeconds = null; Touch(); }
        }
        else Note("沿用主 NPC 挂机设置");

        // ── 目标交互（与主页「目标交互」小节同位）──
        SubLabel("目标交互");

        var targetable = s.TargetableByPlayer ?? M.TargetableByPlayer;
        if (Fields.Checkbox(nameof(Configuration.TargetableByPlayer), $"允许鼠标或 Tab 选中##wtargetable{_slot}", ref targetable))
        { s.TargetableByPlayer = targetable; Touch(); }
        Hint("点击补选开关在「全局设置」，对所有 NPC 生效。");
        Note("战斗时是否仍可选中 SNPC 在「全局设置」统一调整。");
    }

    // ── 口型与动画（量程 1:1 照主页台词组的口型 + 高级组的转身速度）──

    private void DrawAnim(SubNpcSetting s)
    {
        MainSettingsButton("沿用主 NPC 设置",
            $"anim{_slot}",
            Tips.InheritGroup,
            () =>
            {
                s.LipSyncEnabled    = null;
                s.LipFlapSeconds    = null;
                s.TurnPlaybackSpeed = null;
            });

        var lipSync = s.LipSyncEnabled ?? M.LipSyncEnabled;
        if (Fields.Checkbox(nameof(Configuration.LipSyncEnabled), $"说话时动嘴##wlip{_slot}", ref lipSync))
        { s.LipSyncEnabled = lipSync; Touch(); }
        Hint(Tips.Lips);

        if (!Fields.Advanced) return;
        if (lipSync)
        {
            // 量程与主页一致：0.05~0.6。
            var flap = s.LipFlapSeconds ?? M.LipFlapSeconds;
            if (Fields.SliderFloat(nameof(Configuration.LipFlapSeconds), $"口型间隔##wlf{_slot}", ref flap, 0.05f, 0.6f, "%.2f 秒"))
            { s.LipFlapSeconds = flap; Touch(); }
            Hint(Tips.LipSpeed);
        }
        else Fields.ExplainHidden("口型间隔", "先开启「说话时动嘴」。");

        // 量程与主页「高级与调试」组一致：0.25~3。
        var turnSpeed = s.TurnPlaybackSpeed ?? M.TurnPlaybackSpeed;
        if (Fields.SliderFloat(nameof(Configuration.TurnPlaybackSpeed), $"转身动作速度##wtps{_slot}", ref turnSpeed, 0.25f, 3f, "%.2f×"))
        { s.TurnPlaybackSpeed = turnSpeed; Touch(); }
        Hint(Tips.TurnSpeed);
    }

    // ── 语音与气泡（组按钮 = 回到跟随主 NPC；编辑单项自动脱离跟随）──

    private void DrawVoiceBalloon(SubNpcSetting s)
    {
        MainSettingsButton("沿用主 NPC 设置",
            $"vb{_slot}",
            Tips.InheritGroup,
            () =>
            {
                s.VoiceInherit   = true;
                s.BalloonInherit = true;
            });

        SubLabel("角色语音");

        var vInherit = s.VoiceInherit;
        if (!vInherit && ImGui.SmallButton($"沿用主 NPC 语音##voice{_slot}"))
        { s.VoiceInherit = vInherit = true; Touch(); }
        if (!vInherit) ParameterHelp.Choice(nameof(SubNpcSetting.VoiceInherit), "独立设置");
        if (vInherit)
            Note(Tips.Inherited);

        var vOn = s.VoiceInherit ? M.VoiceEnabled : s.VoiceEnabled;
        if (Fields.Checkbox(nameof(Configuration.VoiceEnabled), $"说话时发声##wvon{_slot}", ref vOn))
        { s.DetachVoice(M); s.VoiceEnabled = vOn; Touch(); }

        if (Fields.Advanced)
        {
            var preset = s.VoiceInherit ? M.VoicePresetId : s.VoicePresetId;
            if (Fields.SliderInt(nameof(Configuration.VoicePresetId), $"嗓音##wvp{_slot}", ref preset, 0, 24, preset == 0 ? "沿用外观来源" : "%d"))
            { s.DetachVoice(M); s.VoicePresetId = Math.Clamp(preset, 0, 255); Touch(); }
            Hint(Tips.Voice);

            var line = s.VoiceInherit ? M.VoiceLineId : s.VoiceLineId;
            if (Fields.SliderInt(nameof(Configuration.VoiceLineId), $"声音编号##wvl{_slot}", ref line, 0, 40, line == 0 ? "不发声" : "%d"))
            { s.DetachVoice(M); s.VoiceLineId = Math.Clamp(line, 0, 9999); Touch(); }
            Hint(Tips.VoiceLine);

            BesideIfFits("试听");
            if (ImGui.SmallButton($"试听##wva{_slot}"))
            {
                var addr = _controller.SubNpcs?.NpcAddressOf(_slot) ?? nint.Zero;
                if (addr != nint.Zero)
                {
                    NpcVoice.Audition((Character*)addr, Math.Max(0, line));
                }
            }
            Hint(Tips.Preview);
        }

        SubLabel("头顶气泡");

        var bInherit = s.BalloonInherit;
        if (!bInherit && ImGui.SmallButton($"沿用主 NPC 气泡##balloon{_slot}"))
        { s.BalloonInherit = bInherit = true; Touch(); }
        if (!bInherit) ParameterHelp.Choice(nameof(SubNpcSetting.BalloonInherit), "独立设置");
        if (bInherit)
            Note(Tips.Inherited);

        var bOn = s.BalloonInherit ? M.BalloonEnabled : s.BalloonEnabled;
        if (Fields.Checkbox(nameof(Configuration.BalloonEnabled), $"说话时显示气泡##wbon{_slot}", ref bOn))
        { s.DetachBalloon(M); s.BalloonEnabled = bOn; Touch(); }
        Hint(Tips.Balloon);

        if (!Fields.Advanced) return;
        // 量程与主页一致：0.5~30。
        var bSec = s.BalloonInherit ? M.BalloonSeconds : s.BalloonSeconds;
        if (Fields.SliderFloat(nameof(Configuration.BalloonSeconds), $"停留时长##wbsec{_slot}", ref bSec, 0.5f, 30f, "%.1f"))
        { s.DetachBalloon(M); s.BalloonSeconds = bSec; Touch(); }
        Hint(Tips.BalloonTime);

        BesideIfFits("测试气泡");
        if (ImGui.SmallButton($"测试气泡##wbtest{_slot}"))
        {
            var addr2 = _controller.SubNpcs?.NpcAddressOf(_slot) ?? nint.Zero;
            if (addr2 != nint.Zero)
                NpcBalloon.Show((Character*)addr2, "气泡测试", bSec);
        }

    }

    // ── 动作（与主页「动作」区同交互：状态/停止/搜索/下拉试做，对准这个副 NPC）──

    private string _actionQuery = string.Empty;
    private string _actionPick  = string.Empty;
    private string[] _actionNames = [];

    private void DrawActions()
    {
        var mgr = _controller.SubNpcs;
        var animator = _slot >= 0 ? mgr?.AnimatorOf(_slot) : null;

        if (!DrawActionStatus(animator, mgr?.IsAlive(_slot) == true)) return;

        var canStop = (_controller.SubNpcs?.IsAlive(_slot) ?? false) && animator is { IsBusy: true };
        ImGui.BeginDisabled(!canStop);
        if (ImGui.Button($"停止动作##wstopact{_slot}"))
            mgr?.StopAction(_slot);
        ImGui.EndDisabled();

        ImGui.Spacing();

        var names = animator?.AvailableActions ?? [];
        if (!ReferenceEquals(names, _actionNames))
            _actionNames = names as string[] ?? names.ToArray();

        if (_actionNames.Length == 0)
        {
            Note("未加载动作列表。");
            return;
        }

        ImGui.InputText($"搜索##wactq{_slot}", ref _actionQuery);

        var preview = string.IsNullOrEmpty(_actionPick) ? "（选一个动作…）" : _actionPick;
        if (ImGui.BeginCombo($"动作##wact{_slot}", preview))
        {
            for (var i = 0; i < _actionNames.Length; ++i)
            {
                var name = _actionNames[i];

                if (!string.IsNullOrWhiteSpace(_actionQuery)
                    && !name.Contains(_actionQuery, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (ImGui.Selectable($"{name}##wact{_slot}_{i}",
                        string.Equals(name, _actionPick, StringComparison.Ordinal)))
                {
                    _actionPick = name;
                    mgr?.PlayAction(_slot, name);
                    ImGui.CloseCurrentPopup();
                }
            }

            ImGui.EndCombo();
        }

    }
}
