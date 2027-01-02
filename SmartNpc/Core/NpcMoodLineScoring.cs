using System;

namespace SmartNpc.Core;

/// <summary>
/// 为现有台词池提供轻量情绪倾向标签。未命中的旧台词保持原始权重。
/// </summary>
internal static class NpcMoodLineScoring
{
    private readonly record struct Profile(float Happy, float Sleepy, float Low, float Excited,
        bool Exclamation, bool Yawn);

    public static double Weight(NpcMoodState.Snapshot mood, string key, string template)
    {
        if (string.IsNullOrEmpty(template))
            return 1d;

        var profile = Describe(key, template);
        var happyDelta = (mood.Happiness - 50f) / 50f;
        var sleepyDelta = (mood.Sleepiness - 20f) / 80f;
        var lowDelta = (mood.LowMood - 10f) / 90f;
        var excitedDelta = (mood.Excitement - 25f) / 75f;
        var affinity = profile.Happy * happyDelta
                     + profile.Sleepy * sleepyDelta
                     + profile.Low * lowDelta
                     + profile.Excited * excitedDelta;
        var weight = 1d + Math.Clamp(0.8d * affinity, -0.75d, 2d);

        // 样式标签只做倾向修正。低落不会禁用感叹句，困倦也不会强行每句打哈欠。
        if (profile.Exclamation)
        {
            // 轻微起伏也应有影响。三次未互动的增量不足以触发强烈的低落倾向。
            var lowSuppression = Math.Max(0f, lowDelta);
            var excitementBoost = Math.Max(0f, excitedDelta);
            weight *= 1d - 0.45d * lowSuppression + 0.35d * excitementBoost;
        }
        if (profile.Yawn)
            weight *= 1d + 1.1d * Math.Max(0f, sleepyDelta);

        // 社交/玩家主动话题仍保留语义优先级，只让情绪在候选内部轻微调整。
        if (key.StartsWith("ask", StringComparison.Ordinal) || key.StartsWith("touch", StringComparison.Ordinal)
            || key.StartsWith("emote", StringComparison.Ordinal))
            weight = 0.75d + weight * 0.25d;
        return Math.Clamp(weight, 0.25d, 3d);
    }

    private static Profile Describe(string key, string text)
    {
        var happy = Contains(text, "开心", "高兴", "舒服", "漂亮", "喜欢", "温暖", "笑", "嘿嘿", "哈哈", "好看", "安心");
        var sleepy = Contains(text, "困", "累", "睡", "休息", "打盹", "哈欠", "伸展", "伸懒腰", "歇", "疲");
        var low = Contains(text, "低落", "难过", "寂寞", "害怕", "不安", "失落", "对不起", "没事", "不用", "别走", "等等", "安静");
        var excited = Contains(text, "哇", "太棒", "加油", "雀跃", "厉害", "期待", "一起", "出发", "好耶", "精彩");

        // 只标注有相应语气的模板，整池加分会改变无标签台词的原始权重。
        var dusk = key.StartsWith("phase", StringComparison.Ordinal) && text.Contains("黄昏");
        var gentle = key.StartsWith("weather", StringComparison.Ordinal) && Contains(text, "晴", "暖", "彩虹");
        var rest = key == "idle" && Contains(text, "坐一会", "慢慢", "不急");
        var warmReply = (key.StartsWith("ask", StringComparison.Ordinal) || key.StartsWith("emote", StringComparison.Ordinal))
            && Contains(text, "谢谢", "夸", "摸摸", "摸头", "嘿", "脸红");
        var yawn = Contains(text, "哈欠", "打盹", "伸展", "伸懒腰", "好困");
        return new(happy || warmReply ? 0.75f : dusk || gentle ? 0.45f : 0f,
            !yawn && (sleepy || rest) ? 0.9f : 0f, low ? 0.65f : 0f, excited ? 0.75f : dusk ? 0.25f : 0f,
            text.Contains('！') || text.Contains('!'), yawn);
    }

    // 只在原防重复规则允许的同一档候选中抽取。权重全被压低时保留等概率结果。
    internal static string? Choose(string[] pool, List<string>? recent, string key,
        NpcMoodState.Snapshot? mood, Random random)
    {
        if (mood is { Happiness: 50, Sleepiness: 20, LowMood: 10, Excitement: 25 }) mood = null;
        string? uniform = null, weighted = null;
        int best = int.MaxValue, count = 0;
        double total = 0;
        bool anyNormal = false;
        foreach (var template in pool)
        {
            if (string.IsNullOrWhiteSpace(template)) continue;
            var age = recent?.IndexOf(template) ?? -1;
            if (age > best) continue;
            if (age < best)
            {
                best = age;
                count = 0;
                total = 0;
                weighted = null;
                anyNormal = false;
            }
            if (random.Next(++count) == 0) uniform = template;
            if (mood is not { } state) continue;
            var weight = Weight(state, key, template);
            if (!double.IsFinite(weight) || weight <= 0) continue;
            anyNormal |= weight >= 1;
            total += weight;
            if (random.NextDouble() * total < weight) weighted = template;
        }
        return anyNormal ? weighted ?? uniform : uniform;
    }

    private static bool Contains(string text, params ReadOnlySpan<string> values)
    {
        foreach (var value in values)
            if (text.Contains(value, StringComparison.Ordinal)) return true;
        return false;
    }
}
