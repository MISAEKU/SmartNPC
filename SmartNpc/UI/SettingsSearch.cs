namespace SmartNpc.UI;

internal static class SettingsSearch
{
    internal enum Panel { Actor, Copy, Team, Social, Members, Preview, Triggers, Display, Startup, Target, Clock, Mood, Export, Diagnostics }
    internal sealed record Group(Panel Page, string Title, string Keywords, ActorSection? Section = null,
        string MainOnly = "", string SubOnly = "");

    // 搜索范围限于面板文案。不要用角色名、玩家档案或外部设计内容建索引。
    private static readonly Group[] Groups =
    [
        new(Panel.Actor, "交流 · 台词与回应",
            "自动闲聊 台词防重复 天气台词 时段台词 战斗台词 互动台词 换职业台词 使用游戏天气名称 副本特殊天气台词 台词最短间隔 台词最长间隔 冷却 贴近触发距离 说话时做动作的概率 回应表情动作 试读",
            ActorSection.Dialogue, "动作最短间隔", "复制主 NPC 的台词设置"),
        new(Panel.Actor, "动作 · 口型与转身动画", "说话时动嘴 口型间隔 转身动作速度", ActorSection.Animation),
        new(Panel.Actor, "档案 · 身份与性格", "显示名字 姓名 玩家称谓 女性 男性", ActorSection.Identity, "", "启用槽位"),
        new(Panel.Actor, "档案 · 外观与召唤", "外观设计 Glamourer 刷新设计列表 重试换装 换区后自动召唤",
            ActorSection.Appearance, "抄玩家外观 默认外观 重置为裸装 召唤位置·前后 召唤位置·左右", "复制主 NPC 的外观设计"),
        new(Panel.Copy, "档案 · 复制主 NPC 设置", "整槽复制 确认复制到当前副槽"),
        new(Panel.Actor, "移动 · 站位、跟随与瞬移",
            "启用跟随 跟随玩家一起跳跃 队形 预设 身后距离 侧向站位 跟随落差上限 跟随偏移半径 重新跟随距离 跟随强度 速度倍率 到位距离 垂直到位距离 次到位距离 开始跑步距离 转回步行距离 瞬移距离 瞬移高度差 卡住后瞬移",
            ActorSection.Follow, "", "沿用主 NPC 跟跳"),
        new(Panel.Actor, "移动 · 避让与绕障", "NPC 互相避让 玩家避让 墙体避障 允许越障跳跃 检查直线路径 寻路重试间隔 绕障冷却", ActorSection.Avoidance),
        new(Panel.Actor, "待机 · 待机姿势", "待机动作 随机切换姿势 待机前等待 随机切换间隔", ActorSection.Pose, "", "复制主 NPC 的待机姿势"),
        new(Panel.Actor, "待机 · 游荡、视线与挂机",
            "待机小动作 游荡范围 自定义游荡间隔时间 游荡最短间隔（秒） 游荡最长间隔（秒） 小动作最短间隔 小动作最长间隔 移动时不做动作 头部视线 站定时转头注视 始终注视玩家 始终不注视玩家 注视概率 最短注视时间 最长注视时间 最短移开时间 最长移开时间 最大转头角度 超出角度时转身概率 对战斗 / 生产有反应 挂机时坐下 挂机等待（秒） 目标交互 允许鼠标或 Tab 选中",
            ActorSection.Idle, "立刻选中", "间隔沿用主 NPC"),
        new(Panel.Actor, "交流 · 语音与气泡", "角色语音 说话时发声 嗓音 声音编号 自定义编号 试听 头顶气泡 说话时显示气泡 停留时长 气泡时长", ActorSection.Voice, "", "沿用主 NPC 语音 气泡"),
        new(Panel.Actor, "动作 · 播放动作", "表情 搜索动作 停止动作", ActorSection.Actions),
        new(Panel.Actor, "动作 · 演员控制与 Slappy", "允许外部接管 加入 Slappy 的 DPS 演员列表 固定站位 解除固定 左右 高低 前后 转身 站位归零 注视玩家 保持动作", ActorSection.ActorControl),
        new(Panel.Social, "伙伴社交 · 开关与冷却", "启用伙伴社交 结束本段 立即重置冷却"),
        new(Panel.Triggers, "伙伴社交 · 自动开场", "天气与时段 开始下雨 雨停 落雪 晴日 清晨 黄昏 入夜 停留闲聊 夸奖接话 右键互动接话 心情直答接话概率 情绪互动 旁听 回声 仅说话和互看 冷却 间隔预设 最短间隔（秒） 最长间隔（秒） 安静 日常 活跃"),
        new(Panel.Members, "伙伴社交 · 参与伙伴", "参与社交"),
        new(Panel.Preview, "伙伴社交 · 剧本试演", "选择剧本 情景 故事 选择伙伴 发起人 交换两人 试演一段"),
        new(Panel.Mood, ConfigWindow.MoodTitle, "启用短期情绪与语气 当前倾向 开心 困倦 低落 兴奋 重置当前角色 重置全部短期状态 被晾着 询问心情 情绪记录 历史 最近事件 自然回落 无互动 暂停计时 活动折算 夜间行进 坐下休息 坐姿恢复 轻微"),
        new(Panel.Team, "队伍总览", "召唤已启用 全部送走 启用 伙伴"),
        new(Panel.Display, "全局设置 · 界面显示", "显示高级参数设置"),
        new(Panel.Startup, "全局设置 · 启动与召唤", "启动时自动召唤 自动召唤延迟"),
        new(Panel.Target, "全局设置 · 全队目标交互", "战斗中无法选中 SNPC 点击无反应时补选目标"),
        new(Panel.Clock, "全局设置 · 天气与时段", "时段来源 艾欧泽亚时间 现实时间 指定小时"),
        new(Panel.Export, "全局设置 · 通用预设", "生成分享包 仅导出预设"),
        new(Panel.Diagnostics, "全局设置 · 高级参数与诊断", "行走动画 行走行号 记录转身诊断 保存诊断信息"),
    ];

    internal static Group[] Find(string query, bool sub)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        query = query.Trim();
        bool Contains(Group group, string word) =>
            group.Title.Contains(word, StringComparison.OrdinalIgnoreCase)
                || group.Keywords.Contains(word, StringComparison.OrdinalIgnoreCase)
                || (sub ? group.SubOnly : group.MainOnly).Contains(word, StringComparison.OrdinalIgnoreCase);
        var available = Groups.Where(group => sub || group.Page != Panel.Copy);
        // 名称本身可能有空格（如「复制主 NPC 设置」）。没有整句匹配时才拆分关键词。
        var exact = available.Where(group => Contains(group, query)).ToArray();
        if (exact.Length > 0) return exact;
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length < 2 ? [] : available.Where(group => words.All(word => Contains(group, word))).ToArray();
    }

    internal static bool Matches(string label, string query)
    {
        int id = label.IndexOf("##", StringComparison.Ordinal);
        var title = id < 0 ? label : label[..id];
        var aliases = title switch
        {
            "台词最短间隔" or "台词最长间隔" or "动作最短间隔" or "寻路重试间隔" or "最短间隔（秒）" or "最长间隔（秒）" => "冷却",
            "停留时长" => "气泡时长",
            "显示名字" => "姓名",
            _ => "",
        };
        return query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(word => title.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                aliases.Contains(word, StringComparison.OrdinalIgnoreCase));
    }
}
