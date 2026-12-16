using System.Text;
using System.Text.Json;

using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>
/// Wallpaper Engine 的安装位置：安装目录、workshop 壁纸内容目录、config.json 路径。
/// 定位逻辑与扫描逻辑分开，是因为「找不到」也要给用户一句能照着改的说明
/// （见 <see cref="Problem"/> 与 <see cref="SearchedDirectories"/>），而不是只返回 null。
/// </summary>
public sealed class WallpaperEngineLocation
{
    /// <summary>是否找到了具备扫描价值的位置（安装目录或 workshop 内容目录）。</summary>
    public bool Found { get; init; }

    /// <summary>
    /// <c>...\steamapps\common\wallpaper_engine</c>。可能为 null：只找到了 workshop 内容目录、
    /// 用户手动指了内容目录时就是这种情况。
    /// </summary>
    public string? InstallDirectory { get; init; }

    /// <summary><c>...\steamapps\workshop\content\431960</c>（扫描入口）。</summary>
    public string? WorkshopContentRoot { get; init; }

    /// <summary>WE 的 <c>config.json</c> 路径（读到了才非空）。</summary>
    public string? ConfigPath { get; init; }

    /// <summary>定位失败 / 找到了安装但没找到 workshop 目录时的一句中文说明；一切正常时为空串。</summary>
    public string Problem { get; init; } = string.Empty;

    /// <summary>这次定位检查过哪些目录（空状态界面原样展示前几条，方便用户自己核对）。</summary>
    public IReadOnlyList<string> SearchedDirectories { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 反推 Wallpaper Engine 的安装目录与 workshop 内容目录。
/// <para>
/// 主路径：找到 <c>wallpaper_engine\config.json</c> → 读其中的 <c>?installdirectory</c>
/// → 由 <c>steamapps\common\wallpaper_engine</c> 上两级得到 <c>steamapps</c>
/// → 拼出 <c>steamapps\workshop\content\431960</c>。
/// </para>
/// <para>
/// 不读注册表（Core 不引 NuGet、也不该为了一个路径去碰注册表）：
/// 候选位置是「Steam 默认安装位置 + 每块固定磁盘上的常见库目录」，命中 config.json 即可。
/// 用户也可以显式传入安装目录 / workshop 内容目录 / config.json 路径。
/// </para>
/// </summary>
public static class WallpaperEngineLocator
{
    /// <summary>Wallpaper Engine 的 Steam AppId（workshop 内容目录名）。</summary>
    public const string AppId = "431960";

    /// <summary>workshop 内容目录相对 <c>steamapps</c> 的路径。</summary>
    public const string WorkshopContentRelativePath = @"workshop\content\431960";

    /// <summary>config.json 里记录安装目录的键名（WE 自己写的前缀就是这个问号）。</summary>
    public const string InstallDirectoryKey = "?installdirectory";

    /// <summary>
    /// 解析 WE 位置。<paramref name="explicitPath"/> 可以是安装目录、workshop 内容目录
    /// 或 config.json 路径；给了且有效就用它，否则按常见安装位置逐个探测。
    /// </summary>
    public static WallpaperEngineLocation Resolve(string? explicitPath = null)
    {
        var searched = new List<string>();

        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var explicitValue = explicitPath.Trim();
            AddSearched(searched, explicitValue);

            var explicitLocation = FromPath(explicitValue, searched);
            if (explicitLocation is not null)
                return explicitLocation;
        }

        foreach (var candidate in CandidateInstallDirectories())
        {
            // 候选就算不存在也记进 searched：空状态界面要能告诉用户「我到底找过哪些地方」
            AddSearched(searched, candidate);

            var location = FromPath(candidate, searched);
            if (location is not null)
                return location;
        }

        return new WallpaperEngineLocation
        {
            Found = false,
            Problem = searched.Count == 0
                ? CoreLoc.Get("weLocator.notFoundNoCandidates", "没有找到 Wallpaper Engine：没能枚举到任何可探测的安装位置。")
                : CoreLoc.Format("weLocator.notFoundWithCountFormat", "没有找到 Wallpaper Engine：已检查 {0} 个常见安装位置（见下方列表）。", searched.Count),
            SearchedDirectories = searched,
        };
    }

    /// <summary>
    /// 由安装目录推出 workshop 内容目录：<c>&lt;steamapps&gt;\common\wallpaper_engine</c>
    /// → <c>&lt;steamapps&gt;\workshop\content\431960</c>。路径非法时返回 null。
    /// </summary>
    public static string? DeriveWorkshopContentRoot(string? installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
            return null;

        try
        {
            var full = Path.GetFullPath(installDirectory.Trim());
            // common\wallpaper_engine 的上两级就是 steamapps
            var steamApps = Path.GetDirectoryName(Path.GetDirectoryName(full));
            if (string.IsNullOrEmpty(steamApps))
                return null;

            return Path.GetFullPath(Path.Combine(steamApps, WorkshopContentRelativePath));
        }
        catch (Exception ex) when (IsPathFailure(ex))
        {
            return null;
        }
    }

    /// <summary>读 config.json 里的 <c>?installdirectory</c>；读不到 / 不是字符串时返回 null。</summary>
    public static string? ReadInstallDirectoryFromConfig(string? configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath))
            return null;

