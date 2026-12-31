using System;
using System.IO;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace SmartNpc.Core;

/// <summary>
/// v0.18.45 她的显示名（目标信息栏 / 名牌）。
///
/// <para>目标信息栏使用本地对象的名字缓冲。头顶名牌另有缓存，由控制器请求刷新。</para>
///
/// <para><b>红线</b>：她是我们自己的本地对象，写自己的名字缓冲不经过任何网络路径（纯视觉）。</para>
///
/// <para>主 NPC 留空就清空名字。副 NPC 继续回退到游戏分配的默认名。</para>
/// </summary>
internal static unsafe class NpcNaming
{
    private const int MaxPayload = 63; // GameObject.Name 共 64 字节，最后保留 NUL。

    public static string ReadName(nint gameObject)
    {
        if (gameObject == 0) return string.Empty;
        var bytes = ((GameObject*)gameObject)->Name;
        int end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }

    public static string EffectiveName(string? customName, string gameDefault)
        => string.IsNullOrWhiteSpace(customName) ? gameDefault : customName.Trim();

    // 比对、写入和名牌使用同一份 UTF-8 可表示的名字，避免截断后每帧反复补写。
    public static string ObjectName(string? customName, string gameDefault = "")
    {
        var value = EffectiveName(customName, gameDefault);
        int bytes = 0, chars = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (rune.Value == 0 || bytes > MaxPayload ||
                (rune.Utf16SequenceLength == 1 && char.IsSurrogate(value[chars])))
                return value[..chars].TrimEnd();
            chars += rune.Utf16SequenceLength;
        }
        return value;
    }

    public static void WriteName(nint gameObject, string name)
    {
        if (gameObject == 0) return;
        var buffer = ((GameObject*)gameObject)->Name;
        var written = Encoding.UTF8.GetBytes(ObjectName(name), buffer[..MaxPayload]);
        buffer[written..].Clear();
    }

    // ══════════════════════════════════════════════════════════════════
    //  v0.18.69.27 —— 名字被清的取证（append-only，只读现场 + 我们的补写动作）
    //
    //  现场实锤（go-dump.txt 40 块 / 80 秒）：`E7 BC 87 E5 A8 85`（缇娅）的
    //  **尾巴一直在、首字节 E7 被清成 00** —— 写是写进去了，随后有人把第 0 字节
    //  单独置 0（等价于"把字符串设成空"），于是 ReadName 返回空串，名牌 /
    //  目标信息栏 / Penumbra·Glamourer 的对象列表一起失效。
    //
    //  这份 trace 只为一件事：数清"多久被清一次"。周期补写若能把名字稳住，
    //  行数会很少；若每 0.5s 都在补，说明对手是逐帧清 —— 那就要换策略
    //  （在游戏刷新之后写，而不是拼频率）。上限 200 行，绝不给 IO 添麻烦。
    // ══════════════════════════════════════════════════════════════════

    private const int TraceLimit = 200;

    private static int _traceLines;
    private static DateTime _lastTrace = DateTime.MinValue;
    private static readonly string TracePath = BuildTracePath();

    private static string BuildTracePath()
    {
        try
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "XIVLauncherCN", "pluginConfigs", "SmartNpc", "name-watch.txt");
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 记一次"名字不一致 → 我们补写"。<paramref name="reason"/> 标明触发点，
    /// 现场打印前 8 字节，便于一眼看出是"首字节被清"还是"整段被换掉"。
    /// </summary>
    public static void TraceRewrite(nint gameObject, string reason, string wanted, string found)
    {
        if (_traceLines >= TraceLimit || string.IsNullOrEmpty(TracePath))
            return;

        _traceLines++;

        try
        {
            var p = ((GameObject*)gameObject)->Name;
            var hex = new StringBuilder(16);
            for (var i = 0; i < 8; i++)
                hex.Append(p[i].ToString("X2")).Append(' ');

            var gap = _lastTrace == DateTime.MinValue
                ? "-"
                : (DateTime.Now - _lastTrace).TotalSeconds.ToString("F1") + "s";
            _lastTrace = DateTime.Now;

            var line = $"{DateTime.Now:HH:mm:ss.fff}  #{_traceLines}  {reason}"
                     + $"  间隔={gap}  读出=\"{found}\"  想要=\"{wanted}\"  现场={hex.ToString().TrimEnd()}";

            File.AppendAllText(TracePath, line + Environment.NewLine, new UTF8Encoding(false));
        }
        catch
        {
            // 取证失败绝不影响补写本身
        }
    }
}
