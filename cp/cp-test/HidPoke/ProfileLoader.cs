// ProfileLoader —— 虚拟鼠标 profile 的加载策略
//
// 为什么要这么做：HIDMaestro 的 344 个 profile 全部内嵌在 HIDMaestro.Core.dll 里，
// LoadDefaultProfiles() 要把它们逐个解析一遍（本机实测 ~250ms），而 HidPoke 每次点击
// 只用一个鼠标 profile。Absentia 设置页会把用户选中的那一个按原始字节导出到
// %ProgramData%\Absentia\hid-profiles，这里优先用 LoadProfilesFromDirectory 只加载它
// （实测 ~6ms），目录里没有可用文件或找不到该 id 时再回退 LoadDefaultProfiles。
using System.Diagnostics;
using System.Text.Json;
using HIDMaestro;

namespace HidPoke;

/// <summary>一次 profile 加载的结果，带耗时和来源，便于日志与回归对比。</summary>
internal sealed record ProfileLoadResult(HMProfile Profile, string ProfileId, string Source, double ElapsedMs);

internal static class ProfileLoader
{
    /// <summary>默认虚拟鼠标 profile（与 Absentia 设置里的默认值一致）。</summary>
    public const string DefaultProfileId = "logitech-g502-hero";

    /// <summary>指定 profile id 的环境变量（命令行 --profile 优先）。</summary>
    public const string ProfileIdEnv = "ABSENTIA_HID_PROFILE";

    /// <summary>覆盖导出目录的环境变量（排查用）。</summary>
    public const string ProfilesDirEnv = "ABSENTIA_HID_PROFILES";

    /// <summary>覆盖 settings.json 路径的环境变量（排查用）。</summary>
    public const string SettingsPathEnv = "ABSENTIA_SETTINGS";

    private const string SettingsKey = "hidMouseProfile";

    /// <summary>导出目录：%ProgramData%\Absentia\hid-profiles（与 Absentia 其它机器级数据同处）。</summary>
    public static string ProfilesDirectory
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable(ProfilesDirEnv);
            return string.IsNullOrWhiteSpace(overridden)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Absentia",
                    "hid-profiles")
                : overridden;
        }
    }

    /// <summary>导出目录里待加载的 profile 文件（HidPoke 会全部加载）。</summary>
    public static IReadOnlyList<string> ExportedFiles()
    {
        try
        {
            var dir = ProfilesDirectory;
            if (!Directory.Exists(dir))
                return [];

            var files = Directory.GetFiles(dir, "*.json");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            return files;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// 解析用哪个 profile id。优先级：
    /// 命令行 <c>--profile=&lt;id&gt;</c> → 环境变量 → <c>settings.json</c> 的
    /// <c>lock.hidMouseProfile</c> → 导出目录里唯一的那个 json 的 id → 默认值。
    /// （HidPoke 可能以 SYSTEM 身份在安全桌面上跑，那时 %LOCALAPPDATA% 指向 systemprofile，
    /// 因此还有「目录里唯一 json」这一层兜底。）
    /// </summary>
    public static (string Id, string Origin) ResolveProfileId(string[] args)
    {
        if (TryFlagValue(args, "--profile", out var fromArgs))
            return (fromArgs, "命令行 --profile");

        var env = Environment.GetEnvironmentVariable(ProfileIdEnv);
        if (!string.IsNullOrWhiteSpace(env))
            return (env.Trim(), "环境变量 " + ProfileIdEnv);

        foreach (var settings in SettingsPaths())
        {
            if (TryReadSettingsProfileId(settings, out var id))
                return (id, "settings.json (" + settings + ")");
        }

        var files = ExportedFiles();
        if (files.Count == 1 && TryReadJsonId(files[0]) is { } only)
            return (only, "导出目录里唯一的 json");

        return (DefaultProfileId, "默认值");
    }

    /// <summary>
    /// 优先从导出目录只加载选中的那个 profile；不满足条件时回退内嵌目录。
    /// 两个分支都会打印 <c>[time] Load... = Xms</c>，方便对比优化前后。
    /// </summary>
    public static ProfileLoadResult Load(HMContext ctx, string profileId)
    {
        var dir = ProfilesDirectory;
        var files = ExportedFiles();

        if (files.Count > 0)
        {
            var start = Stopwatch.GetTimestamp();
            var loaded = -1;
            try
            {
                loaded = ctx.LoadProfilesFromDirectory(dir);
            }
            catch (Exception ex)
            {
                Program.Say($"[warn] LoadProfilesFromDirectory 失败（{ex.GetType().Name}: {ex.Message}），回退内嵌目录");
            }

            if (loaded >= 0)
            {
                var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Program.Say($"[time] LoadProfilesFromDirectory = {ms:F1}ms (dir={dir}, profiles={loaded})");

                var profile = ctx.GetProfile(profileId);
                if (profile is not null)
                    return new ProfileLoadResult(profile, profileId, "directory", ms);

                Program.Say($"[warn] 导出目录里没有 {profileId}，回退 LoadDefaultProfiles");
            }
        }
        else
        {
            Program.Say($"[warn] 导出目录里没有 profile 文件（{dir}），回退 LoadDefaultProfiles");
        }

        var t0 = Stopwatch.GetTimestamp();
        var count = ctx.LoadDefaultProfiles();
        var elapsed = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        Program.Say($"[time] LoadDefaultProfiles = {elapsed:F1}ms (profiles={count})");

        var found = ctx.GetProfile(profileId)
            ?? throw new InvalidOperationException($"找不到鼠标配置 {profileId}");
        return new ProfileLoadResult(found, profileId, "embedded", elapsed);
    }

    /// <summary>读 profile json 的 id 字段（只解析需要的那点内容）。</summary>
    public static string? TryReadJsonId(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> SettingsPaths()
    {
        var overridden = Environment.GetEnvironmentVariable(SettingsPathEnv);
        if (!string.IsNullOrWhiteSpace(overridden))
            yield return overridden;

        // Absentia.App 的数据目录：%LOCALAPPDATA%Absentiasettings.json
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Absentia",
            "settings.json");

        // 机器级兜底（以 SYSTEM 身份运行时用得上）
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Absentia",
            "settings.json");
    }

    private static bool TryReadSettingsProfileId(string path, out string id)
    {
        id = string.Empty;
        try
        {
            if (!File.Exists(path))
                return false;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("lock", out var lockNode) || lockNode.ValueKind != JsonValueKind.Object)
                return false;

            if (!lockNode.TryGetProperty(SettingsKey, out var node) || node.ValueKind != JsonValueKind.String)
                return false;

            var value = node.GetString();
            if (string.IsNullOrWhiteSpace(value))
                return false;

            id = value.Trim();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryFlagValue(string[] args, string flag, out string value)
    {
        value = string.Empty;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.StartsWith(flag + "=", StringComparison.Ordinal))
            {
                var inline = arg[(flag.Length + 1)..].Trim();
                if (inline.Length == 0)
                    return false;
                value = inline;
                return true;
            }

            if (!string.Equals(arg, flag, StringComparison.Ordinal))
                continue;

            if (i + 1 >= args.Length)
                return false;

            var next = args[i + 1].Trim();
            if (next.Length == 0)
                return false;
            value = next;
            return true;
        }

        return false;
    }
}
