using Dalamud.Plugin.Services;

namespace SmartNpc.Core;

/// <summary>插件操作反馈。槽号 0 代表主 NPC，1～5 对应面板上的副 NPC。</summary>
internal static class NpcFeedback
{
    internal static string Status(bool present, float respawnSeconds, bool loading, NpcMotion? motion)
    {
        if (!present)
            return respawnSeconds > 0 ? $"{MathF.Ceiling(respawnSeconds):0} 秒后重新召唤" : "未召唤";
        if (loading) return "正在加载模型…";
        if (motion?.ExternallyMoved == true) return "外部接管中";
        if (motion?.Actor.Selected == true) return "已固定站位";
        if (motion?.WaitingHere == true) return "原地等待中";
        return motion?.CollisionFailed == true ? "无法检测地面或障碍，已暂停移动" : "在场";
    }

    internal static void Print(IChatGui? chat, int slot, string text, bool error = false)
    {
        if (chat is null) return;
        var who = slot == 0 ? "主 NPC" : $"副 NPC {slot}";
        var message = $"[SmartNpc] {who} {text}";
        if (error) chat.PrintError(message);
        else chat.Print(message);
    }

    internal static void CreationFailed(IChatGui? chat, int slot, string reason)
        => Print(chat, slot, $"创建失败：{reason}", error: true);

    internal static void DisplayFailed(IChatGui? chat, string reason)
        => chat?.PrintError($"[SmartNpc] 错误：{reason}。可在面板里试「抄玩家外观」或「重置为裸装」再点一次。");
}
