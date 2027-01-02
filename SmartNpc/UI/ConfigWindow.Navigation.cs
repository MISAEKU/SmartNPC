using System.Numerics;
using Dalamud.Bindings.ImGui;
using SmartNpc.Core;
using static SmartNpc.UI.NpcUi;

namespace SmartNpc.UI;

// 角色分类与顺序只维护一份。每个角色的内容与控件 ID 仍相互独立。
internal enum ActorSection
{
    Identity, Appearance, Follow, Avoidance, Idle, Pose, Dialogue, Voice, Animation, Actions, ActorControl
}

public sealed unsafe partial class ConfigWindow
{
    private enum Page { Team, Character, Social, Mood, General }
    private static readonly string[] Pages = ["队伍总览", "角色设置", "伙伴社交", MoodTitle, "全局设置"];
    private readonly record struct Section(ActorSection Id, string Title, bool Expanded = true);
    private static readonly (string Title, Section[] Sections)[] Categories =
    [
        ("档案", [new(ActorSection.Identity, "身份与性格"), new(ActorSection.Appearance, "外观与召唤")]),
        ("移动", [new(ActorSection.Follow, "站位、跟随与瞬移"), new(ActorSection.Avoidance, "避让与绕障")]),
        ("待机", [new(ActorSection.Pose, "待机姿势"), new(ActorSection.Idle, "游荡、视线与挂机")]),
        ("交流", [new(ActorSection.Dialogue, "台词与回应"), new(ActorSection.Voice, "语音与气泡")]),
        ("动作", [new(ActorSection.Actions, "播放动作"), new(ActorSection.ActorControl, "演员控制与 Slappy"),
                 new(ActorSection.Animation, "口型与转身动画", false)]),
    ];
    private static readonly string[] CategoryNames = Categories.Select(c => c.Title).ToArray();
    private static readonly string[] SlotNames = Enumerable.Range(0, Configuration.ActorCount)
        .Select(i => i == 0 ? "主" : $"副 {i}").ToArray();

    private Page _page;
    private int _slot;
    private int _category;

    private bool Present(int i) => i == 0 ? _controller.HasNpc : _controller.SubNpcs?.IsAlive(i - 1) == true;

    // 只有点击总览卡片的「设置」才跳页。下拉框在角色页、情绪页和搜索中共用当前槽位。
    private void SelectCharacter(int slot)
    {
        _slot = slot;
        _page = Page.Character;
    }

    private SubNpcPanel? SelectedSubPanel => _slot == 0 ? null : _subPanels[_slot - 1];

    private string SlotLabel(int i, bool menuItem)
    {
        var sub = i == 0 ? null : _config.SubNpcs[i - 1];
        var slot = i == 0 ? "主 NPC" : SlotNames[i];
        var state = Present(i) ? "在场" : sub is { Enabled: false } ? "未启用" : "未召唤";
        var name = NpcNaming.EffectiveName(i == 0 ? _config.NpcName : sub?.Name, "未命名");
        // 手改配置也只显示一行。避免名字中的 ## 或末尾 # 与 ImGui 的 ID 分隔符冲突。
        name = name.ReplaceLineEndings(" ").Replace('\0', ' ');
        if (name.Contains("##") || name.EndsWith('#')) name = name.Replace('#', '＃');
        var label = $"{slot} · {state} · {name}";
        return menuItem ? $"{label}###slot{i}" : label;
    }

