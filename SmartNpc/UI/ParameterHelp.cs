using Dalamud.Bindings.ImGui;

namespace SmartNpc.UI;

/// <summary>只在鼠标指向或正在编辑时生成文案。原面板的补充说明合并到同一个提示框。</summary>
internal static class ParameterHelp
{
    private static string? _hover, _detail, _editing;

    internal static void BeginFrame() => _hover = _detail = _editing = null;

    internal static void Detail(string text)
    {
        if (_hover == null) ImGui.SetTooltip(text);
        else if (!_hover.Contains(text, StringComparison.Ordinal)) _detail = text;
    }

    internal static void Draw()
    {
        if ((_hover ?? _editing) is not { } text) return;
        ImGui.BeginTooltip();
        try
        {
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 26);
            try
            {
                ImGui.TextUnformatted(text);
                if (_detail != null) ImGui.TextUnformatted(_detail);
            }
            finally { ImGui.PopTextWrapPos(); }
        }
        finally { ImGui.EndTooltip(); }
    }

    internal static bool Hovered => ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);

    internal static void Choice(string key, string current)
    {
        if (!Hovered) return;
        var spec = ParameterMetadata.All[key];
        var choice = spec.Preference!;
        var status = choice == "按需" ? "按需选择" : choice == current ? "符合建议" : "与建议不同";
        var suggestion = choice == "按需" ? "" : $"建议 {choice}  ·  ";
        _hover = $"{spec.Meaning}\n{Kind(spec)} · {spec.Unit}  ·  {suggestion}当前 {current}（{status}）";
        _detail = null;
    }

    private static string Kind(ParameterMetadata spec) => spec.Advanced ? "高级" : "常用";
    private static string Range(float low, float high) =>
        low == high ? $"{low:0.###}" : $"{low:0.###}～{high:0.###}";

    internal static string Describe(string key, float value, float min, float max)
    {
        var spec = ParameterMetadata.All[key];
        var low = MathF.Max(spec.Low, min);
        var high = MathF.Min(spec.High, max);
        var common = low <= high;
        var recommended = common ? Range(low, high) : Range(spec.Low, spec.High);
        var status = !float.IsFinite(value) || value < min || value > max ? "超出本控件范围"
            : value < spec.Low ? "低于推荐" : value > spec.High ? "高于推荐" : "在推荐范围内";
        var hint = common ? "" : "\n当前上下限与推荐范围不重叠，可先调整关联项。";
        return $"{spec.Meaning}\n{Kind(spec)} · 单位 {spec.Unit}  ·  推荐 {recommended}\n当前 {value:0.###}（{status}）  ·  可输入 {Range(min, max)}{hint}";
    }

    internal static void Number(string key, float value, float min, float max, string? warning = null)
    {
        var hover = Hovered;
        if (!hover && !ImGui.IsItemActive() && warning == null) return;
        var text = Describe(key, value, min, max);
        if (warning != null) text = warning + "\n" + text;
        if (hover) { _hover = text; _detail = null; }
        else _editing = text;
    }
}
