using Dalamud.Bindings.ImGui;

namespace SmartNpc.UI;

/// <summary>主、副槽共用数值行。恢复按钮和手动编辑走同一条写入、即时应用与保存路径。</summary>
internal sealed class SettingFields(Configuration config, int slot)
{
    private const string ResetLabel = "恢复本组默认";
    private static readonly Configuration Factory = CreateDefaults();
    private SubNpcSetting? Sub => slot == 0 ? null : config.SubNpcs[slot - 1];
    internal bool Advanced => config.ShowAdvancedSettings || Query.Length != 0;
    internal string Query { get; set; } = "";
    internal bool Locate { get; set; }
    internal Action<string>? DescribeEdit { get; set; }

    private static bool IsTemporary(string key) => key is "" or "ActorX" or "ActorY" or "ActorZ" or "ActorTurn";

    private static Configuration CreateDefaults()
    {
        var defaults = new Configuration();
        defaults.Sanitize(); // 各副槽的初始站位在补齐槽位时确定。
        return defaults;
    }

    // 只在悬停或点击时读取。可空属性使用出厂主槽数值，避免把本次调整变成整组继承。
    internal object DefaultValue(string key)
    {
        if (IsTemporary(key)) return 0f; // 临时固定站位的单个轴
        if (key == nameof(Configuration.RoamIntervalMin)) return CustomRoam.Min;
        if (key == nameof(Configuration.RoamIntervalMax)) return CustomRoam.Max;
        if (slot > 0 && typeof(SubNpcSetting).GetProperty(key)?.GetValue(Factory.SubNpcs[slot - 1]) is { } own)
            return own;
        return typeof(Configuration).GetProperty(key)!.GetValue(Factory)!;
    }

    internal static readonly (int Min, int Max) CustomRoam = (20, 40);

    // 范围的另一端由原面板/配置校验联动调整。重置时禁止连带改动它，包括继承步行距离的副槽。
    internal bool Fits(string key, float value, float min, float max)
    {
        if (value < min || value > max) return false;
        var s = Sub;
        return key switch
        {
            nameof(Configuration.LineCooldownSeconds) => value <= (s?.LineCooldownMaxSeconds ?? config.LineCooldownMaxSeconds),
            nameof(Configuration.IdleGestureMin) => value + 1 <= (s?.IdleGestureMax ?? config.IdleGestureMax),
            nameof(Configuration.GazeLookMin) => value <= (s?.GazeLookMax ?? config.GazeLookMax),
            nameof(Configuration.GazeAwayMin) => value <= (s?.GazeAwayMax ?? config.GazeAwayMax),
            nameof(Configuration.RoamRange) => value >= (s == null ? config.RoamMin : s.RoamMin ?? 0.5f) + 0.5f,
            nameof(Configuration.RunDistance) => value >= (s?.ArriveDistance ?? config.ArriveDistance)
                && (s != null || value + 1 <= config.StrayDistance),
            nameof(Configuration.WalkDistance) => s != null || config.SubNpcs.All(n =>
                n.WalkDistance != null || n.RunDistance == null || n.RunDistance >= value + 0.8f),
            nameof(Configuration.SocialMinSeconds) => value <= config.SocialMaxSeconds,
            nameof(Configuration.SocialMaxSeconds) => value >= config.SocialMinSeconds,
            nameof(Configuration.RoamIntervalMin) => value <= (s?.RoamIntervalMax ?? config.RoamIntervalMax),
            nameof(Configuration.RoamIntervalMax) => value >= (s?.RoamIntervalMin ?? config.RoamIntervalMin),
            _ => true,
        };
    }

    private bool Match(string title)
    {
        if (Query.Length == 0 || !SettingsSearch.Matches(title, Query)) return false;
        if (Locate)
        {
            ImGui.SetScrollFromPosY(ImGui.GetCursorPosY(), 0.2f);
            Locate = false;
        }
        return true;
    }

    // 依赖开关关闭时仍能定位到匹配的参数，不代替用户打开开关。
    internal void ExplainHidden(string titles, string how)
    {
        if (Query.Length == 0 || !Match(titles)) return;
        NpcUi.Wrapped(NpcUi.Gold, $"{titles} · {how}");
    }

    internal bool Checkbox(string key, string label, ref bool value)
    {
        var hit = Match(label);
        if (hit) ImGui.PushStyleColor(ImGuiCol.Text, NpcUi.Gold);
        try
        {
            var changed = ImGui.Checkbox(label, ref value);
            ParameterHelp.Choice(key, value ? "开启" : "关闭");
            return changed;
        }
        finally { if (hit) ImGui.PopStyleColor(); }
    }

