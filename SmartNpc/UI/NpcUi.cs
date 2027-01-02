using System.Numerics;
using Dalamud.Bindings.ImGui;
using SmartNpc.Core;

namespace SmartNpc.UI;

/// <summary>所有槽位共用的窗口样式和布局。距离均以当前 ImGui 字体或控件间距为准。</summary>
internal static class NpcUi
{
    internal static readonly Vector4 Jade = new(.48f, .91f, .82f, 1);
    internal static readonly Vector4 Gold = new(.94f, .81f, .56f, 1);
    internal static readonly Vector4 Warning = new(1, .65f, .51f, 1);
    internal static readonly Vector4 Muted = new(.68f, .76f, .82f, 1);
    private static readonly Vector4 Selected = new(.10f, .38f, .37f, 1);

    private static readonly (ImGuiCol Key, Vector4 Value)[] Palette =
    [
        (ImGuiCol.WindowBg, new(.065f, .095f, .135f, .98f)),
        (ImGuiCol.TitleBg, new(.09f, .14f, .19f, 1)),
        (ImGuiCol.TitleBgActive, new(.11f, .19f, .24f, 1)),
        (ImGuiCol.Border, new(.25f, .37f, .43f, .85f)),
        (ImGuiCol.ScrollbarBg, new(.06f, .09f, .13f, .65f)),
        (ImGuiCol.ScrollbarGrab, new(.24f, .36f, .42f, 1)),
        (ImGuiCol.ScrollbarGrabHovered, new(.31f, .56f, .56f, 1)),
        (ImGuiCol.ScrollbarGrabActive, new(.42f, .71f, .67f, 1)),
        (ImGuiCol.PopupBg, new(.085f, .13f, .18f, .99f)),
        (ImGuiCol.Text, new(.94f, .96f, .98f, 1)),
        (ImGuiCol.TextDisabled, Muted),
        (ImGuiCol.Tab, new(.13f, .20f, .26f, 1)),
        (ImGuiCol.TabActive, Selected),
        (ImGuiCol.TabHovered, new(.18f, .46f, .46f, 1)),
        (ImGuiCol.Header, new(.13f, .22f, .28f, 1)),
        (ImGuiCol.HeaderHovered, new(.16f, .34f, .38f, 1)),
        (ImGuiCol.HeaderActive, Selected),
        (ImGuiCol.Separator, new(.26f, .35f, .40f, .85f)),
        (ImGuiCol.FrameBg, new(.13f, .18f, .24f, 1)),
        (ImGuiCol.FrameBgHovered, new(.17f, .28f, .34f, 1)),
        (ImGuiCol.FrameBgActive, new(.14f, .33f, .36f, 1)),
        (ImGuiCol.Button, new(.18f, .27f, .34f, 1)),
        (ImGuiCol.ButtonHovered, new(.20f, .40f, .43f, 1)),
        (ImGuiCol.ButtonActive, new(.11f, .33f, .35f, 1)),
        (ImGuiCol.CheckMark, Jade),
        (ImGuiCol.SliderGrab, new(.36f, .75f, .70f, 1)),
        (ImGuiCol.SliderGrabActive, Jade),
    ];

