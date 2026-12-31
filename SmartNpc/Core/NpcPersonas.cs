namespace SmartNpc.Core;

// 存档仍只存一个 Persona 编号。栏目由编号推导，切换栏目不改变角色或外观。
internal static class NpcPersonas
{
    internal const int PerGroup = (int)NpcBrain.Persona.儒雅;
    internal const int Last = (int)NpcBrain.Persona.憨直;
    internal static readonly string[] Names = Enum.GetNames<NpcBrain.Persona>();

    internal static bool IsMale(this NpcBrain.Persona persona)
        => persona is >= NpcBrain.Persona.儒雅 and <= NpcBrain.Persona.憨直;

    internal static string Pronoun(this NpcBrain.Persona persona) => persona.IsMale() ? "他" : "她";

    internal static string Label(int id)
        => $"{(((NpcBrain.Persona)id).IsMale() ? "男性" : "女性")} · {Names[id]}";
}
