using System.Text.Json;

namespace Absentia.Core;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters =
        {
            // 必须在 JsonStringEnumConverter 之前：它是枚举的兜底转换器，
            // 排在后面就会先命中，把 backgroundMode 的未知值变成解析失败。
            new BackgroundModeJsonConverter(),
            new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
        },
    };

    public SettingsStore(string directory)
    {
        Directory = directory;
        Path = System.IO.Path.Combine(directory, "settings.json");
    }

    public string Directory { get; }
    public string Path { get; }

    public Settings Load()
    {
        try
        {
            if (!File.Exists(Path))
                return new Settings();

            var text = File.ReadAllText(Path);
            var settings = JsonSerializer.Deserialize<Settings>(text, Json) ?? new Settings();
            Normalize(settings);
            return settings;
        }
        catch
        {
            return new Settings();
        }
    }

    /// <summary>
    /// 补齐反序列化可能拿到的 null：旧配置没有 <c>lockScreen</c> 段时属性初始化器已经给了默认值，
    /// 但显式写成 <c>"lockScreen": null</c> 时会被置空，这里统一回退，避免渲染层拿到空模型。
    /// </summary>
    private static void Normalize(Settings settings)
    {
        settings.LockScreen ??= LockScreenLayout.Default();
        settings.LockScreen.Components ??= new List<LockScreenComponent>();
    }

    public void Save(Settings settings)
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(Path, JsonSerializer.Serialize(settings, Json));
    }
}
