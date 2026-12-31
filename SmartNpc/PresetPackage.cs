using System.IO.Compression;
using System.Text.Json;

namespace SmartNpc;

/// <summary>只读取正式安装所需的三个程序集和公开清单。导出的数值来自本次点击时的内存快照。</summary>
internal static class PresetPackage
{
    private static readonly string[] PublicFields =
    [
        "Name", "Author", "Punchline", "Description", "InternalName", "AssemblyVersion", "ApplicableVersion",
        "DalamudApiLevel", "RepoUrl", "Tags", "CategoryTags", "LoadRequiredState", "LoadSync", "CanUnloadAsync",
        "LoadPriority", "AcceptsFeedback"
    ];

    internal static string Save(string installation, string output, byte[] values)
    {
        var version = typeof(Plugin).Assembly.GetName().Version!.ToString();
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(installation, "SmartNpc.json")));
        var root = manifest.RootElement;
        if (root.GetProperty("InternalName").GetString() != "SmartNpc"
            || root.GetProperty("AssemblyVersion").GetString() != version)
            throw new InvalidDataException("安装清单与当前插件版本不一致，无法生成分享包。");

        // 不遍历插件目录，也不复制本地清单的额外属性或旧预设。
        Directory.CreateDirectory(output);
        var name = $"SmartNpc-{version}-preset-{DateTime.Now:yyyyMMdd-HHmmss-fff}.zip";
        var path = Path.Combine(output, name);
        var temp = Path.Combine(output, Path.GetRandomFileName());
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                foreach (var dll in new[] { "SmartNpc.dll", "Luna.dll", "Penumbra.Api.dll" })
                    zip.CreateEntryFromFile(Path.Combine(installation, dll), dll, CompressionLevel.Fastest);

                using (var stream = zip.CreateEntry("SmartNpc.json").Open())
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    foreach (var key in PublicFields)
                    {
                        if (!root.TryGetProperty(key, out var value)) continue;
                        writer.WritePropertyName(key);
                        value.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
                using var preset = zip.CreateEntry(SharedPreset.FileName).Open();
                preset.Write(values);
            }
            File.Move(temp, path);
            return path;
        }
        finally { File.Delete(temp); }
    }
}
