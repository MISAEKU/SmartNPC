using System;
using System.IO;
using System.Text;

namespace SmartNpc.Core;

/// <summary>
/// v0.18.45 她的显示名（目标信息栏 / 名牌）。
///
/// <para><b>原理</b>：目标信息栏（血条面板）与头顶名牌每帧都从 GameObject 的名字缓冲读名字。
/// <c>GameObject._name</c> 在 <c>+0x30</c>，Fixed 64 字节 NUL 结尾 UTF-8
/// （偏移 2026-10-11 已由本机 FFXIVClientStructs 元数据 dump 实锤，见 <see cref="NpcHousing"/> 的 ReadName）。
/// 把配置名写进这个缓冲，选中她时面板显示的就是自定义名，改完立即生效。</para>
///
/// <para><b>红线</b>：她是我们自己的本地对象，写自己的名字缓冲不经过任何网络路径（纯视觉）。</para>
///
/// <para><b>默认名</b>：配置名留空 = 显示游戏创建她时分配的默认名（召唤时抓拍在
/// <see cref="NpcHandle.GameAssignedName"/> 里，不随改名丢失）。</para>
/// </summary>
internal static unsafe class NpcNaming
{
    private const int BufferBytes = 64;
    private const int MaxPayload  = BufferBytes - 1;   // 最后 1 字节必须留给 NUL

    /// <summary>读对象名（NUL 结尾 UTF-8；异常返回空串）。</summary>
    public static string ReadName(nint gameObject)
    {
        try
        {
            var p = (byte*)(gameObject + 0x30);
            var len = 0;
            while (len < BufferBytes && p[len] != 0)
                len++;
            return len == 0 ? string.Empty : Encoding.UTF8.GetString(p, len);
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>生效名：配置名留空 = 游戏分配的默认名。</summary>
    public static string EffectiveName(string? customName, string gameDefault)
        => string.IsNullOrWhiteSpace(customName) ? gameDefault : customName.Trim();

    /// <summary>
    /// 写名字缓冲。UTF-8 编码、按<b>字节</b>截断到 63 字节（不截破多字节序列）、补 NUL。
    /// 当前名字已是目标值时不写（省一次内存写）。
    /// </summary>
    public static void WriteName(nint gameObject, string name)
    {
        try
        {
            var current = ReadName(gameObject);
            if (current == name)
                return;

            // 按字符累加，超出字节预算即停 —— 不会把一个 UTF-8 序列截成两半。
            var bytes = new byte[MaxPayload];
            var used = 0;
            var enc = Encoding.UTF8;
            var maxChars = Math.Min(name.Length, 96);   // 63 字节上限下 CJK 最多 21 字，96 是防御性上限
            for (var i = 0; i < maxChars; i++)
            {
                var cnt = enc.GetByteCount(name, i, 1);
                if (used + cnt > MaxPayload)
                    break;
                used += enc.GetBytes(name, i, 1, bytes, used);
            }

            var p = (byte*)(gameObject + 0x30);
            for (var i = 0; i < used; i++)
                p[i] = bytes[i];
            p[used] = 0;    // NUL 结尾（把旧名字的残留一起盖掉）
        }
        catch
        {
            // 名字写不进去绝不能影响她本人
        }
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
            var p = (byte*)(gameObject + 0x30);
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