        string text;
        try
        {
            if (!File.Exists(configPath))
                return null;
            text = File.ReadAllText(configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        // config.json 的编码由 WE 保证（UTF-8），解析失败按「没读到」处理
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, InstallDirectoryKey, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (property.Value.ValueKind != JsonValueKind.String)
                    return null;

                var value = property.Value.GetString()?.Trim();
                if (string.IsNullOrEmpty(value))
                    return null;

                // WE 写的是正斜杠（D:/SteamLibrary/...），统一成 Windows 分隔符
                return value.Replace('/', '\\');
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    /// <summary>常见安装目录候选（Steam 默认位置 + 每块固定磁盘上的常见库目录）。</summary>
    public static IReadOnlyList<string> CandidateInstallDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        void Add(string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                return;

            string full;
            try
            {
                full = Path.GetFullPath(directory);
            }
            catch (Exception ex) when (IsPathFailure(ex))
            {
                return;
            }

            if (seen.Add(full))
                result.Add(full);
        }

        // 1) Steam 默认安装位置（Program Files / Program Files (x86)）
        foreach (var programFiles in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                 })
        {
            Add(Combine(programFiles, "Steam", "steamapps", "common", "wallpaper_engine"));
        }

        // 2) 每块固定磁盘上的常见库目录（本机是 D:\SteamLibrary）
        foreach (var driveRoot in FixedDriveRoots())
        {
            Add(Combine(driveRoot, "SteamLibrary", "steamapps", "common", "wallpaper_engine"));
            Add(Combine(driveRoot, "Steam", "steamapps", "common", "wallpaper_engine"));
            Add(Combine(driveRoot, "SteamLibrary2", "steamapps", "common", "wallpaper_engine"));
            Add(Combine(driveRoot, "Games", "SteamLibrary", "steamapps", "common", "wallpaper_engine"));
        }

        return result;
    }

    /// <summary>
    /// 把一个路径归类成 WE 位置：支持安装目录、workshop 内容目录、config.json 文件三种写法。
    /// 不在候选清单里也能用（用户手填路径走的就是这条路）。
    /// <paramref name="searched"/> 已由调用方登记过这条路径，这里只把它带进结果。
    /// </summary>
    private static WallpaperEngineLocation? FromPath(string path, List<string> searched)
    {
        try
        {
            string? installDirectory = null;
            string? workshopRoot = null;
            string? configPath = null;

            if (File.Exists(path))
            {
                if (!string.Equals(Path.GetFileName(path), "config.json", StringComparison.OrdinalIgnoreCase))
                    return null;

                configPath = Path.GetFullPath(path);
                installDirectory = Path.GetDirectoryName(configPath);
            }
            else if (Directory.Exists(path))
            {
                var full = Path.GetFullPath(path);
                if (LooksLikeWorkshopContentRoot(full))
                {
                    workshopRoot = full;
                    // <steamapps>\workshop\content\431960 上三级就是 <steamapps>
                    installDirectory = Path.GetFullPath(Path.Combine(full, "..", "..", "..", "common", "wallpaper_engine"));
                }
                else
                {
                    installDirectory = full;
                }

                var sibling = Path.Combine(full, "config.json");
                if (File.Exists(sibling))
                    configPath = sibling;
            }
            else
            {
                return null;
            }

            // config.json 里的 installdirectory 是 WE 自己记的，比「路径长得像安装目录」更权威
            var configuredInstall = ReadInstallDirectoryFromConfig(configPath);
            if (!string.IsNullOrWhiteSpace(configuredInstall) && Directory.Exists(configuredInstall))
                installDirectory = configuredInstall;

            if (workshopRoot is null && installDirectory is not null)
                workshopRoot = DeriveWorkshopContentRoot(installDirectory);

            if (installDirectory is not null && !Directory.Exists(installDirectory))
                installDirectory = null;

            var workshopExists = workshopRoot is not null && Directory.Exists(workshopRoot);
            var installExists = installDirectory is not null;

            if (!workshopExists && !installExists)
                return null;

            var problem = string.Empty;
            if (!workshopExists)
            {
                problem = installDirectory is null
                    ? CoreLoc.Get("weLocator.foundNoWorkshop", "找到了 Wallpaper Engine 的 config.json，但推不出 workshop 内容目录。")
                    : CoreLoc.Format("weLocator.foundNoWorkshopAtFormat", "找到了 Wallpaper Engine 安装目录（{0}），但同级没有 workshop 内容目录。", installDirectory);
            }

            return new WallpaperEngineLocation
            {
                Found = true,
                InstallDirectory = installDirectory,
                WorkshopContentRoot = workshopExists ? workshopRoot : null,
                ConfigPath = configPath,
                Problem = problem,
                SearchedDirectories = [.. searched],
            };
        }
        catch (Exception ex) when (IsPathFailure(ex))
        {
            return null;
        }
    }

    /// <summary>把一条探测过的路径记进列表（去重、忽略大小写）。</summary>
    private static void AddSearched(List<string> searched, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (!searched.Contains(path, StringComparer.OrdinalIgnoreCase))
            searched.Add(path);
    }

    private static bool LooksLikeWorkshopContentRoot(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.EndsWith(Path.Combine("content", AppId), StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("content\\" + AppId, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> FixedDriveRoots()
    {
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (IOException)
        {
            yield break;
        }

        foreach (var drive in drives)
        {
            bool usable;
            try
            {
                usable = drive.DriveType == DriveType.Fixed && drive.IsReady;
            }
            catch (IOException)
            {
                usable = false;
            }

            if (usable)
                yield return drive.RootDirectory.FullName;
        }
    }

    private static string? Combine(string? root, params string[] parts)
    {
        if (string.IsNullOrWhiteSpace(root))
            return null;

        try
        {
            return Path.Combine([root, .. parts]);
        }
        catch (Exception ex) when (IsPathFailure(ex))
        {
            return null;
        }
    }

    private static bool IsPathFailure(Exception ex) =>
        ex is ArgumentException or NotSupportedException or PathTooLongException
            or IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
