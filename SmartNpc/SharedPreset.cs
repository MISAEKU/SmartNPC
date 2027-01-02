using System.Reflection;
using System.Text.Json;

namespace SmartNpc;

/// <summary>
/// 随安装包提供的通用参数。仅在没有本地配置时读取。导入与导出共用同一份字段清单，
/// 新增的存档字段不会自动公开。既不序列化整个角色，也不读取 JSON 中的类型信息。
/// </summary>
internal static class SharedPreset
{
    internal const string FileName = "SmartNpc.defaults.json";

    private const string Common = """
        FollowEnabled MirrorPlayerJump AllowJump FollowBehind FollowHeightLimit FollowRadius
        FollowStrength SpeedScale FollowAgainDistance ArriveDistance VerticalArriveDistance
        SecondaryArriveDistance WalkDistance RunDistance TeleportDistance TeleportHeight StuckTeleportSeconds
        AvoidanceEnabled AvoidNpcs AvoidPlayer DetourDuration DetourCooldown AutoRespawnAfterZoneChange
        AfkModeEnabled AfkTimeoutSeconds IdleActions IdleGestureMin IdleGestureMax RoamRange RoamMin RoamIntervalMin RoamIntervalMax
        IdleAutoRandom IdleRelaxSeconds IdleSwitchSeconds WalkSpeedScale TurnPlaybackSpeed BlockGesturesWhileMoving
        CameraHeadLook AlwaysGazeAtPlayer NeverGazeAtPlayer GazeLookPercent GazeLookMin GazeLookMax
        GazeAwayMin GazeAwayMax HeadTurnLimitDeg TurnChancePercent TargetableByPlayer ExternalControlEnabled
        JoinSocial AvoidRepeatedLines SceneReactions WeatherLines DayPhaseLines CombatLines TouchLines JobLines
        WeatherNameLines SpecialWeatherLines EmoteReactions AutoChatter MinIdleSeconds MaxIdleSeconds
        LineCooldownSeconds LineCooldownMaxSeconds CloseTouchDistance GestureChancePercent
        LipSyncEnabled LipFlapSeconds VoiceEnabled BalloonEnabled BalloonSeconds
        """;

    private static readonly PropertyInfo[] Main = Fields<Configuration>(Common + " " + """
        ShortTermMoodEnabled SocialEnabled SocialRain SocialAfterRain SocialSnow SocialSunny SocialDusk SocialDawn SocialNight
        SocialRest SocialInteractions MoodInteractionChancePercent SocialPraise SocialGestures SocialMinSeconds SocialMaxSeconds DayPhaseSource
        SideOffset WalkSpeed RunSpeed Acceleration Deceleration TurnRate BehaviourEnabled StrayDistance
        TargetableInCombat TargetClickFallback LookAroundAfter ChatTriggerIdle GestureMinGapSeconds
        SeparationRadius SeparationStrength StuckTime DetourLength HideWhileRiding
        AutoRespawnDelay AutoSummonOnLoad SpawnOffsetBehind SpawnOffsetSide
        """);
    private static readonly PropertyInfo[] Sub = Fields<SubNpcSetting>(Common + " FollowSide VoiceInherit BalloonInherit");

    private static PropertyInfo[] Fields<T>(string keys) => keys
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Select(key => typeof(T).GetProperty(key) ?? throw new MissingMemberException(typeof(T).Name, key))
        .ToArray();

    private static void WriteValues(Utf8JsonWriter writer, object source, PropertyInfo[] fields)
    {
        foreach (var field in fields)
        {
            switch (field.GetValue(source))
            {
                case bool flag: writer.WriteBoolean(field.Name, flag); break;
                case int value: writer.WriteNumber(field.Name, value); break;
                case float number when float.IsFinite(number): writer.WriteNumber(field.Name, number); break;
                // null 表示副槽沿用主值。省略后，新建副槽仍保持继承。
            }
        }
    }

    internal static byte[] Export(Configuration config)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            WriteValues(writer, config, Main);
            writer.WriteStartArray(nameof(Configuration.SubNpcs));
            foreach (var slot in config.SubNpcs.Take(Configuration.SubNpcSlotCount))
            {
                writer.WriteStartObject();
                if (slot != null) WriteValues(writer, slot, Sub);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private static void ReadValues(JsonElement source, object target, PropertyInfo[] fields)
    {
        if (source.ValueKind != JsonValueKind.Object) return;
        foreach (var field in fields)
        {
            if (!source.TryGetProperty(field.Name, out var item)) continue;
            var type = Nullable.GetUnderlyingType(field.PropertyType) ?? field.PropertyType;
            if (type == typeof(bool) && item.ValueKind is JsonValueKind.True or JsonValueKind.False)
                field.SetValue(target, item.GetBoolean());
            else if (item.ValueKind == JsonValueKind.Number)
            {
                if (type == typeof(int) && item.TryGetInt32(out var i)) field.SetValue(target, i);
                if (type == typeof(float) && item.TryGetSingle(out var f) && float.IsFinite(f)) field.SetValue(target, f);
            }
        }
    }

    internal static Configuration Create(string? json = null)
    {
        var config = new Configuration { NpcName = string.Empty, PlayerTitle = "冒险者" };
        config.Sanitize();
        foreach (var slot in config.SubNpcs) slot.PlayerTitle = config.PlayerTitle;
        if (string.IsNullOrWhiteSpace(json)) return config;

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("预设根节点应为对象。");
        ReadValues(root, config, Main);
        if (root.TryGetProperty(nameof(Configuration.SubNpcs), out var slots)
            && slots.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var slot in slots.EnumerateArray())
            {
                if (i == config.SubNpcs.Count) break;
                ReadValues(slot, config.SubNpcs[i++], Sub);
            }
        }
        config.Sanitize();
        return config;
    }

    internal static Configuration Load(Configuration? saved, string? directory)
    {
        if (saved != null)
        {
            saved.Sanitize();
            return saved;
        }
        if (directory == null) return Create();
        var file = new FileInfo(Path.Combine(directory, FileName));
        if (!file.Exists) return Create();
        if (file.Length > 128 * 1024) throw new InvalidDataException("通用预设文件过大。");
        return Create(File.ReadAllText(file.FullName));
    }
}
