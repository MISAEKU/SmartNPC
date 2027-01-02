namespace SmartNpc.Core;

internal enum SocialTopic { Rain, Rest, Praise, AfterRain, Snow, Dawn, Night, Sunny, Dusk,
    Greeting, AskWeather, AskTime, AskMood, Thanks, PatHead, TakeBreak }

internal static partial class NpcSocialLines
{
    internal static readonly string[] Topics = ["雨天", "停留闲聊", "夸奖接话", "雨停", "落雪", "清晨", "入夜", "晴日", "黄昏",
        "招呼接话", "问天气接话", "问时间接话", "问心情接话", "道谢接话", "摸头接话", "歇息接话"];

    internal static bool IsInteraction(SocialTopic topic) => topic is >= SocialTopic.Greeting and <= SocialTopic.TakeBreak;
    internal static string Listener(SocialTopic topic) => topic switch
    {
        SocialTopic.Praise => "被夸者", SocialTopic.Greeting => "被招呼者",
        SocialTopic.AskMood => "被问者", SocialTopic.Thanks => "被谢者",
        SocialTopic.PatHead => "被摸头者", SocialTopic.TakeBreak => "被劝说者", _ => "回应者",
    };
    internal static readonly string[][] Titles;

    private sealed record Story(int Number, string Title, string Synopsis, string?[] Opening, string?[] Reply,
        string[][]? Ending = null);

    static NpcSocialLines()
    {
        // 剧本编号沿用 Word 目录。原版与另说各自独立，不要求同一情景内编号连续。
        Stories = [.. Stories, .. InteractionStories];
        Titles = Array.ConvertAll(Stories, group =>
            Array.ConvertAll(group, story => $"{story.Number:D2} {story.Title}"));
    }

    internal static int Count(SocialTopic topic) => Stories[(int)topic].Length;
    internal static int Number(SocialTopic topic, int story) => Stories[(int)topic][story].Number;
    internal static string Synopsis(SocialTopic topic, int story) => Stories[(int)topic][story].Synopsis;

    internal readonly record struct Script(string Opening, string Reply, string? Ending)
    {
        internal string? Line(int index) => index switch { 0 => Opening, 1 => Reply, 2 => Ending, _ => null };
    }

    // 监制稿中的空格保留性格下标。某一方没有台词就跳过整段，不能串用别人的话。
    internal static Script? Select(SocialTopic topic, int story, NpcBrain.Persona first, NpcBrain.Persona second)
    {
        var s = Stories[(int)topic][story];
        // 第三句按甲的行、乙的列取。即使性格相同，也用表内的对角线。
        int a = (int)first, b = (int)second;
        if (s.Opening[a] is not { } opening || s.Reply[b] is not { } reply) return null;
        return new(opening, reply, s.Ending?[a][b]);
    }
}
