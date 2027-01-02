using System.Numerics;
using Dalamud.Bindings.ImGui;
using static SmartNpc.UI.NpcUi;

namespace SmartNpc.UI;

public sealed unsafe partial class ConfigWindow
{
    private const string PreviewId = "##settingsUndo";
    private readonly SettingsUndo _undo = new();
    private SettingsUndo.Entry? _preview;
    private string? _editLabel;
    private static ulong ProfileId => Plugin.ClientState.IsLoggedIn ? Plugin.PlayerState.ContentId : 0;

    private void DrawUndoButton(SettingsUndo.Entry entry, float room)
    {
        var title = $"撤销 · {entry.Title}";
        var label = title;
        var width = room - 2 * ImGui.GetStyle().FramePadding.X;
        if (ImGui.CalcTextSize(label).X > width) label = $"撤销 · {entry.Target}";
        if (ImGui.CalcTextSize(label).X > width) label = "撤销";
        if (ImGui.Button($"{label}###undoLastEdit"))
        {
            _preview = entry;
            ImGui.OpenPopup(PreviewId);
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{title}\n点击查看将恢复的设置。\n{VersionLabel}");
    }

    private bool ConfirmUndo(SettingsUndo.Entry entry, ulong profile)
    {
        if (!_undo.Restore(_config, profile, entry)) return false;
        _controller.ApplyUndo(_config, entry.Changes.Any(c =>
            c.Slot == 0 && c.Field.Name == nameof(Configuration.GlamourerDesignId)));
        return true;
    }

    private void DrawUndoPreview()
    {
        if (_preview is not { } entry) return;
        if (!ImGui.IsPopupOpen(PreviewId))
        {
            _preview = null;
            return;
        }

        var window = ImGui.GetWindowSize();
        var size = Vector2.Min(window * 0.94f, ImGui.GetFontSize() * new Vector2(32, 24));
        ImGui.SetNextWindowPos(ImGui.GetWindowPos() + (window - size) / 2);
        ImGui.SetNextWindowSize(size);
        if (!ImGui.BeginPopup(PreviewId, ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove)) return;
        try
        {
            Wrapped(Gold, $"撤销预览 · {entry.Title}");
            if (!_undo.CanRestore(_config, ProfileId, entry))
            {
                Wrapped(Warning, "档案、槽位或设置已变化，已停止撤销。没有改写任何设置。");
                if (ImGui.Button("关闭"))
                {
                    if (ReferenceEquals(entry, _undo.Last)) _undo.Clear();
                    ImGui.CloseCurrentPopup();
                }
                return;
            }

            Note($"当前值 → 撤销后  ·  {entry.Changes.Count} 项");
            var height = MathF.Max(ImGui.GetFrameHeight(),
                ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing());
            var show = ImGui.BeginChild("##undoList", new Vector2(0, height), true, ImGuiWindowFlags.None);
            try
            {
                if (show)
                {
                    if (ImGui.IsWindowAppearing()) ImGui.SetScrollY(0);
                    foreach (var change in entry.Changes)
                        Wrapped(Jade, UndoLabels.Describe(change));
                    Note("只恢复本次设置。召唤、送走和外部插件操作不会撤回。");
                }
            }
            finally { ImGui.EndChild(); }

            if (ImGui.Button("取消")) ImGui.CloseCurrentPopup();
            BesideIfFits("确认撤销");
            if (ImGui.Button("确认撤销") && ConfirmUndo(entry, ProfileId))
                ImGui.CloseCurrentPopup();
        }
        finally { ImGui.EndPopup(); }
    }
}