    private bool Prepare<T>(string key, string label, ref T value, float min, float max, bool stepper = false)
        where T : struct, IConvertible
    {
        int id = label.IndexOf("##", StringComparison.Ordinal);
        var title = id < 0 ? label : label[..id];
        var style = ImGui.GetStyle();
        var width = ImGui.GetContentRegionAvail().X;
        var button = ImGui.CalcTextSize(ResetLabel).X + 2 * style.FramePadding.X;
        var titleWidth = ImGui.CalcTextSize(title).X;
        var remaining = width - button - titleWidth - 2 * style.ItemSpacing.X;
        var inline = remaining >= 6 * ImGui.GetFontSize() + (stepper ? 2 * ImGui.GetFrameHeightWithSpacing() : 0);
        var x = ImGui.GetCursorPosX();
        var hit = Match(title);
        ImGui.AlignTextToFramePadding();
        if (hit) ImGui.TextColored(NpcUi.Gold, title);
        else ImGui.TextUnformatted(title);
        if (ParameterHelp.Hovered) ParameterHelp.Number(key, Convert.ToSingle(value), min, max);
        if (inline) ImGui.SameLine();
        else if (remaining >= 0) ImGui.SameLine(x + width - button);
        bool clicked = ImGui.SmallButton($"{ResetLabel}##reset{label}");
        var reset = false;
        if (clicked || ImGui.IsItemHovered())
        {
            var target = (T)DefaultValue(key);
            bool allowed = Fits(key, Convert.ToSingle(target), min, max);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(allowed ? $"仅恢复「{title}」为 {target}，其他项目不变。"
                    : $"「{title}」默认值 {target} 与当前范围冲突。请先调整关联的上下限。");
            if (clicked && allowed && !target.Equals(value))
            {
                value = target;
                reset = true;
                if (!IsTemporary(key)) DescribeEdit?.Invoke($"恢复{title}默认值");
            }
        }
        // 数值控件最后绘制。原来的悬停提示及「试听」等同行按钮仍以数值控件为准。
        if (inline) ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        return reset;
    }

    // 输入 3601 时，不能在输入第四位之前把 3、36、360 依次写回配置。
    // 每个槽位独立暂存，失焦或回车时一次提交。拖动滑块仍实时应用。
    private sealed record Draft(string Label, int Frame, object Original, object Value, bool Parsed);
    private Draft? _draft;

    private T Start<T>(string label, ref T value, bool reset = false) where T : struct
    {
        var original = value;
        if (_draft is { } draft && draft.Label == label)
        {
            if (!reset && draft.Frame == ImGui.GetFrameCount() - 1 && draft.Original.Equals(value))
                value = (T)draft.Value;
            else _draft = null;
        }
        return original;
    }

    private bool Complete<T>(string key, string label, ref T value, T original, float min, float max,
        bool changed, bool reset, bool input = false, bool parsed = true) where T : struct, IConvertible
    {
        bool active = ImGui.IsItemActive();
        bool typing = active && (input || ImGuiP.TempInputIsActive(ImGuiP.GetActiveID()));
        bool pending = _draft?.Label == label;
        if (pending)
        {
            if (!changed) parsed = _draft!.Parsed;
            _draft = null;
            changed = typing || (ImGui.IsItemDeactivated() && !ImGui.IsKeyPressed(ImGuiKey.Escape));
            if (!changed) value = original;
        }
        string? warning = null;
        if (changed && !reset)
        {
            var number = Convert.ToSingle(value);
            var valid = parsed && float.IsFinite(number) && number >= min && number <= max;
            if (!valid)
                warning = parsed ? $"输入 {number:0.###} 超出范围，已保留原值。" : "请输入整数，已保留原值。";
            if (typing)
            {
                _draft = new(label, ImGui.GetFrameCount(), original, value, parsed);
                if (valid) warning = $"正在输入 {number:0.###}，回车或移开焦点后生效。";
            }
            if (typing || !valid)
            {
                value = original;
                changed = false;
            }
        }
        if (ParameterHelp.Hovered || active || warning != null)
            ParameterHelp.Number(key, Convert.ToSingle(value), min, max, warning);
        return reset || (changed && !value.Equals(original));
    }

    internal bool SliderFloat(string key, string label, ref float value, float min, float max, string format)
    {
        var reset = Prepare(key, label, ref value, min, max);
        var original = Start(label, ref value, reset);
        var changed = ImGui.SliderFloat("##" + label, ref value, min, max, format);
        return Complete(key, label, ref value, original, min, max, changed, reset);
    }

    internal bool SliderInt(string key, string label, ref int value, int min, int max, string format = "%d")
    {
        var reset = Prepare(key, label, ref value, min, max);
        var original = Start(label, ref value, reset);
        var changed = ImGui.SliderInt("##" + label, ref value, min, max, format);
        return Complete(key, label, ref value, original, min, max, changed, reset);
    }

    internal bool InputFloat(string key, string label, ref float value, float step, float fast, string format)
    {
        var reset = Prepare(key, label, ref value, 1, 3600, true);
        var original = Start(label, ref value, reset);
        var changed = ImGui.InputFloat("##" + label, ref value, step, fast, format);
        return Complete(key, label, ref value, original, 1, 3600, changed, reset, input: true);
    }

    internal bool InputInt(string key, string label, ref int value, int min, int max, int step = 1, int fast = 100)
    {
        var reset = Prepare(key, label, ref value, min, max, true);
        var original = Start(label, ref value, reset);
        var changed = ImGui.InputInt("##" + label, ref value, step, fast);
        return Complete(key, label, ref value, original, min, max, changed, reset, input: true);
    }

    // 主槽保留滑块以外的自定义语音编号输入。
    internal bool InputId(string key, string label, ref int value, int max)
    {
        var original = Start(label, ref value);
        var text = value.ToString();
        var changed = ImGui.InputText(label, ref text, 12);
        bool parsed = !changed || int.TryParse(text, out value);
        return Complete(key, label, ref value, original, 0, max, changed, false, input: true, parsed: parsed);
    }
}
