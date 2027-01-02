using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using SmartNpc.Core;
using static SmartNpc.UI.NpcUi;

namespace SmartNpc.UI;

/// <summary>
/// 角色各自保留设置，全队选项见「全局设置」。
/// </summary>
public sealed unsafe partial class ConfigWindow : Window
{
    private readonly Configuration _config;
    private readonly SettingFields Fields;
    private readonly NpcController _controller;

    /// <summary>动作列表<b>不能硬编码</b>：Emote.Name 是客户端本地化名（国服=中文），
    /// 写死 "wave"/"nod" 这类英文名永远匹配不上。真实名字从表里动态取，见 <see cref="_actionNames"/>。</summary>
    private string[] _actionNames = [];
    private string   _actionQuery = string.Empty;
    private string   _actionPick  = string.Empty;

    /// <summary>「立刻选中她」最近一次的返回（v0.18.39）。</summary>
    private string _selectResult = string.Empty;

    /// <summary>
    /// 副 NPC 按槽保留动作搜索和性格选择状态。
    /// </summary>
    private readonly SubNpcPanel[] _subPanels;

    public ConfigWindow(Configuration config, NpcController controller)
        : base("智能 NPC###SmartNpcConfig")
    {
        config.Sanitize();
        _config     = config;
        Fields = new(config, 0) { DescribeEdit = label => _editLabel = label };
        _controller = controller;

        _subPanels = new SubNpcPanel[Configuration.SubNpcSlotCount];
        for (var i = 0; i < Configuration.SubNpcSlotCount; ++i)
            _subPanels[i] = new SubNpcPanel(i, config, controller) { DescribeEdit = label => _editLabel = label };

        Size = new Vector2(556f, 712f);
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(400f, 420f),
            MaximumSize = new Vector2(840f, 1000f),
        };
    }

    public override void PreDraw() => PushTheme();
    public override void PostDraw() => PopTheme();

    private int _lastPersona = -1;

    private void DrawMainBasicsBlock()
    {
        var name = _config.NpcName;
        if (ImGui.InputText("显示名字##mainbasicname", ref name, 24))
            _config.NpcName = Edited(name);
        ParameterHelp.Choice(nameof(Configuration.NpcName), string.IsNullOrEmpty(name) ? "留空" : name);

        var picked = PersonaPicker(_config.Persona, ref _lastPersona);
        if (picked >= 0) _controller.SetPersona(NpcPersonas.Names[picked]);
        ImGui.Spacing();
        // ── 玩家称谓（{{称谓}} 变量）──
        var title = _config.PlayerTitle ?? string.Empty;
        if (ImGui.InputText("玩家称谓##playertitle", ref title, 24))
        {
            _config.PlayerTitle = Edited(title);
        }
        ParameterHelp.Choice(nameof(Configuration.PlayerTitle), string.IsNullOrEmpty(title) ? "主人" : title);
    }

    private void DrawAppearanceBlock()
    {
        SubLabel("衣着");

        var (columns, size) = Grid("抄玩家外观", 2);

        Group(!_controller.HasNpc, () =>
        {
            if (ImGui.Button("抄玩家外观", size))
                _controller.ApplyAppearanceFromPlayer();

            if (columns == 2) ImGui.SameLine();

            if (ImGui.Button("重置为裸装", size))
                _controller.ApplyAppearanceNaked();
        });

        ImGui.Spacing();

        DesignPicker(_controller, _config.GlamourerDesignId);

        SubLabel("召唤");

        // ── v0.18.3：出生点偏移（召唤 / 换区重召唤共用）──
        // 从旧的「跟随与动作」段落挪来 —— 它描述的是"她怎么出现"，不是"她怎么跟"。
        var spawnBehind = _config.SpawnOffsetBehind;
        if (Fields.SliderFloat(nameof(Configuration.SpawnOffsetBehind), "召唤位置·前后##spawnb", ref spawnBehind, -4f, 4f, "%.1f 米"))
            _config.SpawnOffsetBehind = Edited(spawnBehind);
        Hint("负数在前，正数在后。只影响召唤和脱困位置。");

        var spawnSide = _config.SpawnOffsetSide;
        if (Fields.SliderFloat(nameof(Configuration.SpawnOffsetSide), "召唤位置·左右##spawns", ref spawnSide, -4f, 4f, "%.1f 米"))
            _config.SpawnOffsetSide = Edited(spawnSide);
        Hint("负数在左，正数在右。只影响召唤和脱困位置。");

        var autoRespawn = _config.AutoRespawnAfterZoneChange;
        if (Fields.Checkbox(nameof(Configuration.AutoRespawnAfterZoneChange), "换区后自动召唤##autorespawn", ref autoRespawn))
            _config.AutoRespawnAfterZoneChange = Edited(autoRespawn);
        Hint(Tips.Respawn);
    }

    private void DrawStartup()
    {
        var autoSummon = _config.AutoSummonOnLoad;
        if (Fields.Checkbox(nameof(Configuration.AutoSummonOnLoad), "启动时自动召唤##autosummon", ref autoSummon))
            _config.AutoSummonOnLoad = Edited(autoSummon);
        Hint("启动插件后自动召唤主 NPC 和已启用的副 NPC。手动送走后，本次启动不再自动召唤。");
        var delay = _config.AutoRespawnDelay;
        if (Fields.SliderFloat(nameof(Configuration.AutoRespawnDelay), "自动召唤延迟##respawndelay", ref delay, 1f, 15f, "%.1f 秒"))
            _config.AutoRespawnDelay = Edited(delay);
        Hint("启动与换区共用。启动时主 NPC 至少等待 2 秒。");
    }

    /// <summary>
    /// v0.18.57：可选待机姿势。候选 = 玩家 /pose 的 6 个站立姿势（姿势一~六），
    /// 与玩家换姿势的机制完全一致（起手段踢一次 + 循环段当基底）。
    /// 她站着时保持选中的姿势，走动自动中断、停下自动恢复；人格小动作照常穿插。
    /// </summary>
    private void DrawIdleEmoteSection()
    {
        var choices = _controller.GetIdleEmotes();

        var currentId   = _config.IdleEmoteRowId;
        var currentName = "游戏默认待机";
        if (currentId != 0)
        {
            var match = choices.FirstOrDefault(c => c.EmoteRowId == currentId);
            currentName = match?.Name
                          ?? (string.IsNullOrEmpty(_config.IdleEmoteName) ? $"#{currentId}" : _config.IdleEmoteName);
        }

        if (ImGui.BeginCombo("待机动作", currentName))
        {
            if (ImGui.Selectable("游戏默认待机##idleNone", currentId == 0))
                _controller.SetIdleEmote(0, string.Empty, out _);

            foreach (var c in choices)
            {
                if (!ImGui.Selectable($"{c.Name}##idle{c.EmoteRowId}", c.EmoteRowId == currentId))
                    continue;

                if (!_controller.SetIdleEmote(c.EmoteRowId, c.Name, out var error))
                    Note(error);
            }

            ImGui.EndCombo();
        }

        ParameterHelp.Choice(nameof(Configuration.IdleEmoteRowId), currentName);
        // v0.18.58/59：放松等待时间（停止移动后多久进入姿势）——始终有效；
        // 自动随机勾上后，进入的姿势随机挑（与上次不同）。
        var autoRandom = _config.IdleAutoRandom;
        if (Fields.Checkbox(nameof(Configuration.IdleAutoRandom), "随机切换姿势##idlerandom", ref autoRandom))
            _config.IdleAutoRandom = Edited(autoRandom);

        if (!Fields.Advanced) return;
        {
            var relax = Math.Clamp(_config.IdleRelaxSeconds, 0f, 120f);
            if (Fields.SliderFloat(nameof(Configuration.IdleRelaxSeconds), "待机前等待##idlerelax", ref relax, 0f, 120f, "%.0f 秒"))
                _config.IdleRelaxSeconds = Edited(Math.Clamp(relax, 0f, 600f));
            Hint(Tips.IdleDelay);
        }

        // v0.18.66：随机姿势切换间隔 —— 与放松等待时间解耦（用户实测共用一个值时，
        // Relax 调小会导致起手动画每 3 秒重播一次）。
        if (_config.IdleAutoRandom)
        {
            var switchSec = Math.Clamp(_config.IdleSwitchSeconds, 5f, 300f);
            if (Fields.SliderFloat(nameof(Configuration.IdleSwitchSeconds), "随机切换间隔##idleswitch", ref switchSec, 5f, 300f, "%.0f 秒"))
                _config.IdleSwitchSeconds = Edited(Math.Clamp(switchSec, 5f, 600f));
        }
        else Fields.ExplainHidden("随机切换间隔", "先开启「随机切换姿势」。");

        ImGui.Spacing();
    }

    /// <summary>
    /// 角色台词的触发条件、节奏与试说。天气和时段来源在全局设置中调整。
    /// </summary>
    private void DrawLinesSection()
    {
        SubLabel("台词");
        var chatter = _config.AutoChatter;
        if (Fields.Checkbox(nameof(Configuration.AutoChatter), "自动闲聊##mainChatter", ref chatter))
            _config.AutoChatter = Edited(chatter);

        var avoidRepeat = _config.AvoidRepeatedLines;
        if (Fields.Checkbox(nameof(Configuration.AvoidRepeatedLines), "台词防重复##avoidRepeat", ref avoidRepeat))
            _config.AvoidRepeatedLines = Edited(avoidRepeat);
        Hint(Tips.Repeat);

        // ── 各类触发开关 ──
        var weather = _config.WeatherLines;
        if (Fields.Checkbox(nameof(Configuration.WeatherLines), "天气台词##wlines", ref weather)) _config.WeatherLines = Edited(weather);
        BesideIfFits("时段台词", checkBox: true);

        var dayPhase = _config.DayPhaseLines;
        if (Fields.Checkbox(nameof(Configuration.DayPhaseLines), "时段台词##plines", ref dayPhase)) _config.DayPhaseLines = Edited(dayPhase);
        BesideIfFits("战斗台词", checkBox: true);

        var combat = _config.CombatLines;
        if (Fields.Checkbox(nameof(Configuration.CombatLines), "战斗台词##clines", ref combat)) _config.CombatLines = Edited(combat);

        var touch = _config.TouchLines;
        if (Fields.Checkbox(nameof(Configuration.TouchLines), "互动台词##tlines", ref touch)) _config.TouchLines = Edited(touch);

        Hint(Tips.Interaction);

        BesideIfFits("换职业台词", checkBox: true);

        var job = _config.JobLines;
        if (Fields.Checkbox(nameof(Configuration.JobLines), "换职业台词##joblines", ref job)) _config.JobLines = Edited(job);
        Hint(Tips.Job);

        // ── v0.18.51 天气名词 ──
        var wName = _config.WeatherNameLines;
        if (Fields.Checkbox(nameof(Configuration.WeatherNameLines), "使用游戏天气名称##wnamelines", ref wName)) _config.WeatherNameLines = Edited(wName);
        Hint(Tips.Weather);

        BesideIfFits("副本特殊天气台词", checkBox: true);

        var wSpecial = _config.SpecialWeatherLines;
        if (Fields.Checkbox(nameof(Configuration.SpecialWeatherLines), "副本特殊天气台词##wspecial", ref wSpecial)) _config.SpecialWeatherLines = Edited(wSpecial);
        Hint(Tips.SpecialWeather);

        // ── v0.18.51 台词节奏 / 动作密度 ──
        if (Fields.Advanced)
        {
            var cooldown = _config.LineCooldownSeconds;
            if (Fields.SliderFloat(nameof(Configuration.LineCooldownSeconds), "台词最短间隔##linecd", ref cooldown, 0f, 60f, "%.0f 秒"))
            {
                _config.LineCooldownSeconds = Edited(cooldown);
            }
            Hint(Tips.Cooldown);

            var cooldownMax = MathF.Max(_config.LineCooldownMaxSeconds, _config.LineCooldownSeconds);
            if (Fields.SliderFloat(nameof(Configuration.LineCooldownMaxSeconds), "台词最长间隔##linecdmax", ref cooldownMax, cooldown, Configuration.MaxLineIntervalSeconds, "%.0f 秒"))
            {
                _config.LineCooldownMaxSeconds = Edited(Math.Clamp(cooldownMax, cooldown, Configuration.MaxLineIntervalSeconds));
            }

            var closeDist = _config.CloseTouchDistance;
            // v0.18.52：下限 0.5 → 0.05（用户要"几乎贴在一起"才算贴近），刻度也细到两位小数。
            if (Fields.SliderFloat(nameof(Configuration.CloseTouchDistance), "贴近触发距离##closedist", ref closeDist, 0.05f, 8f, "%.2f 米"))
            {
                _config.CloseTouchDistance = Edited(closeDist);
            }
            Hint(Tips.Close);

            var gChance = _config.GestureChancePercent;
            if (Fields.SliderFloat(nameof(Configuration.GestureChancePercent), "说话时做动作的概率##gchance", ref gChance, 0f, 100f, "%.0f%%"))
            {
                _config.GestureChancePercent = Edited(gChance);
            }
            Hint(Tips.Gesture);

            var gGap = _config.GestureMinGapSeconds;
            if (Fields.SliderFloat(nameof(Configuration.GestureMinGapSeconds), "动作最短间隔##ggap", ref gGap, 0f, 30f, "%.0f 秒"))
            {
                _config.GestureMinGapSeconds = Edited(gGap);
            }
        }

        // ── v0.18.53：说话时的嘴巴开合 + 对她做动作的回应 ──
        var emoteReact = _config.EmoteReactions;
        if (Fields.Checkbox(nameof(Configuration.EmoteReactions), "回应表情动作##emotereact", ref emoteReact))
        {
            _config.EmoteReactions = Edited(emoteReact);
        }
        Hint(Tips.Emote);

        if (DrawSamples(_controller.InteractionBrain != null) is { } topic)
            _controller.TrySpeak(topic);
    }

    private void DrawTimeSource()
    {
        // ── 游戏内现状 ──
        Note(Core.NpcEnvironment.Describe());
        Hint("天气取自游戏。手动指定的小时优先。");

        var err = Core.NpcEnvironment.LastError;
        if (err.Length > 0)
            Wrapped(Warning, "读数异常：" + err);

        // ── v0.18.51 时段来源 ──
        var src = _config.DayPhaseSource;
        if (ImGui.RadioButton("艾欧泽亚时间##srcgame", ref src, 0))
        {
            _config.DayPhaseSource = Edited(src);
        }
        ParameterHelp.Choice(nameof(Configuration.DayPhaseSource), src == 0 ? "艾欧泽亚时间" : "现实时间");
        BesideIfFits("现实时间", checkBox: true);
        if (ImGui.RadioButton("现实时间##srcreal", ref src, 1))
        {
            _config.DayPhaseSource = Edited(src);
        }
        ParameterHelp.Choice(nameof(Configuration.DayPhaseSource), src == 0 ? "艾欧泽亚时间" : "现实时间");
        Hint("艾欧泽亚的 1 天相当于现实的 70 分钟。");

        // ── 小时校准（-1 = 自动）──
        var hourOv = _config.EorzeaHourOverride;
        if (Fields.SliderInt(nameof(Configuration.EorzeaHourOverride), "指定小时##hourov", ref hourOv, -1, 23))
        {
            _config.EorzeaHourOverride = Edited(hourOv);
            Core.NpcEnvironment.HourOverride = hourOv;
        }
        Hint("设为 -1 时自动判断时段，0 到 23 可固定小时。");
    }

    private void DrawActionSection()
    {
        var animator = _controller.Animator;

        if (!DrawActionStatus(animator, _controller.HasNpc)) return;

        ImGui.BeginDisabled(!(_controller.HasNpc && animator is { IsBusy: true }));
        if (ImGui.Button("停止动作"))
            _controller.StopAction();
        ImGui.EndDisabled();

        ImGui.Spacing();

        var names = animator?.AvailableActions ?? [];
        if (!ReferenceEquals(names, _actionNames))
            _actionNames = names as string[] ?? names.ToArray();

        if (_actionNames.Length == 0)
        {
            Note("未加载动作列表。");
            ImGui.Spacing();
            return;
        }

        ImGui.InputText("搜索", ref _actionQuery);

        var preview = string.IsNullOrEmpty(_actionPick) ? "（选一个动作…）" : _actionPick;
        if (ImGui.BeginCombo("动作##mainaction", preview))
        {
            for (var i = 0; i < _actionNames.Length; ++i)
            {
                var name = _actionNames[i];

                if (!string.IsNullOrWhiteSpace(_actionQuery)
                    && !name.Contains(_actionQuery, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (ImGui.Selectable($"{name}##act{i}", string.Equals(name, _actionPick, StringComparison.Ordinal)))
                {
                    _actionPick = name;
                    _controller.Emote(name);
                    ImGui.CloseCurrentPopup();
                }
            }

            ImGui.EndCombo();
        }

        ImGui.Spacing();
    }

    // ── 分组 3：跟随与瞬移 ────────────────────────────────────────

    internal static void DrawFormation(Configuration config, SubNpcSetting? slot = null)
    {
        var (behind, side) = config.FollowCenter(slot);
        var label = NpcPersonas.Label(slot?.Persona ?? config.Persona);
        var avoidPlayer = slot?.AvoidPlayer ?? config.AvoidPlayer;
        var offset = NpcBehavior.FormationOffset(side, behind, avoidPlayer);
        var depth = offset.Y == 0 ? "并排" : $"{(offset.Y < 0 ? "前方" : "身后")} {MathF.Abs(offset.Y):F2} 米";
        var lateral = offset.X == 0 ? "居中" : $"{(offset.X < 0 ? "左侧" : "右侧")} {MathF.Abs(offset.X):F2} 米";
        ImGui.TextWrapped($"跟随间距（{label}）   ·   {depth}   ·   {lateral}");
        Hint(avoidPlayer ? "跟随目标至少离你 0.9 米。前后、左右都为 0 时站在身后。" : "玩家避让已关闭。前后、左右都为 0 时，跟随目标在你脚下。");
    }

    private static readonly (string Name, float Side, float Behind)[] FormationPresets =
    [
        ("左后 1", -.9f, 2.0f), ("左后 2", -1.8f, 3.0f),
        ("右后 1",  .9f, 2.0f), ("右后 2",  1.8f, 3.0f),
        ("左前 1", -.9f, -1.6f), ("左前 2", -1.8f, -2.6f),
        ("右前 1",  .9f, -1.6f), ("右前 2",  1.8f, -2.6f),
    ];

    internal static string FormationName(float side, float behind)
    {
        foreach (var p in FormationPresets)
            if (MathF.Abs(p.Side - side) < .01f && MathF.Abs(p.Behind - behind) < .01f)
                return p.Name;
        return "自定义站位";
    }

    internal static bool DrawFormationPreset(string id, ref float side, ref float behind)
    {
        var current = FormationName(side, behind);
        var open = ImGui.BeginCombo($"站位预设##formation{id}", current);
        ParameterHelp.Choice("Formation", current);
        Hint("1 靠近，2 稍远。性格会调整前后距离。可在全局设置开启高级参数以自定义站位。");
        if (!open) return false;

        var changed = false;
        try
        {
            foreach (var preset in FormationPresets)
            {
                if (!ImGui.Selectable($"{preset.Name}##formation{id}{preset.Name}", current == preset.Name))
                    continue;
                side = preset.Side;
                behind = preset.Behind;
                changed = true;
            }
        }
        finally { ImGui.EndCombo(); }
        return changed;
    }

    internal static bool DrawFollowHeight(SettingFields fields, string id, ref float height)
    {
        var changed = fields.SliderFloat(nameof(Configuration.FollowHeightLimit), $"跟随落差上限##followHeight{id}", ref height, 0f, Configuration.MaxFollowHeight, "%.1f 米");
        if (changed) height = Math.Clamp(height, 0f, Configuration.MaxFollowHeight);
        Hint("上下落差在此范围内时继续跟随。前方缺少地面时按你的高度过渡，可能短暂悬空。");
        return changed;
    }

    internal static bool DrawFollowRadius(SettingFields fields, string id, ref float radius)
    {
        var changed = fields.SliderFloat(nameof(Configuration.FollowRadius), $"跟随偏移半径##followRadius{id}", ref radius, 0, Configuration.MaxFollowRadius, "%.2f 米");
        Hint("高度差符合要求时，NPC 在这个水平范围内就不再调整站位。设为 0 时会尽量靠近指定位置。");
        return changed;
    }

    internal static void DrawArrivalTip(float arrive, float radius)
    {
        if (ImGui.IsItemHovered())
            ParameterHelp.Detail(radius > 0
                ? $"用于搭话靠近。当前水平停步由偏移半径控制（{radius:F2} 米）。"
                : $"停止时允许的站位误差为 {NpcBehavior.StopTolerance(arrive):F2} 米。搭话靠近时也使用到位距离。");
    }

    internal static bool DrawVerticalArrival(SettingFields fields, string id, ref float vertical)
    {
        var changed = fields.SliderFloat(nameof(Configuration.VerticalArriveDistance), $"垂直到位距离##verticalArrive{id}", ref vertical,
            0f, Configuration.MaxVerticalArriveDistance, "%.2f 米");
        if (changed) vertical = Math.Clamp(vertical, 0f, Configuration.MaxVerticalArriveDistance);
        Hint("按队形归位时，水平站位和高度差需同时符合要求。0 米要求同高。次到位距离单独按球形范围判断。");
        return changed;
    }

    internal static bool DrawSecondaryArrival(SettingFields fields, string id, ref float radius)
    {
        var changed = fields.SliderFloat(nameof(Configuration.SecondaryArriveDistance), $"次到位距离##secondaryArrive{id}", ref radius,
            0f, Configuration.MaxSecondaryArriveDistance, "%.2f 米");
        if (changed) radius = Math.Clamp(radius, 0f, Configuration.MaxSecondaryArriveDistance);
        Hint("B 版：以你为球心，距离包含高度差。范围内绕行、寻路、无出口等状态连续满 3 秒后就地待机。正常到位、恢复直接跟随或离开范围会清零。0 米关闭。");
        return changed;
    }

    internal static void DrawFollowReadout(NpcMotion? motion)
    {
        if (motion == null) return;
        ImGui.TextWrapped($"移动状态 · {motion.MovementStatus}");
        ImGui.TextWrapped($"水平间距 {motion.PlayerGap:F2} 米   ·   高度差 {motion.VerticalGap:F2} 米   ·   {motion.CurrentGait} {motion.CurrentSpeed:F2} 米/秒");
        if (motion.FollowEnabled && !motion.Actor.Selected && !motion.ExternallyMoved)
            Note($"距移动目标 {motion.GoalError:F2} 米   ·   玩家 {motion.PlayerSpeed:F2} 米/秒");
    }

    private void DrawFollowBlock()
    {
        SubLabel("跟随");
        var follow = _config.FollowEnabled;
        if (Fields.Checkbox(nameof(Configuration.FollowEnabled), "启用跟随##followEnabled", ref follow))
            _config.FollowEnabled = Edited(follow);

        Hint(Tips.Follow);
        var mirror = _config.MirrorPlayerJump;
        if (Fields.Checkbox(nameof(Configuration.MirrorPlayerJump), "跟随玩家一起跳跃##mirrorJump", ref mirror))
            _config.MirrorPlayerJump = Edited(mirror);
        Hint(Tips.MirrorJump);
        var behind = _config.FollowBehind;
        var side = _config.SideOffset;
        if (DrawFormationPreset("main", ref side, ref behind))
        {
            _config.FollowBehind = Edited(behind);
            _config.SideOffset = Edited(side);
        }
        if (!Fields.Advanced)
        {
            DrawFormation(_config);
            return;
        }
        if (Fields.SliderFloat(nameof(Configuration.FollowBehind), "身后距离##follow", ref behind, -6f, 6f, "%.2f 米"))
            _config.FollowBehind = Edited(behind);
        Hint(Tips.Behind);

        if (Fields.SliderFloat(nameof(Configuration.SideOffset), "侧向站位##side", ref side, -8f, 8f, "%.2f 米"))
            _config.SideOffset = Edited(side);
        Hint(Tips.Side);
        DrawFormation(_config);
        var heightLimit = _config.FollowHeightLimit;
        if (DrawFollowHeight(Fields, "main", ref heightLimit))
            _config.FollowHeightLimit = Edited(heightLimit);

        var radius = _config.FollowRadius;
        if (DrawFollowRadius(Fields, "main", ref radius))
            _config.FollowRadius = Edited(Math.Clamp(radius, 0f, Configuration.MaxFollowRadius));

        // ⚠️ v0.17.6（语义按用户定义）：跟随触发 = **玩家离开她一定距离**，距离可调。
        var followAgain = _config.FollowAgainDistance;
        if (Fields.SliderFloat(nameof(Configuration.FollowAgainDistance), "重新跟随距离##followagain", ref followAgain, 1f, 15f, "%.1f 米"))
            _config.FollowAgainDistance = Edited(followAgain);
        Hint(Tips.CatchUp);

        // ── v0.18.4：跟随强度（引力）──
        var followStr = _config.FollowStrength;
        if (Fields.SliderFloat(nameof(Configuration.FollowStrength), "跟随强度##followstr", ref followStr, 0.5f, 2.5f, "%.2f"))
            _config.FollowStrength = Edited(followStr);
        Hint(Tips.Strength);

        DrawFollowReadout(_controller.Motion);

        var scale = _config.SpeedScale;
        if (Fields.SliderFloat(nameof(Configuration.SpeedScale), "速度倍率##speedscale", ref scale, 0.6f, 1.5f, "%.2f×"))
            _config.SpeedScale = Edited(scale);
        Hint(Tips.Speed);

        var arrive = _config.ArriveDistance;
        if (Fields.SliderFloat(nameof(Configuration.ArriveDistance), "到位距离##arrive", ref arrive, 0.5f, Math.Min(8f, _config.RunDistance), "%.1f 米"))
            _config.ArriveDistance = Edited(arrive);
        DrawArrivalTip(arrive, radius);
        var vertical = _config.VerticalArriveDistance;
        if (DrawVerticalArrival(Fields, "main", ref vertical))
            _config.VerticalArriveDistance = Edited(vertical);
        var secondary = _config.SecondaryArriveDistance;
        if (DrawSecondaryArrival(Fields, "main", ref secondary))
            _config.SecondaryArriveDistance = Edited(secondary);
        var run = _config.RunDistance;
        if (Fields.SliderFloat(nameof(Configuration.RunDistance), "开始跑步距离##run", ref run, _config.WalkDistance + 0.8f, 40f, "%.1f 米"))
            _config.RunDistance = Edited(run);
        var walk = _config.WalkDistance;
        if (Fields.SliderFloat(nameof(Configuration.WalkDistance), "转回步行距离##walk", ref walk, 0.5f, Math.Min(30f, run - 0.8f), "%.1f 米"))
            _config.WalkDistance = Edited(walk);

        Hint(Tips.Run);

        SubLabel("瞬移");

        // ⚠️ 三个瞬移参数原本散在「站位」「细则参数」「跟随与动作」三个段落，
        // v0.18.16 收拢到一处 —— 它们描述的是同一件事：什么情况下放弃走路直接瞬移。
        var teleport = _config.TeleportDistance;
        if (Fields.SliderFloat(nameof(Configuration.TeleportDistance), "瞬移距离##tele", ref teleport, _config.StrayDistance + 1f, 60f, "%.0f 米"))
            _config.TeleportDistance = Edited(teleport);
        Hint(Tips.Teleport);

        var tpHeight = _config.TeleportHeight;
        if (Fields.SliderFloat(nameof(Configuration.TeleportHeight), "瞬移高度差##teleheight", ref tpHeight, 4f, 40f, "%.0f 米"))
            _config.TeleportHeight = Edited(tpHeight);
        Hint(Tips.Height);

        // ── v0.18.2：卡住兜底 ──
        // 「移动起来就打断动作」已删除（结构上必然与"铁律 Paused"拉锯成抽搐）。
        // 现在用"卡住多久瞬移到你身边"来兜底 —— 走位移层，不干扰动画。
        var stuckTp = _config.StuckTeleportSeconds;
        if (Fields.SliderFloat(nameof(Configuration.StuckTeleportSeconds), "卡住后瞬移##stucktp", ref stuckTp, 0f, 15f, "%.1f 秒"))
            _config.StuckTeleportSeconds = Edited(stuckTp);
        Hint(Tips.Stuck);
    }

    // ── 演员控制与 Slappy ───────────────────────────────────────

    private void DrawSlappyBlock()
        => DrawSlappyControl(Fields, _controller, _config, null, _controller.SlappyCompatibility.Summary,
            _controller.Motion, _controller.Animator, 0);

    internal static void DrawSlappyControl(SettingFields fields, NpcController controller, Configuration config, SubNpcSetting? slot,
        string compatibility, NpcMotion? motion, NpcAnimator? animator, int actorSlot)
    {
        var enabled = slot?.ExternalControlEnabled ?? config.ExternalControlEnabled;
        if (fields.Checkbox(nameof(Configuration.ExternalControlEnabled), "允许外部接管##slappycontrol", ref enabled))
        {
            if (slot == null) config.ExternalControlEnabled = enabled;
            else slot.ExternalControlEnabled = enabled;
            controller.QueueSave();
        }
        Hint("其他插件控制动作或移动时，NPC 暂停跟随。");

        var share = slot?.ShareSlappyActor ?? config.ShareSlappyActor;
        ImGui.BeginDisabled(!enabled);
        if (fields.Checkbox(nameof(Configuration.ShareSlappyActor), "加入 Slappy 的 DPS 演员列表##guests", ref share))
        {
            if (slot == null) config.ShareSlappyActor = share;
            else slot.ShareSlappyActor = share;
            controller.QueueSave();
        }
        ImGui.EndDisabled();
        if (!enabled) Note("先允许外部接管，才能使用 DPS 演员设置。");
        var ipc = controller.Slappy;
        if (enabled && share)
        {
            ImGui.TextWrapped(ipc?.Status(actorSlot) ?? "Slappy 未连接");
            if (ipc?.CanOpenDps(actorSlot) == true)
            {
                if (ImGui.Button("打开 Slappy DPS 设置##openDps"))
                    ipc.OpenDps(actorSlot, Plugin.Commands);
                var name = slot?.Name ?? config.NpcName;
                var label = string.IsNullOrWhiteSpace(name) ? "对应的演员" : $"「{name}」";
                ImGui.TextWrapped($"在 Editing 里选{label}。修改后请在 Slappy 保存预设。");
            }
        }
        else if (ipc?.WithdrawalFailed == true)
            ImGui.TextWrapped(ipc.Status(actorSlot));
        Note(ipc is { Sampled: true }
            ? $"Pose {(ipc.PoseAvailable ? "在线" : "未检测到")}   ·   Live {(ipc.LiveAvailable ? "在线" : "未检测到")}"
            : "Pose / Live · 等待在场角色");
        ImGui.TextWrapped(compatibility);
        if (motion == null || animator == null)
        {
            fields.ExplainHidden("固定站位、左右、高低、前后、转身、注视玩家、保持动作", "先召唤这个伙伴。");
            return;
        }

        ImGui.Separator();
        Note("站位与动作");
        var actor = motion.Actor;
        var state = motion.ExternallyMoved ? motion.ExternalControlReason
            : actor.Selected ? actor.Ready ? "本地演员" : "等待模型同步"
            : motion.WaitingHere ? "原地等待中"
            : motion.FollowEnabled ? "自主控制" : "跟随已关";
        Wrapped(Jade, $"{state}   ·   {motion.CurrentGait}   ·   {motion.CurrentSpeed:F2} 米/秒");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(animator.ControlSummary);

        ImGui.BeginDisabled(!actor.Selected && (!actor.Ready || motion.ExternallyMoved || motion.IsJumping));
        if (ImGui.Button(actor.Selected ? "解除固定" : "固定站位", new Vector2(-1, 0)))
            actor.Selected = !actor.Selected;
        ImGui.EndDisabled();
        if (!actor.Selected)
        {
            fields.ExplainHidden("左右、高低、前后、转身、注视玩家、保持动作", "先点击「固定站位」。");
            return;
        }

        ImGui.TextWrapped("相对选定时的位置调整。外部接管、换区或送走时自动释放。");
        ImGui.BeginDisabled(!actor.Ready);
        fields.SliderFloat("ActorX", "左右", ref actor.OffsetCm.X, -300, 300, "%.0f 厘米");
        fields.SliderFloat("ActorY", "高低", ref actor.OffsetCm.Y, -300, 300, "%.0f 厘米");
        fields.SliderFloat("ActorZ", "前后", ref actor.OffsetCm.Z, -300, 300, "%.0f 厘米");
        fields.SliderFloat("ActorTurn", "转身", ref actor.TurnDegrees, -180, 180, "%.0f°");
        if (ImGui.SmallButton("站位归零"))
        {
            actor.OffsetCm = default;
            actor.TurnDegrees = 0;
        }
        BesideIfFits("注视玩家", checkBox: true);
        fields.Checkbox("ActorLook", "注视玩家##actorLook", ref actor.LookAtPlayer);

        if (ImGui.BeginCombo("保持动作", actor.Timeline == 0 ? "自然站立" : actor.ActionName))
        {
            if (ImGui.Selectable("自然站立", actor.Timeline == 0))
            {
                actor.ActionName = "";
                actor.Timeline = 0;
            }
            foreach (var name in animator.AvailableActions)
                if (ImGui.Selectable(name, actor.ActionName == name))
                    animator.SelectActorAction(actor, name);
            ImGui.EndCombo();
        }
        ParameterHelp.Choice("ActorPose", actor.Timeline == 0 ? "自然站立" : actor.ActionName);
        if (actor.Timeline != 0)
        {
            if (ImGui.SmallButton("释放动作"))
            {
                actor.ActionName = "";
                actor.Timeline = 0;
            }
            BesideIfFits($"动作编号 {animator.WrittenBase}");
            Note($"动作编号 {animator.WrittenBase}");
        }
        ImGui.EndDisabled();
    }

    // ── 分组 4：绕障 ─────────────────────────────────────────────

    /// <summary>主副 NPC 共用本地避障，可选导航只提供步行路点。</summary>
    private void DrawAvoidanceBlock()
    {
        var avoidNpcs = _config.AvoidNpcs;
        if (Fields.Checkbox(nameof(Configuration.AvoidNpcs), "NPC 互相避让##avoidNpcs", ref avoidNpcs))
            _config.AvoidNpcs = Edited(avoidNpcs);
        Hint(Tips.AvoidNpcs);

        var avoidPlayer = _config.AvoidPlayer;
        if (Fields.Checkbox(nameof(Configuration.AvoidPlayer), "玩家避让##avoidPlayer", ref avoidPlayer))
            _config.AvoidPlayer = Edited(avoidPlayer);
        Hint(Tips.AvoidPlayer);

        var avoid = _config.AvoidanceEnabled;
        if (Fields.Checkbox(nameof(Configuration.AvoidanceEnabled), "墙体避障##avoid", ref avoid))
        {
            _config.AvoidanceEnabled = Edited(avoid);
            if (_controller.Motion is { } m)
                m.AvoidanceEnabled = avoid;
        }
        Hint(Tips.Avoid);

        // ── v0.18.3：这两项配置从 0.13.0 就存在，现在绕行模块真正接上了 ──
        var jump = _config.AllowJump;
        if (Fields.Checkbox(nameof(Configuration.AllowJump), "允许越障跳跃##jump", ref jump))
            _config.AllowJump = Edited(jump);
        Hint(Tips.ObstacleJump);

        if (!Fields.Advanced) return;
        var detourDur = _config.DetourDuration;
        if (Fields.SliderFloat(nameof(Configuration.DetourDuration), "检查直线路径##detourdur", ref detourDur, 0.3f, 3f, "%.1f 秒"))
        {
            _config.DetourDuration = Edited(detourDur);
            if (_controller.Motion is { } m1)
                m1.DetourDuration = detourDur;
        }
        Hint(Tips.Direct);

        var detourCd = _config.DetourCooldown;
        if (Fields.SliderFloat(nameof(Configuration.DetourCooldown), "寻路重试间隔##detourcd", ref detourCd, 0f, 3f, "%.1f 秒"))
        {
            _config.DetourCooldown = Edited(detourCd);
            if (_controller.Motion is { } m2)
                m2.DetourCooldown = detourCd;
        }
        Hint(Tips.Retry);
    }

    // ── 分组 5：站定节奏与视线 ────────────────────────────────────

    internal static bool DrawRoamInterval(SettingFields fields, ref int min, ref int max)
    {
        var custom = max > 0;
        bool changed = fields.Checkbox("CustomRoam", "自定义游荡间隔时间", ref custom);
        if (changed) (min, max) = custom ? SettingFields.CustomRoam : (0, 0);
        if (custom)
        {
            changed |= fields.InputInt(nameof(Configuration.RoamIntervalMin), "游荡最短间隔（秒）", ref min, 1, max, 1, 10);
            min = Math.Clamp(min, 1, Configuration.MaxRoamInterval);
            changed |= fields.InputInt(nameof(Configuration.RoamIntervalMax), "游荡最长间隔（秒）", ref max, min, Configuration.MaxRoamInterval, 1, 10);
            max = Math.Clamp(max, min, Configuration.MaxRoamInterval);
            Note($"范围 1～{Configuration.MaxRoamInterval} 秒。每次游荡结束后随机取一次，两值相同则固定。首次仍按待机节奏，忙碌时顺延。");
        }
        else
        {
            fields.ExplainHidden("游荡最短间隔（秒）、游荡最长间隔（秒）", "先开启「自定义游荡间隔时间」。");
            Note("沿用原有的待机等待和随机游荡概率。");
        }
        return changed;
    }

    internal static void DrawRoamHint(float wait)
    {
        if (ImGui.IsItemHovered())
            ParameterHelp.Detail($"空闲 {wait:0.#}～{wait * (1 + NpcBehavior.IdleWaitVariation):0.#} 秒后环顾或走动。你离开时恢复跟随。");
    }

    /// <summary>她站着不动时的行为：游荡、小动作、头部视线。
    /// ⚠️ 头部视线一族（开关 / 转幅 / 转身概率）原本散在「行为」和「细则参数」两处，收拢到这里。</summary>
    private void DrawIdleBlock()
    {
        SubLabel("游荡与小动作");
        var actions = _config.IdleActions;
        if (Fields.Checkbox(nameof(Configuration.IdleActions), "待机小动作##actions", ref actions))
            _config.IdleActions = Edited(actions);

        if (Fields.Advanced)
        {
            var roamMax = _config.RoamRange;
            if (Fields.SliderFloat(nameof(Configuration.RoamRange), "游荡范围##roammax", ref roamMax, 1f, 20f, "%.1f 米"))
                _config.RoamRange = Edited(roamMax);
            DrawRoamHint(_config.LookAroundAfter);
            int rMin = _config.RoamIntervalMin, rMax = _config.RoamIntervalMax;
            if (DrawRoamInterval(Fields, ref rMin, ref rMax))
                (_config.RoamIntervalMin, _config.RoamIntervalMax) = Edited((rMin, rMax));

            var gMin = _config.IdleGestureMin;
            if (Fields.SliderFloat(nameof(Configuration.IdleGestureMin), "小动作最短间隔##gmin", ref gMin, 1f, 60f, "%.0f 秒"))
                _config.IdleGestureMin = Edited(MathF.Max(1f, gMin));

            var gMax = MathF.Max(gMin + 1f, _config.IdleGestureMax);
            if (Fields.SliderFloat(nameof(Configuration.IdleGestureMax), "小动作最长间隔##gmax", ref gMax, MathF.Max(2f, gMin + 1f), 180f, "%.0f 秒"))
                _config.IdleGestureMax = Edited(MathF.Max(_config.IdleGestureMin + 1f, gMax));
        }

        SubLabel("动作时机");

        var blockMoving = _config.BlockGesturesWhileMoving;
        if (Fields.Checkbox(nameof(Configuration.BlockGesturesWhileMoving), "移动时不做动作##blockmoving", ref blockMoving))
            _config.BlockGesturesWhileMoving = Edited(blockMoving);
        Hint(Tips.Moving);

        SubLabel("头部视线");

        // v0.18.32 最终语义（用户裁定，优先级从高到低）：
        //   「始终不注视玩家」   = 最高优先级：勾=完全不看，上面两项失效（置灰）。
        //   「站定时用头/视线看」= 纯移动闸门（不再覆盖频率）：勾=怎么看交给下一项，走动时收回视线；
        //                          不勾=同样交给下一项，站定/行动都照它执行。
        //   「始终注视玩家」     = 注视频率（始终生效）：勾=一直看；不勾=60% 占视（10~20 秒看 / 5~10 秒移开）。
        var never = _config.NeverGazeAtPlayer;

        if (never)
            ImGui.BeginDisabled();

        var head = _config.CameraHeadLook;
        if (Fields.Checkbox(nameof(Configuration.CameraHeadLook), "站定时转头注视##headlook", ref head))
            _config.CameraHeadLook = Edited(head);
        Hint(Tips.Standing);

        var alwaysGaze = _config.AlwaysGazeAtPlayer;
        if (Fields.Checkbox(nameof(Configuration.AlwaysGazeAtPlayer), "始终注视玩家##alwaysgaze", ref alwaysGaze))
            _config.AlwaysGazeAtPlayer = Edited(alwaysGaze);
        Hint(Tips.Gaze);

        // v0.18.34：自然张望参数面板可调（「始终注视玩家」不勾选时生效）。
        if (Fields.Advanced && !alwaysGaze && !never)
        {
            var lookPct = _config.GazeLookPercent;
            if (Fields.SliderFloat(nameof(Configuration.GazeLookPercent), "注视概率##gazepct", ref lookPct, 0f, 100f, "%.0f%%"))
                _config.GazeLookPercent = Edited(lookPct);

            var lookMin = _config.GazeLookMin;
            if (Fields.SliderFloat(nameof(Configuration.GazeLookMin), "最短注视时间##gazelookmin", ref lookMin, 1f, 60f, "%.0f 秒"))
                _config.GazeLookMin = Edited(MathF.Max(1f, lookMin));

            var lookMax = MathF.Max(lookMin, _config.GazeLookMax);
            if (Fields.SliderFloat(nameof(Configuration.GazeLookMax), "最长注视时间##gazelookmax", ref lookMax, MathF.Max(2f, lookMin), 120f, "%.0f 秒"))
                _config.GazeLookMax = Edited(MathF.Max(lookMin, lookMax));

            var awayMin = _config.GazeAwayMin;
            if (Fields.SliderFloat(nameof(Configuration.GazeAwayMin), "最短移开时间##gazeawaymin", ref awayMin, 1f, 60f, "%.0f 秒"))
                _config.GazeAwayMin = Edited(MathF.Max(1f, awayMin));

            var awayMax = MathF.Max(awayMin, _config.GazeAwayMax);
            if (Fields.SliderFloat(nameof(Configuration.GazeAwayMax), "最长移开时间##gazeawaymax", ref awayMax, MathF.Max(2f, awayMin), 120f, "%.0f 秒"))
                _config.GazeAwayMax = Edited(MathF.Max(awayMin, awayMax));

        }
        else Fields.ExplainHidden("注视概率、最短注视时间、最长注视时间、最短移开时间、最长移开时间",
            "先关闭「始终注视玩家」和「始终不注视玩家」。");

        if (never)
            ImGui.EndDisabled();

        if (Fields.Checkbox(nameof(Configuration.NeverGazeAtPlayer), "始终不注视玩家##nevergaze", ref never))
            _config.NeverGazeAtPlayer = Edited(never);
        Hint(Tips.Never);

        if (Fields.Advanced)
        {
            var headLimit = _config.HeadTurnLimitDeg;
            if (Fields.SliderFloat(nameof(Configuration.HeadTurnLimitDeg), "最大转头角度##headlimit", ref headLimit, 20f, 160f, "%.0f°"))
                _config.HeadTurnLimitDeg = Edited(headLimit);
            Hint(Tips.TurnLimit);

            var chance = _config.TurnChancePercent;
            if (Fields.SliderFloat(nameof(Configuration.TurnChancePercent), "超出角度时转身概率##turnchance", ref chance, 0f, 100f, "%.0f%%"))
                _config.TurnChancePercent = Edited(chance);
            Hint(Tips.TurnChance);
        }

        var react = _config.SceneReactions;
        if (Fields.Checkbox(nameof(Configuration.SceneReactions), "对战斗 / 生产有反应##react", ref react))
            _config.SceneReactions = Edited(react);

        // ── v0.18.69.21 挂机模式 ──
        SubLabel("挂机模式");

        var afk = _config.AfkModeEnabled;
        if (Fields.Checkbox(nameof(Configuration.AfkModeEnabled), "挂机时坐下##afkmode", ref afk))
        {
            _config.AfkModeEnabled = Edited(afk);
        }
        Hint("挂机时坐下并暂停自动说话。移动、状态变化或做表情动作时恢复。副 NPC 默认沿用这里的设置。");

        var afkSecs = _config.AfkTimeoutSeconds;
        if (Fields.InputFloat(nameof(Configuration.AfkTimeoutSeconds), "挂机等待（秒）##afksecs", ref afkSecs, 10f, 60f, "%.0f"))
        {
            _config.AfkTimeoutSeconds = Edited(Math.Clamp(afkSecs, 1f, 3600f));
        }
        Hint("可填 1 到 3600 秒，修改后重新计时。");

        SubLabel("目标交互");

        var targetable = _config.TargetableByPlayer;
        if (Fields.Checkbox(nameof(Configuration.TargetableByPlayer), "允许鼠标或 Tab 选中##targetable", ref targetable))
            _config.TargetableByPlayer = Edited(targetable);

        BesideIfFits("选中主 NPC");
        ImGui.BeginDisabled(_controller.CombatTargetingBlocked);
        if (ImGui.SmallButton("选中主 NPC##selectnow"))
            _selectResult = _controller.SelectMainNpc();

        ImGui.EndDisabled();
        if (NpcTargetable.FallbackHits > 0) ImGui.TextWrapped($"补选 {NpcTargetable.FallbackHits} 次，最近一次 {NpcTargetable.FallbackLast}");
        if (_selectResult.Length > 0)
            ImGui.TextWrapped("手动选中：" + _selectResult);
    }

    private void DrawTargetOptions()
    {
        var blockCombatTargeting = !_config.TargetableInCombat;
        if (Fields.Checkbox(nameof(Configuration.TargetableInCombat), "战斗中无法选中 SNPC##targetablecombat", ref blockCombatTargeting))
            _config.TargetableInCombat = Edited(!blockCombatTargeting);
        Hint("进战时取消已选中的主、副 NPC，禁用鼠标、Tab 和手动选中。脱战后恢复各自设置。");

        var clickFb = _config.TargetClickFallback;
        if (Fields.Checkbox(nameof(Configuration.TargetClickFallback), "点击无反应时补选目标##clickfallback", ref clickFb))
            _config.TargetClickFallback = Edited(clickFb);
        Hint("点击 NPC 却没选中时再试一次。对所有 NPC 生效。");
    }

    private void DrawAnimationBlock()
    {
        var lipSync = _config.LipSyncEnabled;
        if (Fields.Checkbox(nameof(Configuration.LipSyncEnabled), "说话时动嘴##lipsync", ref lipSync))
        {
            _config.LipSyncEnabled = Edited(lipSync);
        }
        Hint(Tips.Lips);

        if (!Fields.Advanced) return;
        if (_config.LipSyncEnabled)
        {
            var flap = _config.LipFlapSeconds;
            if (Fields.SliderFloat(nameof(Configuration.LipFlapSeconds), "口型间隔##lipflap", ref flap, 0.05f, 0.6f, "%.2f 秒"))
            {
                _config.LipFlapSeconds = Edited(flap);
            }
            Hint(Tips.LipSpeed);
        }
        else Fields.ExplainHidden("口型间隔", "先开启「说话时动嘴」。");

        var turnSpeed = _config.TurnPlaybackSpeed;
        if (Fields.SliderFloat(nameof(Configuration.TurnPlaybackSpeed), "转身动作速度##turnspeed", ref turnSpeed, 0.25f, 3f, "%.2f×"))
            _config.TurnPlaybackSpeed = Edited(turnSpeed);
        Hint(Tips.TurnSpeed);
    }

    private void DrawVoiceBalloon()
    {
        SubLabel("角色语音");

        var voiceOn = _config.VoiceEnabled;
        if (Fields.Checkbox(nameof(Configuration.VoiceEnabled), "说话时发声##voiceon", ref voiceOn))
            _config.VoiceEnabled = Edited(voiceOn);

        if (Fields.Advanced)
        {
            // ① 嗓音：决定"用哪种声音"
            var preset = _config.VoicePresetId;
            if (Fields.SliderInt(nameof(Configuration.VoicePresetId), "嗓音##voicepreset", ref preset, 0, 24, preset == 0 ? "沿用外观来源" : "%d"))
                _config.VoicePresetId = Edited(Math.Clamp(preset, 0, 255));
            Hint(Tips.Voice);

            BesideIfFits("", extra: 4 * ImGui.GetFontSize());
            ImGui.SetNextItemWidth(4 * ImGui.GetFontSize());
            if (Fields.InputId(nameof(Configuration.VoicePresetId), "##voicepresetnum", ref preset, 255))
                _config.VoicePresetId = Edited(preset);

            // ② 语音行号：决定"发哪一声"
            var line = _config.VoiceLineId;
            if (Fields.SliderInt(nameof(Configuration.VoiceLineId), "声音编号##voiceline", ref line, 0, 40, line == 0 ? "不发声" : "%d"))
                _config.VoiceLineId = Edited(Math.Clamp(line, 0, 9999));
            Hint(Tips.VoiceLine);

            BesideIfFits("试听");
            if (ImGui.SmallButton("试听##voiceaudition"))
            {
                var addr = _controller.NpcAddress;
                if (addr != nint.Zero)
                    NpcVoice.Audition((Character*)addr, Math.Max(0, _config.VoiceLineId));
            }
            Hint(Tips.Preview);

            ImGui.SetNextItemWidth(5 * ImGui.GetFontSize());
            if (Fields.InputId(nameof(Configuration.VoiceLineId), "自定义编号##voicecustom", ref line, 9999))
                _config.VoiceLineId = Edited(line);

            if (!NpcVoice.LastPlayOk && _config.VoiceLineId != 0)
                Wrapped(Warning, "语音播放失败。请检查 NPC 是否在场和声音编号。");

            if (!string.IsNullOrEmpty(NpcVoice.LastError))
                Wrapped(Warning, "接口报错：" + NpcVoice.LastError);
        }

        SubLabel("头顶气泡");

        var balloonOn = _config.BalloonEnabled;
        if (Fields.Checkbox(nameof(Configuration.BalloonEnabled), "说话时显示气泡##balloonon", ref balloonOn))
            _config.BalloonEnabled = Edited(balloonOn);
        Hint(Tips.Balloon);

        if (!Fields.Advanced) return;
        var balloonSec = _config.BalloonSeconds;
        if (Fields.SliderFloat(nameof(Configuration.BalloonSeconds), "停留时长##balloonsec", ref balloonSec, 0.5f, 30f, "%.1f"))
            _config.BalloonSeconds = Edited(balloonSec);
        Hint(Tips.BalloonTime);

        BesideIfFits("测试气泡");
        if (ImGui.SmallButton("测试气泡##balloontest"))
        {
            var addr2 = _controller.NpcAddress;
            if (addr2 != nint.Zero)
                NpcBalloon.Show((Character*)addr2, "气泡测试", _config.BalloonSeconds);
        }

        if (!string.IsNullOrEmpty(NpcBalloon.LastSummary)) Note(NpcBalloon.LastSummary);

        if (!string.IsNullOrEmpty(NpcBalloon.LastError))
            Wrapped(Warning, "接口报错：" + NpcBalloon.LastError);
    }

    // ── 分组 6：高级与调试（默认折叠）────────────────────────────

    private void DrawAdvancedBlock()
    {
        SubLabel("行走动画");

        // 自动取的是玩家角色自己的 normal/walk 与 normal/run（在 ActionTimeline 表里
        // 精确匹配这两行）。旧实现取"第一个名字里带 run 的行"，那取到的是技能动画。
        var manual = _config.WalkTimelineId;
        if (Fields.InputInt(nameof(Configuration.WalkTimelineId), "行走行号##walkrow", ref manual, 0, ushort.MaxValue))
            _config.WalkTimelineId = Edited(Math.Clamp(manual, 0, ushort.MaxValue));

        _controller.DescribeTimelines(out var walk, out var run, out var walkSrc, out var runSrc);
        Note(walk == 0 ? "行走动作：没找到"
                                      : $"行走动作 #{walk}（{walkSrc}）");
        Note(run  == 0 ? "奔跑动作：没找到，跑起来会沿用走路动作"
                                      : $"奔跑动作 #{run}（{runSrc}）");

        SubLabel("诊断");

        var trace = _config.TurnTraceDebug;
        if (Fields.Checkbox(nameof(Configuration.TurnTraceDebug), "记录转身诊断##trace", ref trace))
            _config.TurnTraceDebug = Edited(trace);
        if (ImGui.IsItemHovered()) ParameterHelp.Detail("排查「转身动作中断」时才开。会逐帧写入 turn-trace.txt，平时保持关闭。");

        ImGui.Spacing();

        // 只读诊断：把她此刻的"可绘制性"打进日志（索引/类型/就绪/绘制对象/渲染标志/模型/坐标）。
        // 不创建、不销毁任何对象 —— 出问题时按一下，日志里就有定位所需的一切。
        if (ImGui.Button("保存诊断信息"))
            _controller.LogDiagnostics();
    }

    // ── 底部 ─────────────────────────────────────────────────────

    private static readonly string VersionLabel = $"SmartNpc  v{Plugin.DisplayVersion}";

    private void DrawFooter()
    {
        var (text, color) = _controller.SaveError != null ? ("保存失败", Warning)
            : _controller.SavePending ? ("等待保存", Gold) : ("自动保存", Muted);
        var x = ImGui.GetCursorPosX();
        var right = x + ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X;
        var room = right - x - ImGui.GetStyle().ItemSpacing.X;
        ImGui.AlignTextToFramePadding();
        if (_undo.Last is { } entry)
            DrawUndoButton(entry, room);
        else
        {
            ImGui.TextDisabled(VersionLabel);
            Hint("纯视觉效果插件，不参与战斗、制作、任务，也不会上传任何数据。");
        }
        if (ImGui.GetItemRectSize().X <= room)
        {
            ImGui.SameLine(right);
            ImGui.TextColored(color, text);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("连续调整参数时，停止编辑约 1.5 秒后保存。");
        }
        DrawUndoPreview();
    }

    /// <summary>
    /// 把一段控件包进"禁用区"。
    /// <c>ImGui.BeginDisabled</c> 返回 void，不能用 using，所以统一走这里。
    /// </summary>
    private static void Group(bool disabled, Action body)
    {
        ImGui.BeginDisabled(disabled);
        try { body(); }
        finally { ImGui.EndDisabled(); }
    }

    private T Edited<T>(T value)
    {
        _controller.QueueSave();
        return value;
    }

    private void ApplyLiveSettings()
    {
        if (!_controller.SettingsChanged) return;
        _config.Sanitize();
        _controller.ApplySettings(_config);
    }
}
