using Persona = SmartNpc.Core.NpcBrain.Persona;

namespace SmartNpc.Core;

internal static partial class NpcMoodExchanges
{
    // 直答编号从 001 起。Responses 按存档的性格顺序保留甲自己的空位。
    internal sealed record Exchange(Persona Author, string Echo, string?[] Responses)
    {
        internal string? Response(Persona listener)
            => (uint)listener < Responses.Length ? Responses[(int)listener] : null;
    }

    internal static Exchange? Find(int id, Persona author)
        => id > 0 && id <= Exchanges.Length && Exchanges[id - 1].Author == author
            ? Exchanges[id - 1] : null;
}
