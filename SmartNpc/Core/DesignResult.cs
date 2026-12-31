using Dalamud.Plugin.Services;

namespace SmartNpc.Core;

internal enum DesignCopy { None, Settings, Appearance }
internal enum DesignState { Cleared, Selected, Rebuilding, Applied, Failed }

/// <summary>一个槽位最近一次换装的结果。失败时保留本次请求，允许重试尚未写入配置的设计。</summary>
internal sealed record DesignResult(Guid Id, string Name, DesignState State, string Detail)
{
    internal DesignCopy Copy { get; init; }
    internal bool Announce { get; init; } = true;
    internal bool Failed => State == DesignState.Failed;
    private string CopyNotice => Copy switch
    {
        DesignCopy.Settings => "已复制主 NPC 设置。",
        DesignCopy.Appearance => "已复制主 NPC 的外观设置。",
        _ => string.Empty,
    };
    internal string Summary => CopyNotice + Detail;

    internal static string Label(Guid id, string? name)
        => string.IsNullOrWhiteSpace(name) ? $"设计 {id.ToString("N")[..8]}" : name.Trim();

    internal static DesignResult Apply(Guid id, string name, bool alive, GlamourerBridge? bridge, NpcAppearance? target)
    {
        if (id == Guid.Empty)
            return new(id, string.Empty, DesignState.Cleared, "未选设计，下次召唤时使用玩家外观。");

        string LabelNow() => Label(id, name);
        DesignResult Fail(string reason) => new(id, name, DesignState.Failed, $"「{LabelNow()}」未能应用。{reason}");
        if (!alive)
            return new(id, name, DesignState.Selected, $"已预选「{LabelNow()}」，召唤时尝试应用。");
        if (bridge is null)
            return Fail("Glamourer 桥接不可用。");

        var design = bridge.ResolveDesign(id);
        if (design is null)
            return Fail(bridge.LastError);

        // 列表有缓存，以本次实际读取到的设计名为准。
        if (design.Name.Length > 0) name = design.Name;
        if (target is null || !target.ApplyDesign(design))
            return Fail("角色或外观数据不可用。");

        return target.Rebuilding
            ? new(id, name, DesignState.Rebuilding, $"正在应用「{LabelNow()}」…")
            : new(id, name, DesignState.Applied, AppliedText(id, name));
    }

    private static string AppliedText(Guid id, string name) => $"已应用「{Label(id, name)}」。";

    // 即时应用和异步重建共用同一规则。换装成功只更新面板，复制操作保留一条确认。
    internal void Report(IChatGui? chat, int slot)
    {
        if (!Announce || State == DesignState.Rebuilding || chat is null)
            return;
        if (Failed)
            NpcFeedback.Print(chat, slot, Summary, error: true);
        else if (Copy != DesignCopy.None)
            NpcFeedback.Print(chat, slot, CopyNotice);
    }

    internal DesignResult Complete(bool visibleHuman, IChatGui? chat, int slot)
    {
        if (State != DesignState.Rebuilding) return this;

        var result = visibleHuman
            ? this with { State = DesignState.Applied, Detail = AppliedText(Id, Name) }
            : this with { State = DesignState.Failed, Detail = $"「{Label(Id, Name)}」重建超时，未确认外观。" };
        result.Report(chat, slot);
        return result;
    }
}
