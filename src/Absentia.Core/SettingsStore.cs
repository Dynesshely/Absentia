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

    /// <summary>最近一次 <see cref="Load"/> 是否因为配置损坏而进入了安全态。</summary>
    public bool LastLoadFailed { get; private set; }

    /// <summary>最近一次 <see cref="Load"/> 损坏时备份出来的文件路径（备份失败为 null）。</summary>
    public string? LastBackupPath { get; private set; }

    public Settings Load()
    {
        LastLoadFailed = false;
        LastBackupPath = null;

        try
        {
            if (!File.Exists(Path))
                return new Settings();

            var text = File.ReadAllText(Path);
            var settings = JsonSerializer.Deserialize<Settings>(text, Json);
            if (settings is null)
                throw new JsonException("settings.json 反序列化结果为 null");

            Normalize(settings);
            return settings;
        }
        catch (Exception ex)
        {
            LastLoadFailed = true;

            // 解析失败时不能悄悄返回「全新的默认配置」：默认会重新启用锁屏 / 拦截，
            // 等于把用户的 SafeMode、逃生序列、锁屏形态静默换掉。
            // 这里保留原文件、备份一份给用户排查，并明确以安全态（只记录、不覆盖、不拦截）启动。
            LastBackupPath = TryBackupCorruptFile();
            Log.Error("settings.json 解析失败，进入安全态（不启用遮罩 / 输入拦截）：" + ex.Message
                + (LastBackupPath is null ? string.Empty : "；已备份到 " + LastBackupPath));

            var fallback = new Settings { SafeMode = true };
            Normalize(fallback);
            return fallback;
        }
    }

    /// <summary>
    /// 把损坏的配置复制成 <c>settings.corrupt-时间戳.json</c>。原文件保留不动，
    /// 这样下次启动仍会进入安全态，直到用户自己修好或删除它；内容相同的备份不重复生成。
    /// </summary>
    private string? TryBackupCorruptFile()
    {
        try
        {
            var bytes = File.ReadAllBytes(Path);
            foreach (var existing in System.IO.Directory.EnumerateFiles(Directory, "settings.corrupt-*.json"))
            {
                try
                {
                    if (new FileInfo(existing).Length == bytes.Length
                        && File.ReadAllBytes(existing).AsSpan().SequenceEqual(bytes))
                        return existing;
                }
                catch
                {
                    // 单个备份文件读不了不影响继续找 / 新建备份
                }
            }

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var dest = System.IO.Path.Combine(Directory, $"settings.corrupt-{stamp}.json");
            for (var i = 1; File.Exists(dest); i++)
                dest = System.IO.Path.Combine(Directory, $"settings.corrupt-{stamp}-{i}.json");

            File.WriteAllBytes(dest, bytes);
            return dest;
        }
        catch (Exception ex)
        {
            Log.Error("备份损坏的 settings.json 失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 补齐反序列化可能拿到的 null：旧配置没有 <c>lockScreen</c> 段时属性初始化器已经给了默认值，
    /// 但显式写成 <c>"lockScreen": null</c> 时会被置空，这里统一回退，避免渲染层拿到空模型。
    /// </summary>
    private static void Normalize(Settings settings)
    {
        settings.Camera ??= new CameraSettings();
        settings.Detection ??= new DetectionSettings();
        settings.Identity ??= new IdentitySettings();
        settings.Lock ??= new LockSettings();
        settings.Lock.EscapeSequence ??= new LockSettings().EscapeSequence;
        settings.Pause ??= new PauseSettings();
        settings.Startup ??= new StartupSettings();
        settings.UiLanguage ??= string.Empty;
        settings.Logging ??= new LoggingSettings();
        settings.LockScreen ??= LockScreenLayout.Default();
        settings.LockScreen.Components ??= new List<LockScreenComponent>();
        // 旧 settings.json 只有 lockScreen：迁移成第一套配置，并让 LockScreen 始终指向激活配置的 Layout。
        LockScreenProfileManager.Ensure(settings);
    }

    public void Save(Settings settings)
    {
        System.IO.Directory.CreateDirectory(Directory);
        // 先写临时文件再原子替换，避免写到一半断电 / 崩溃留下半截 JSON（那会触发上面的安全态）。
        var temp = Path + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json));
            File.Move(temp, Path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                // 临时文件删不掉不影响已完成的保存
            }
        }
    }
}
