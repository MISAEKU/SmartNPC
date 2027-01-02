using P = SmartNpc.Core.NpcBrain.Persona;

namespace SmartNpc.Core;

public static partial class NpcLines
{
    // 原稿按台词指定候选动作。只存有动作的模板，避免把称谓和天气替换后的文本当作键。
    private static readonly Dictionary<(P, string), string[]> MaleActions = new();

    private static string RegisterLine(P persona, string text, params string[] actions)
    {
        if (actions.Length != 0) MaleActions.Add((persona, text), actions);
        return text;
    }

    internal static string[] GesturesFor(P persona, string template)
        => MaleActions.TryGetValue((persona, template), out var actions) ? actions : [];

    // 同一问题的右键直答和单人稿各保留一份。只在初始化时合并，保留原始模板以便查动作。
    private static readonly Dictionary<(P, Ask), string[]> MaleQuestions = new();

    private static void AddMaleQuestions(P persona)
    {
        foreach (var (topic, lines) in AskPools[persona])
        {
            if (NpcDirectLines.Ask(persona, topic) is not { } direct) continue;
            var extra = topic == Ask.问时间 ? lines.Where(l => l.Contains(HourToken, StringComparison.Ordinal)) : lines;
            MaleQuestions.Add((persona, topic), direct.Union(extra, StringComparer.Ordinal).ToArray());
        }
    }

    // 原稿唯一不含小时的冷峻答复已删。读不到游戏时间时不猜测数值。
    private static readonly string[] UnknownHour = ["没看钟。现在说不准。"];

    // 原稿没有列出这八个细分触发。单独补齐，保留表内的「通用」三句。
    private static void AddMaleReactions(P p, Dictionary<React, string[]> pool)
    {
        void Add(React kind, string first, string second, string third)
            => pool.Add(kind, [first, second, third]);

        switch (p)
        {
            case P.儒雅:
                Add(React.表演, "一时看入了迷，险些忘了鼓掌。", "收得真好，余韵还在呢。", "若还有下一场，劳烦替我留个座。");
                Add(React.吃喝, "慢慢用，我正好翻两页书。", "这香气倒是先来同我打招呼了。", "合你口味吗？下回我也尝尝。");
                Add(React.威吓, "且慢，我还想同你好好说几句话。", "气势足了，容我先退半步。", "手下留情，我这卷书可经不起折腾。");
                Add(React.悲伤, "不必急着开口，我在这儿。", "手帕给你，等心里好受了再还。", "今天的事，明日再办也无妨。");
                Add(React.训练, "气息比先前稳多了。", "再练一回？我替你数着。", "勤勉是好事，也给自己留点余力。");
                Add(React.疑问, "有哪一处想不通？一道琢磨吧。", "请讲，我听着呢。", "且让我也想一想。");
                Add(React.配合, "明白，我来照看身后。", "我已准备妥当，听你安排。", "有劳带路，我随后就来。");
                Add(React.声援, "好，这一声也算上我的。", "承你鼓舞，我也有了几分干劲。", "这份好意，大家都听见了。");
                break;
            case P.痞气:
                Add(React.表演, "哟，压箱底的本事都掏出来了？", "再来一遍呗，我刚光顾着叫好了。", "得，下回我卖票，你上场。");
                Add(React.吃喝, "在我跟前吃这么香，故意的吧？", "分一口？就一口，真不多。", "藏什么呀，隔老远我就闻见了。");
                Add(React.威吓, "哎哎，自己人，别来真的啊。", "我认输还不成？先收了这架势。", "胆儿都给你吓跑了，赔我一个？");
                Add(React.悲伤, "今儿不逗你了，借你个肩膀。", "谁惹你了？说出来，咱一块儿骂。", "我背过身去，哭完拍我一下。");
                Add(React.训练, "练这么狠，下回我可不敢跟你比了。", "行啊，再来两下给我开开眼。", "歇口气呗，我瞧着都累。");
                Add(React.疑问, "有主意了？先说好，别拿我试。", "瞧你这眼神，又琢磨啥呢？", "来，说说看，让我也动动脑子。");
                Add(React.配合, "得令，头儿，今儿听你的。", "你打头阵，我给你撑场子。", "就等你一声令下啦。");
                Add(React.声援, "嗓门够亮啊！听听我的？", "成，再喊一声，我给你和上！", "好家伙，这下谁还敢偷懒。");
                break;
            case P.冷峻:
                Add(React.表演, "收得利落。", "看见了。好身手。", "再来一次。我想看清那一步。");
                Add(React.吃喝, "慢点。别呛着。", "够吗？我还有。", "吃完再走。等你。");
                Add(React.威吓, "收起来。当心伤人。", "我没躲。你继续。", "点到为止。");
                Add(React.悲伤, "过来。靠一会儿。", "不想说就不说。我在。", "谁也不会催你。");
                Add(React.训练, "稳住。再来。", "呼吸别乱。", "够了。留点力气。");
                Add(React.疑问, "哪儿不对？", "说。我听着。", "想到了？一起看。");
                Add(React.配合, "收到。", "后面交给我。", "就位。等信号。");
                Add(React.声援, "听见了。上。", "这股劲，留住。", "好。一起。");
                break;
            case P.憨直:
                Add(React.表演, "哇，刚才那下咋弄的？", "好看！我手都拍红了。", "你教教我呗，我学得慢，能多练。");
                Add(React.吃喝, "好吃不？我肚子都叫了。", "慢点儿，我给你拿水去。", "你先吃，吃饱了才有力气嘛。");
                Add(React.威吓, "哎哟，吓我一跳！我还真信了。", "你别冲我来呀，我怕手一抖伤着你。", "我哪儿做错了？你说，我改。");
                Add(React.悲伤, "你一难过，我心里也堵得慌。", "我嘴笨，不大会哄人，陪你坐坐成不？", "给，袖子是干净的，擦擦吧。");
                Add(React.训练, "我陪你练吧，正好有把子力气！", "再来一下！我帮你数着呢。", "汗都下来了，喝口水吧。");
                Add(React.疑问, "你说慢点儿，我怕听岔了。", "我也瞧瞧，没准能帮上忙。", "你有啥想问的就问，我知道的全说。");
                Add(React.配合, "我准备好啦！要往哪儿去？", "明白！你走前面，我跟紧。", "这边交给我，你就放心吧。");
                Add(React.声援, "加油！我嗓门大，咱一块喊！", "听你这么一喊，我又有劲了！", "好嘞！这回咱准行！");
                break;
        }
    }
}