    internal static void PushTheme()
    {
        foreach (var (key, value) in Palette)
            ImGui.PushStyleColor(key, value);
        var em = ImGui.GetFontSize();
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, .26f * em);
        ImGui.PushStyleVar(ImGuiStyleVar.GrabRounding, .18f * em);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(.48f, .30f) * em);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(.46f, .36f) * em);
        ImGui.PushStyleVar(ImGuiStyleVar.IndentSpacing, .78f * em);
    }

    internal static void PopTheme()
    {
        ImGui.PopStyleVar(5);
        ImGui.PopStyleColor(Palette.Length);
    }

    // 各标题先保留自身所需的宽度，再平分余量。整行放不下时才切换到下拉框。
    internal static bool TrySizeNavigation(Span<float> cells, float width, float gap)
    {
        var remaining = width - (cells.Length - 1) * gap;
        foreach (var cell in cells) remaining -= cell;
        if (remaining < 0) return false;
        var extra = MathF.Floor(remaining / cells.Length);
        for (var i = 0; i < cells.Length; ++i) cells[i] += extra;
        return true;
    }

    internal static int Navigation(string id, string[] labels, int selected, bool secondary = false)
    {
        var style = ImGui.GetStyle();
        var em = ImGui.GetFontSize();
        var width = ImGui.GetContentRegionAvail().X;
        var gap = style.ItemSpacing.X;
        Span<float> cells = stackalloc float[labels.Length];
        for (var i = 0; i < labels.Length; ++i)
            cells[i] = MathF.Ceiling(ImGui.CalcTextSize(labels[i]).X + 2 * style.FramePadding.X);
        ImGui.PushID(id);
        try
        {
            if (!TrySizeNavigation(cells, width, gap))
            {
                ImGui.SetNextItemWidth(-1f);
                if (ImGui.BeginCombo("##choose", labels[selected]))
                {
                    try
                    {
                        for (var i = 0; i < labels.Length; ++i)
                            if (ImGui.Selectable(labels[i], selected == i))
                                selected = i;
                    }
                    finally { ImGui.EndCombo(); }
                }
                return selected;
            }

            for (var i = 0; i < labels.Length; ++i)
            {
                if (i != 0) ImGui.SameLine();
                var active = i == selected;
                var color = secondary ? Gold : Jade;
                ImGui.PushStyleColor(ImGuiCol.Button, active ? (secondary ? new Vector4(.30f, .25f, .19f, 1) : Selected)
                    : new Vector4(.115f, .175f, .23f, 1));
                ImGui.PushStyleColor(ImGuiCol.Text, active ? color : Muted);
                try
                {
                    if (ImGui.Button(labels[i], new Vector2(cells[i], secondary ? 1.60f * em : 1.85f * em))) selected = i;
                    var min = ImGui.GetItemRectMin();
                    var max = ImGui.GetItemRectMax();
                    var draw = ImGui.GetWindowDrawList();
                    if (active)
                        draw.AddRectFilled(new(min.X + .36f * em, max.Y - .11f * em),
                            new(max.X - .36f * em, max.Y), ImGui.GetColorU32(color));
                }
                finally { ImGui.PopStyleColor(2); }
            }
            return selected;
        }
        finally { ImGui.PopID(); }
    }

    internal static bool Header(string title, bool open)
    {
        ImGui.Spacing();
        var expanded = ImGui.CollapsingHeader(title,
            open ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);
        if (expanded)
        {
            var start = ImGui.GetItemRectMin();
            var end = new Vector2(start.X + .15f * ImGui.GetFontSize(), ImGui.GetItemRectMax().Y);
            ImGui.GetWindowDrawList().AddRectFilled(start, end, ImGui.GetColorU32(Jade));
            ImGui.Spacing();
        }
        return expanded;
    }

    internal static void SubLabel(string title)
    {
        ImGui.Spacing();
        var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        ImGui.TextColored(Gold, title);
        var start = ImGui.GetItemRectMax();
        start.X += ImGui.GetStyle().ItemSpacing.X;
        start.Y -= ImGui.GetTextLineHeight() * .5f;
        if (right > start.X)
            ImGui.GetWindowDrawList().AddLine(start, new Vector2(right, start.Y), ImGui.GetColorU32(ImGuiCol.Separator));
    }

    /// <summary>主副槽共用设计选择和重试。槽位的 ImGui ID 由外层标签页提供。</summary>
    internal static void DesignPicker(NpcController controller, Guid current, int slot = -1, string backup = "")
    {
        var manager = controller.SubNpcs;
        if (slot >= 0 && manager is null)
        {
            Wrapped(Warning, "副 NPC 服务尚未就绪。");
            return;
        }

        void Select(Guid id, string name)
        {
            if (slot < 0) controller.ApplyDesign(id, name, out _);
            else if (manager!.SelectDesign(slot, id, name)) controller.QueueSave();
        }

        var designs = controller.GetDesigns();
        var listed = designs.FirstOrDefault(item => item.Id == current).Name;
        var preview = current == Guid.Empty ? "不使用设计"
            : listed ?? $"未找到 · {DesignResult.Label(current, backup)}";
        if (ImGui.BeginCombo("外观设计", preview))
        {
            try
            {
                if (ImGui.Selectable("不使用设计##none", current == Guid.Empty))
                    Select(Guid.Empty, string.Empty);

                foreach (var (id, name) in designs)
                    if (ImGui.Selectable($"{name}##d{id}", id == current))
                        Select(id, name);
            }
            finally { ImGui.EndCombo(); }
        }

        ParameterHelp.Choice(nameof(Configuration.GlamourerDesignId), preview);
        if (ImGui.SmallButton("刷新设计列表"))
            controller.RefreshDesigns();

        var result = slot < 0 ? controller.LastDesign : manager!.LastDesign(slot);
        if (result is { Failed: true } && (slot < 0 ? controller.HasNpc : manager!.IsAlive(slot)))
        {
            BesideIfFits("重试换装");
            if (ImGui.SmallButton("重试换装"))
            {
                controller.RefreshDesigns();
                Select(result.Id, result.Name);
                result = slot < 0 ? controller.LastDesign : manager!.LastDesign(slot);
            }
        }

        if (result is not null)
            Wrapped(result.Failed ? Warning : result.State == DesignState.Applied ? Jade : Gold, result.Summary);
        if (designs.Count == 0)
            Note("未读到 Glamourer 设计，请检查设计目录后刷新。");
        ImGui.Spacing();
    }

    internal static bool DrawActionStatus(NpcAnimator? animator, bool present)
    {
        if (!present || animator is null)
        {
            Note("未召唤");
            return false;
        }
        if (animator.ExternalTakeover)
        {
            ImGui.TextWrapped(Tips.ActionLocked);
            return false;
        }

        if (animator.ManualSit)
        {
            Note("正在坐下休息，起身后可播放动作。");
            return false;
        }

        ImGui.TextWrapped(animator.IsBusy ? $"正在播放 {animator.CurrentAction}"
            : animator.IsWalking ? "正在走路" : "待机");
        return true;
    }

    internal static void Note(string text) => Wrapped(Muted, text);

    internal static void Wrapped(Vector4 color, string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.PushTextWrapPos(0);
        try { ImGui.TextUnformatted(text); }
        finally
        {
            ImGui.PopTextWrapPos();
            ImGui.PopStyleColor();
        }
    }

    // 只有右侧还能放下整个控件才同行。上一项可能在缩进后的任意位置。
    internal static void BesideIfFits(string label, bool checkBox = false, float extra = 0)
    {
        var style = ImGui.GetStyle();
        var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        var control = checkBox ? ImGui.GetFrameHeight() + style.ItemInnerSpacing.X : 2 * style.FramePadding.X;
        if (ImGui.GetItemRectMax().X + style.ItemSpacing.X + ImGui.CalcTextSize(label).X + control + extra <= right)
            ImGui.SameLine();
    }

    // 按整行容量选列数，四项时只用 4/2/1 列，避免最后一项单独悬在下一行。
    internal static int Columns(float width, float gap, float minimum, int preferred)
    {
        if (width >= preferred * minimum + (preferred - 1) * gap) return preferred;
        return width >= 2 * minimum + gap ? 2 : 1;
    }

    internal static (int Columns, Vector2 Size) Grid(string widest, int preferred)
    {
        var style = ImGui.GetStyle();
        var width = ImGui.GetContentRegionAvail().X;
        var gap = style.ItemSpacing.X;
        var minimum = ImGui.CalcTextSize(widest).X + 2 * style.FramePadding.X;
        var columns = Columns(width, gap, minimum, preferred);
        var cell = MathF.Floor((width - (columns - 1) * gap) / columns);
        return (columns, new Vector2(MathF.Max(1, cell), 0));
    }

    private static readonly (string Label, TryTopic Topic)[] Samples =
    [
        ("试说·天气##tryw", TryTopic.天气), ("试说·时段##tryp", TryTopic.时段),
        ("试说·战斗##tryc", TryTopic.战斗), ("试说·被选中##tryt", TryTopic.被选中),
        ("试说·关心##tryh", TryTopic.关心), ("试说·称赞##trypr", TryTopic.称赞),
    ];

    internal static TryTopic? DrawSamples(bool ready)
    {
        TryTopic? selected = null;
        ImGui.BeginDisabled(!ready);
        SubLabel("试说一句");
        var (columns, size) = Grid("试说·被选中", 3);
        for (var i = 0; i < Samples.Length; ++i)
        {
            if (i % columns != 0) ImGui.SameLine();
            if (ImGui.Button(Samples[i].Label, size))
                selected = Samples[i].Topic;
        }
        ImGui.EndDisabled();
        if (!ready) Hint("召唤这个 NPC 并等待显示后即可试说。");
        return selected;
    }

    internal static class Tips
    {
        internal const string Repeat = "按 NPC、性格和话题分别记住最近 3 句。台词较少时，优先说最久没说的那句。";
        internal const string AvoidNpcs = "移动时给同一高度附近的主、副 NPC 让路，尽量保持约 0.65 米间距。不会避让玩家，也不会推开待机中的 NPC。";
        internal const string AvoidPlayer = "移动时给你让路。关闭后可贴身跟随或穿过你，不影响墙体避障、越障跳跃和跟跳。";
        internal const string ObstacleJump = "寻路、绕行和等待重试连续计时，恢复直接跟随就清零。绕障满 3 秒或确认无路时尝试越障。MTR 路线不限长度，其他路线剩余超过 15 米时可提前尝试越障。先朝队形站位，不适合时再朝你。只跳 1.0～1.2 米的障碍（含两端）。腾空 0.8 秒，峰高 1.4 米，最远 3.6 米。连续 3 跳失败或持续绕障满 13 秒时尝试瞬移回出生点。没有安全出生点时原地停步。";
        internal const string MirrorJump = "启用跟随时，玩家起跳会带动这个 NPC。越障跳跃在「绕障」里单独设置。";
        internal const string Name = "留空时使用游戏默认名字。";
        internal const string PlayerTitle = "NPC 怎么称呼你。留空时叫你「主人」。";
        internal const string Respawn = "换区后自动重新召唤这个 NPC。";
        internal const string IdleDelay = "停下多久后摆出待机姿势。设为 0 就立即开始。";
        internal const string Interaction = "选中、注视、靠近或受伤时触发。选中回应独立冷却 5 秒，需重新选中。";
        internal const string Job = "切换到不同职业时说一次。";
        internal const string Weather = "使用游戏里的天气名称。关闭后只区分晴、雨、雪等类型。";
        internal const string SpecialWeather = "遇到妖雾、极光等特殊天气时也会说话。";
        internal const string Cooldown = "自动台词的间隔在最短和最长之间随机选。最长可设 1800 秒（30 分钟）。两项都设为 0 可取消间隔。";
        internal const string Close = "在这个距离内站定 3 秒后触发。";
        internal const string Gesture = "有配套动作时，按这个概率播放。";
        internal const string Emote = "先选中 NPC 再做表情动作。表情回应独立冷却 2 秒。";
        internal const string Follow = "沿你走过的路线跟随。原地转向时队形不变。";
        internal const string Behind = "负数在前，正数在后。";
        internal const string Side = "负数在左，正数在右。";
        internal const string CatchUp = "站定后可走近 NPC。拉开距离或横移离开时重新跟随，数值越小，跟得越快。右键歇息后，水平距离超过设定值才会起身。若坐下时已经超出，还需再走远一点。";
        internal const string Strength = "数值越大，越快回到跟随位置。";
        internal const string Speed = "调整追赶和定点移动的速度。跟上后与你同速。";
        internal const string Run = "NPC 会根据跟随距离调整走跑切换时机。";
        internal const string Teleport = "离移动目标太远时，瞬移到你附近。";
        internal const string Height = "高度差同时超过此值和跟随落差上限时才尝试瞬移。";
        internal const string Stuck = "设为 0 只关闭普通卡住瞬移。“家具退让受阻”连续满 3 秒会尝试传送到出生点，优先于次到位。退让成功即清零。“暂未找到出口”单独计时，满 5 秒尝试回到出生点，找到路线就清零。开启越障跳跃时，连续 3 跳失败或持续绕障满 13 秒也会尝试传送。没有安全出生点时原地站定，定期重试。";
        internal const string Avoid = "按实际碰撞面识别家具和庭具。可走上低台，跟随你登上有支撑的台面，遇到高柜等障碍时绕行。可选用 MTR 或 vnavmesh 找路。关闭后可能穿过墙体和家具。";
        internal const string Direct = "绕行时，隔多久检查一次能否走直线。";
        internal const string Retry = "找不到路时，隔多久重新找路。";
        internal const string Moving = "你移动时暂停小动作。勾选后，NPC 也要停下才会做动作。";
        internal const string Standing = "移动时看前方，停下后再按下面的设置看你。";
        internal const string Gaze = "关闭后，按下方的概率和时长看你。";
        internal const string Never = "勾选后，其他注视设置暂时失效。";
        internal const string TurnLimit = "超过这个角度时，NPC 需要转身才能继续看你。";
        internal const string TurnSpeed = "调整原地转身的踱步快慢，不改变身体转向速度。只有头眼转动时不迈步。";
        internal const string TurnChance = "超过转头角度时，按这个概率转身，否则移开视线。";
        internal const string Lips = "说话时可以同时做表情动作。";
        internal const string LipSpeed = "时间越短，嘴动得越快。";
        internal const string Voice = "设为 0 时沿用当前外观的嗓音。";
        internal const string VoiceLine = "设为 0 时不发声。可点「试听」选声音。";
        internal const string Preview = "召唤 NPC 后可试听。";
        internal const string Balloon = "关闭后不显示台词文字，配音和动作仍按各自设置触发。";
        internal const string BalloonTime = "数值越大，气泡停留越久。";
        internal const string ActionLocked = "当前无法播放动作。请在「演员控制与 Slappy」查看状态。";
        internal const string Inherited = "沿用主 NPC 设置。修改后单独保存。";
        internal const string InheritGroup = "本组沿用主 NPC 设置，之后可单独调整。";
        internal const string CopyGroup = "只复制一次，之后可单独调整。";
    }

    internal static void Hint(string text)
    {
        if (ImGui.IsItemHovered()) ParameterHelp.Detail(text);
    }

    /// <returns>点击的性格编号。选中项仍可再次点击，保留主 NPC 的开场白行为。</returns>
    internal static int PersonaPicker(int current, ref int lastPersona)
    {
        SubLabel($"性格 · {NpcPersonas.Label(current)}");
        Hint("切换栏目可以浏览性格。点选下方性格后生效，外观保持不变。");
        if (!ImGui.BeginTabBar("##personaGroups")) return -1;
        var picked = -1;
        try
        {
            // 只在首次显示或指令、复制等改变配置时定位。平时浏览另一栏不触发切换和开场白。
            for (var start = 0; start < NpcPersonas.Names.Length; start += NpcPersonas.PerGroup)
            {
                var selected = current >= start && current < start + NpcPersonas.PerGroup;
                var flags = selected && lastPersona != current ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
                if (!ImGui.BeginTabItem(start == 0 ? "女性" : "男性", flags)) continue;
                try { picked = PersonaButtons(current, start); }
                finally { ImGui.EndTabItem(); }
            }
            lastPersona = current;
        }
        finally { ImGui.EndTabBar(); }
        return picked;
    }

    private static int PersonaButtons(int current, int start)
    {
        var (columns, size) = Grid("安静", NpcPersonas.PerGroup);
        var picked = -1;
        for (var offset = 0; offset < NpcPersonas.PerGroup; ++offset)
        {
            var i = start + offset;
            if (offset % columns != 0) ImGui.SameLine();
            bool selected = current == i;
            if (selected) ImGui.PushStyleColor(ImGuiCol.Button, Selected);
            try
            {
                if (ImGui.Button(NpcPersonas.Names[i], size))
                    picked = i;
                if (ParameterHelp.Hovered) ParameterHelp.Choice(nameof(Configuration.Persona), NpcPersonas.Label(current));
                if (selected)
                {
                    var min = ImGui.GetItemRectMin();
                    var max = ImGui.GetItemRectMax();
                    var inset = ImGui.GetStyle().FramePadding.X;
                    var y = max.Y - MathF.Max(1, ImGui.GetFontSize() * .11f);
                    ImGui.GetWindowDrawList().AddRectFilled(new Vector2(min.X + inset, y),
                        new Vector2(max.X - inset, max.Y), ImGui.GetColorU32(Jade));
                }
            }
            finally { if (selected) ImGui.PopStyleColor(); }
        }
        return picked;
    }

    internal enum CardAction { None, Edit, Toggle }

    // 名字与状态共享左栏。总览额外提供进入该槽设置的快捷入口。
    internal static CardAction StatusCard(string name, string status, bool present, bool ready, bool warning,
        bool overview, bool enabled)
    {
        var em = ImGui.GetFontSize();
        var origin = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var accent = warning ? Warning : present ? Jade : Gold;
        var inset = .62f * em;
        var iconWidth = width >= (overview ? 22 : 18) * em ? 2.35f * em : 0;
        var buttonWidth = (overview ? 3.8f : 4.8f) * em;
        var actionsWidth = overview ? 2 * buttonWidth + ImGui.GetStyle().ItemSpacing.X : buttonWidth;
        var textWidth = MathF.Max(em, width - iconWidth - actionsWidth - inset * 3);
        var nameHeight = ImGui.CalcTextSize(name, false, textWidth).Y;
        var statusHeight = ImGui.CalcTextSize(status, false, textWidth).Y;
        var height = nameHeight + statusHeight + ImGui.GetStyle().ItemSpacing.Y + 2 * inset;
        var buttonHeight = MathF.Min(height - inset, 2 * em);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(origin, origin + new Vector2(width, height),
            ImGui.GetColorU32(new Vector4(.105f, .17f, .225f, 1)), .4f * em);

        if (iconWidth > 0)
        {
            var center = origin + new Vector2(inset + .87f * em, height * .5f);
            var x = new Vector2(.72f * em, 0);
            var y = new Vector2(0, 1.02f * em);
            var color = ImGui.GetColorU32(accent);
            draw.AddQuad(center - y, center + x, center + y, center - x, color, .085f * em);
            draw.AddQuadFilled(center - y * .60f, center + x * .44f, center + y * .60f, center - x * .44f, color);
        }

        ImGui.BeginGroup();
        try
        {
            ImGui.Dummy(new Vector2(width, height));
            ImGui.SetCursorScreenPos(origin + new Vector2(inset + iconWidth, inset));
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + textWidth);
            try
            {
                ImGui.TextUnformatted(name);
                ImGui.SetCursorScreenPos(origin + new Vector2(inset + iconWidth, inset + nameHeight + ImGui.GetStyle().ItemSpacing.Y));
                ImGui.TextColored(accent, status);
            }
            finally { ImGui.PopTextWrapPos(); }

            var anchor = origin + new Vector2(width - inset - actionsWidth, (height - buttonHeight) / 2);
            var size = new Vector2(buttonWidth, buttonHeight);
            ImGui.SetCursorScreenPos(anchor);
            if (overview)
            {
                if (ImGui.Button("设置", size)) return CardAction.Edit;
                ImGui.SetCursorScreenPos(anchor + new Vector2(actionsWidth - buttonWidth, 0));
            }
            ImGui.PushStyleColor(ImGuiCol.Button, present ? new Vector4(.38f, .27f, .26f, 1) : Selected);
            ImGui.BeginDisabled(!ready);
            try
            {
                var label = present ? "送走" : enabled ? "召唤" : "启用";
                return ImGui.Button(label + "###summon", size) ? CardAction.Toggle : CardAction.None;
            }
            finally
            {
                ImGui.EndDisabled();
                ImGui.PopStyleColor();
            }
        }
        finally { ImGui.EndGroup(); }
    }
}
