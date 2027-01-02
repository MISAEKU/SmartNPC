using System.Numerics;
using Dalamud.Bindings.ImGui;
using static SmartNpc.UI.NpcUi;
using Panel = SmartNpc.UI.SettingsSearch.Panel;

namespace SmartNpc.UI;

public sealed unsafe partial class ConfigWindow
{
    private string _searchText = "", _query = "";
    private SettingsSearch.Group[] _matches = [];
    private int _matchIndex, _searchedSlot = -1;
    private bool _locate;

    private SettingsSearch.Group? CurrentMatch => _matches.Length == 0 ? null : _matches[_matchIndex];

    private void FilterSettings(string input)
    {
        var query = input.Trim();
        if (query == _query && _searchedSlot == _slot) return;
        var previous = query == _query ? CurrentMatch : null;
        _query = query;
        _searchedSlot = _slot;
        _matches = SettingsSearch.Find(query, _slot != 0);
        _matchIndex = previous == null ? 0 : Math.Max(0, Array.IndexOf(_matches, previous));
        _locate = true;
    }

    private bool DrawSearchBar()
    {
        var clear = ImGui.CalcTextSize("清空").X + 2 * ImGui.GetStyle().FramePadding.X;
        ImGui.SetNextItemWidth(-clear - ImGui.GetStyle().ItemSpacing.X);
        ImGui.InputTextWithHint("##searchSettings", "搜索设置分组，例如 冷却、贴近、转身", ref _searchText, 96);
        ImGui.SameLine();
        if (ImGui.Button("清空##search")) _searchText = "";
        FilterSettings(_searchText);
        if (_query.Length == 0) return false;

        DrawSlotPicker();
        FilterSettings(_searchText);
        if (_matches.Length == 0) return true;
        ImGui.SetNextItemWidth(-1);
        var preview = $"{_matchIndex + 1} / {_matches.Length}  {CurrentMatch!.Title}";
        if (ImGui.BeginCombo("##matchedGroups", preview))
        {
            try
            {
                for (int i = 0; i < _matches.Length; i++)
                {
                    if (ImGui.Selectable(_matches[i].Title, i == _matchIndex))
                    {
                        _matchIndex = i;
                        _locate = true;
                    }
                    if (i == _matchIndex) ImGui.SetItemDefaultFocus();
                }
            }
            finally { ImGui.EndCombo(); }
        }
        return true;
    }

    // 直接复用原分组的编辑控件。搜索只改变临时视图，不覆盖高级开关和原来的分类。
    private void DrawSearchResult()
    {
        if (CurrentMatch is not { } group)
        {
            Note("未找到匹配的设置。可换个关键词、切换角色或清空搜索。");
            return;
        }
        if (_locate) ImGui.SetScrollY(0);
        var panel = SelectedSubPanel;
        var fields = group.Page == Panel.Actor && panel != null ? panel.Fields : Fields;
        fields.Query = _query;
        fields.Locate = _locate;
        _locate = false;
        try
        {
            Wrapped(Gold, group.Title);
            if (group.Page is Panel.Actor or Panel.Diagnostics && !_config.ShowAdvancedSettings)
                Note("搜索期间临时显示本组的高级参数。");
            switch (group.Page)
            {
                case Panel.Actor:
                    if (panel == null) DrawMainSection(group.Section!.Value);
                    else
                    {
                        if (group.Section == ActorSection.Identity) panel.DrawSlotSwitch();
                        panel.DrawSection(group.Section!.Value);
                    }
                    break;
                case Panel.Copy: panel?.DrawCopySettings(expanded: true); break;
                case Panel.Team: DrawTeam(); break;
                case Panel.Social: DrawSocialHeader(navigation: false); break;
                case Panel.Members: DrawSocial(0); break;
                case Panel.Preview: DrawSocial(1); break;
                case Panel.Triggers: DrawSocialTriggers(); break;
                case Panel.Display: DrawDisplayOption(); break;
                case Panel.Startup: DrawStartup(); break;
                case Panel.Target: DrawTargetOptions(); break;
                case Panel.Mood: DrawMoodSettings(); break;
                case Panel.Clock: DrawTimeSource(); break;
                case Panel.Export: DrawPresetExport(); break;
                case Panel.Diagnostics: DrawAdvancedBlock(); break;
            }
        }
        finally
        {
            fields.Query = "";
            fields.Locate = false;
        }
    }

    private string EditArea(bool searching)
    {
        if (!searching) return _page == Page.Character ? "主 NPC" : Pages[(int)_page];
        return CurrentMatch?.Page switch
        {
            Panel.Actor => "主 NPC",
            Panel.Social or Panel.Members or Panel.Triggers => "伙伴社交",
            Panel.Mood => MoodTitle,
            _ => "全局设置",
        };
    }
}
