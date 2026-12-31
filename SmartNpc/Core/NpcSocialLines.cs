namespace SmartNpc.Core;

internal enum SocialTopic { Rain, Rest, Praise, AfterRain, Snow, Dawn, Night, Sunny, Dusk }

internal static partial class NpcSocialLines
{
    internal static readonly string[] Topics = ["雨天", "停留闲聊", "夸奖接话", "雨停", "落雪", "清晨", "入夜", "晴日", "黄昏"];
    internal static readonly string[][] Titles;

    private sealed record Story(int Number, string Title, string Synopsis, string[] Opening, string[] Reply,
        string[][]? Ending = null);

    static NpcSocialLines()
    {
        // 剧本编号沿用 Word 目录。原版与另说各自独立，不要求同一情景内编号连续。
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

    internal static Script Select(SocialTopic topic, int story, NpcBrain.Persona first, NpcBrain.Persona second)
    {
        var s = Stories[(int)topic][story];
        // 第三句按甲的行、乙的列取。即使性格相同，也用表内的对角线。
        int a = (int)first, b = (int)second;
        return new(s.Opening[a], s.Reply[b], s.Ending?[a][b]);
    }
}