    private void DrawSlotPicker()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Gold, "角色");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1f);
        var current = _slot;
        if (!ImGui.BeginCombo("##characterSlot", SlotLabel(current, menuItem: false))) return;
        try
        {
            for (var i = 0; i < SlotNames.Length; ++i)
            {
                var selected = i == current;
                if (ImGui.Selectable(SlotLabel(i, menuItem: true), selected)) _slot = i;
                if (selected) ImGui.SetItemDefaultFocus();
            }
        }
        finally { ImGui.EndCombo(); }
    }

    public override void Draw()
    {
        ParameterHelp.BeginFrame();
        _editLabel = null;
        _undo.Begin(_config, ProfileId, _controller.SettingsRevision, ImGui.GetFrameCount());
        var searching = DrawSearchBar();
        if (!searching)
        {
            _page = (Page)Navigation("pages", Pages, (int)_page);
            ImGui.Separator();
            if (_page is Page.Character or Page.Mood) DrawSlotPicker();
            if (_page == Page.Character)
            {
                ImGui.Spacing();
                SubLabel("设置分类");
                _category = Navigation("category", CategoryNames, _category, secondary: true);
                ImGui.Separator();
            }
            else if (_page == Page.Social) DrawSocialHeader();
        }

        if (_controller.SaveError is { } error)
        {
            Wrapped(Warning, error);
            BesideIfFits("重试保存");
            if (ImGui.SmallButton("重试保存")) _controller.SaveNow();
        }

        // 只固定导航与页脚。窄窗、高缩放或长名字时，所有操作均能通过滚动到达。
        var id = searching ? $"##search{_slot}-{CurrentMatch?.Page}-{CurrentMatch?.Section}" : _page switch
        {
            Page.Character => $"##actor{_slot}-{_category}",
            Page.Social => $"##social{_socialPage}",
            Page.Mood => $"##mood{_slot}",
            _ => $"##page{(int)_page}",
        };
        var height = MathF.Max(ImGui.GetFrameHeight(), ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing());
        var visible = ImGui.BeginChild(id, new Vector2(0, height), false, ImGuiWindowFlags.None);
        try
        {
            if (visible)
            {
                var style = ImGui.GetStyle();
                var room = ImGui.GetContentRegionAvail().X - style.IndentSpacing;
                var labelSpace = ImGui.CalcTextSize("超出角度时转身概率").X + style.ItemInnerSpacing.X;
                ImGui.PushItemWidth(MathF.Max(4 * ImGui.GetFontSize(), MathF.Min(room * .55f, room - labelSpace)));
                try
                {
                    if (searching) DrawSearchResult();
                    else switch (_page)
                    {
                        case Page.Team: DrawTeam(); break;
                        case Page.Character: DrawCharacter(); break;
                        case Page.Social: DrawSocial(_socialPage); break;
                        case Page.Mood: DrawMoodSettings(); break;
                        case Page.General: DrawGeneral(); break;
                    }
                    ImGui.Spacing();
                }
                finally { ImGui.PopItemWidth(); }
            }
        }
        finally { ImGui.EndChild(); }
        ParameterHelp.Draw();
        ApplyLiveSettings();
        // 先计入联动钳位，再显示本次操作。页脚的撤销本身不入栈。
        _undo.End(_config, _controller.SettingsRevision, ImGuiP.GetActiveID(), _editLabel,
            EditArea(searching));
        DrawFooter();
    }

    private void DrawTeam()
    {
        int count = 0;
        for (int i = 0; i < Configuration.ActorCount; ++i)
            if (Present(i)) ++count;
        SubLabel($"在场  {count} / {Configuration.ActorCount}");
        var (columns, size) = Grid("召唤已启用", 2);
        if (ImGui.Button("召唤已启用", size)) _controller.SummonTeam();
        Hint("召唤主 NPC 和已启用的副 NPC。已在场的角色留在原位。");
        if (columns == 2) ImGui.SameLine();
        if (ImGui.Button("全部送走", size)) _controller.DismissTeam();
        Hint("同时取消等待中的重召唤，保留角色设置。");
        ImGui.Spacing();

        for (int i = 0; i < Configuration.ActorCount; ++i)
        {
            ImGui.PushID(i);
            try { DrawCard(i, overview: true); }
            finally { ImGui.PopID(); }
        }
        Note("点「启用」开放副槽，再点「召唤」让伙伴入场。可在角色设置中停用副槽。");
    }

    private void DrawCard(int i, bool overview)
    {
        var sub = i == 0 ? null : _config.SubNpcs[i - 1];
        var manager = _controller.SubNpcs;
        var alive = Present(i);
        var enabled = sub?.Enabled ?? true;
        var status = sub == null ? _controller.StatusText : manager == null ? "副 NPC 服务未就绪"
            : !enabled && !alive ? "槽位未启用" : manager.StatusText(i - 1);
        var motion = sub == null ? _controller.Motion : manager?.MotionOf(i - 1);
        var name = NpcNaming.EffectiveName(sub?.Name ?? _config.NpcName, "未命名");
        var action = StatusCard($"{SlotNames[i]} · {name}", status, alive, sub == null || manager != null,
            alive && motion?.CollisionFailed == true, overview, enabled);
        if (action == CardAction.Edit)
        {
            SelectCharacter(i);
            _searchText = "";
        }
        else if (action == CardAction.Toggle)
        {
            if (sub == null) _controller.ToggleSummon();
            else if (alive) manager?.Dismiss(i - 1);
            else if (!enabled) sub.Enabled = Edited(true);
            else manager?.Summon(i - 1);
        }
    }

    private void DrawCharacter()
    {
        DrawCard(_slot, overview: false);
        var panel = SelectedSubPanel;
        panel?.DrawSlotSwitch();
        foreach (var section in Categories[_category].Sections)
        {
            if (!Header(section.Title, section.Expanded)) continue;
            ImGui.Indent();
            try
            {
                if (panel == null) DrawMainSection(section.Id);
                else panel.DrawSection(section.Id);
            }
            finally { ImGui.Unindent(); }
        }
        if (panel != null && _category == 0) panel.DrawCopySettings();
    }

    private void DrawMainSection(ActorSection section)
    {
        switch (section)
        {
            case ActorSection.Identity: DrawMainBasicsBlock(); break;
            case ActorSection.Appearance: DrawAppearanceBlock(); break;
            case ActorSection.Follow: DrawFollowBlock(); break;
            case ActorSection.Avoidance: DrawAvoidanceBlock(); break;
            case ActorSection.Pose: DrawIdleEmoteSection(); break;
            case ActorSection.Idle: DrawIdleBlock(); break;
            case ActorSection.Dialogue: DrawLinesSection(); break;
            case ActorSection.Voice: DrawVoiceBalloon(); break;
            case ActorSection.Actions: DrawActionSection(); break;
            case ActorSection.ActorControl: DrawSlappyBlock(); break;
            case ActorSection.Animation: DrawAnimationBlock(); break;
        }
    }

    private Task<string>? _package;
    private string? _exportPath;
    private bool _exportFailed;

    private void DrawPresetExport()
    {
        Note("导出全队和各槽的通用数值与开关，保留站位和继承关系。姓名、性格、称谓、设计、语音编号、指定姿势及共享授权不会写入。");
        if (_package is { IsCompleted: true } result)
        {
            _exportFailed = !result.IsCompletedSuccessfully;
            _exportPath = _exportFailed ? result.Exception?.GetBaseException().Message : result.Result;
            _package = null;
        }
        ImGui.BeginDisabled(_package != null);
        var share = ImGui.Button("生成分享包");
        Hint("生成包含当前通用预设的插件 ZIP。仅保存到本机，不会自动上传。");
        BesideIfFits("仅导出预设");
        var export = ImGui.Button("仅导出预设");
        ImGui.EndDisabled();
        Hint("写入插件配置子目录，再次导出会替换上次的通用预设。");
        if (share || export)
        {
            try
            {
                var folder = Plugin.PluginInterface.ConfigDirectory;
                var snapshot = SharedPreset.Export(_config);
                _exportFailed = false;
                if (share)
                {
                    var installation = Plugin.PluginInterface.AssemblyLocation.DirectoryName!;
                    _exportPath = "正在生成分享包…";
                    _package = Task.Run(() => PresetPackage.Save(installation, folder.FullName, snapshot));
                }
                else
                {
                    folder.Create();
                    var path = Path.Combine(folder.FullName, SharedPreset.FileName);
                    File.WriteAllBytes(path, snapshot);
                    _exportPath = path;
                }
            }
            catch (Exception ex)
            {
                _exportFailed = true;
                _exportPath = ex.Message;
            }
        }
        if (_exportPath != null) Wrapped(_exportFailed ? Warning : Jade, _exportPath);
        Note("将 SmartNpc.defaults.json 与 SmartNpc.dll 放在同一目录，新用户首次加载时自动使用。已有存档保持原设置。");
    }

    private bool DrawDisplayOption()
    {
        SubLabel("界面显示");
        var showAdvanced = _config.ShowAdvancedSettings;
        if (Fields.Checkbox(nameof(Configuration.ShowAdvancedSettings), "显示高级参数设置##showAdvanced", ref showAdvanced))
            _config.ShowAdvancedSettings = Edited(showAdvanced);
        Hint("打开后显示高级参数与诊断入口。关闭时保留基础开关和常用设置，避免误改细节参数。");
        if (!showAdvanced)
            Note("高级参数已隐藏。需要调整移动、动画、语音或诊断细节时，勾选上方选项。");

        return showAdvanced;
    }

    private void DrawGeneral()
    {
        var showAdvanced = DrawDisplayOption();
        if (Header("启动与召唤", true)) DrawStartup();
        if (Header("全队目标交互", true)) DrawTargetOptions();
        if (Header("天气与时段", true)) DrawTimeSource();
        if (Header("通用预设", false)) DrawPresetExport();
        if (showAdvanced && Header("高级参数与诊断", true)) DrawAdvancedBlock();
    }
}
