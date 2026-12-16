using System.Text;
using System.Text.Json;

using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>
/// 一款视频壁纸的来源：
/// <list type="bullet">
/// <item><see cref="Workshop"/>：扫描 <c>steamapps\workshop\content\431960\*\project.json</c> 得到，
/// 内容就是 <c>type = "video"</c> 的壁纸自己的 mp4；</item>
/// <item><see cref="PrerenderedMpkg"/>：用户手动导入的 <c>.mpkg</c>（WE 移动端把 Scene 场景壁纸
/// 预渲染成视频后导出），视频从解包缓存里播放。WE 不支持自动导出，所以只能手动导入。</item>
/// </list>
/// </summary>
public enum WallpaperEngineVideoSource
{
    /// <summary>workshop 里的 WE 视频壁纸（默认值，等于加导入功能之前的所有条目）。</summary>
    Workshop = 0,

    /// <summary>从 mpkg 解包出来的「预渲染」视频（场景壁纸的录像）。</summary>
    PrerenderedMpkg = 1,
}

/// <summary>
/// 一款可以直接播放的 Wallpaper Engine 视频壁纸（<c>project.json</c> 里 <c>type = "video"</c>）。
/// <para>
/// 为什么只收 video 类型：<c>type = "Scene"</c> 的壁纸是把 <c>scene.pkg</c> 交给 WE 自己的引擎渲染的
/// （shader + 3D 模型 + 纹理），外部无法复现；而 video 类型的内容就是一个 mp4，
/// 交给系统的 Media Foundation（WPF 的 MediaElement）就能原样播出来 —— 锁屏上真正动态，且不依赖
/// Windows.Graphics.Capture（捕获在锁屏 / 安全桌面上会停摆）。
/// </para>
/// </summary>
public sealed class WallpaperEngineVideo
{
    /// <summary>workshop 目录名（壁纸 id，例如 <c>3790716675</c>）；导入的条目用 mpkg 文件名去扩展名。</summary>
    public string WorkshopId { get; init; } = string.Empty;

    /// <summary>这一条从哪来：扫描 workshop 得到的「WE 视频」，还是手动导入的 mpkg 预渲染视频。</summary>
    public WallpaperEngineVideoSource Source { get; init; } = WallpaperEngineVideoSource.Workshop;

    /// <summary>导入来源的 mpkg 绝对路径；扫描出来的条目为 null。用来提示用户「这条是从哪个包来的」。</summary>
    public string? MpkgPath { get; init; }

    /// <summary>列表卡片上区分来源的标签：「WE 视频」/「预渲染（mpkg）」。</summary>
    public string SourceLabel => Source == WallpaperEngineVideoSource.PrerenderedMpkg
        ? CoreLoc.Get("weScanner.source.prerendered", "预渲染（mpkg）")
        : CoreLoc.Get("weScanner.source.workshop", "WE 视频");

    /// <summary>显示标题：优先 <c>project.json</c> 的 <c>title</c>，为空时退到视频文件名。</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>视频文件绝对路径（只有文件确实存在才会出现在扫描结果里）。</summary>
    public string VideoPath { get; init; } = string.Empty;

    /// <summary>预览图绝对路径（jpg / gif / png）；没有可用预览图时为 null。</summary>
    public string? PreviewPath { get; init; }

    /// <summary>壁纸项目目录（<c>project.json</c> 所在目录）。</summary>
    public string ProjectDirectory { get; init; } = string.Empty;

    /// <summary>
    /// 视频的真实显示宽度（像素），从 mp4 的 <c>tkhd</c> 里读（见 <see cref="Mp4VideoSize"/>）。
    /// 读不出来（webm / mkv / 文件损坏 / 非 mp4）时为 0。
    /// <para>
    /// 为什么需要：WE 的 <c>preview.gif</c> / <c>preview.jpg</c> 是**正方形缩略图**
    /// （本机实测 192×192、800×800），只有知道视频真实宽高，选择器才能标注比例、
    /// 编辑器画布才能按真实比例摆预览。
    /// </para>
    /// </summary>
    public int Width { get; init; }

    /// <summary>视频的真实显示高度（像素）；读不出来时为 0（与 <see cref="Width"/> 同进退）。</summary>
    public int Height { get; init; }

    /// <summary>是否读到了真实的像素尺寸。</summary>
    public bool HasSize => VideoAspectRatio.IsKnown(Width, Height);

    /// <summary>「3840×2160 · 16:9」；读不到尺寸时是「尺寸未知」（选择器卡片直接绑它）。</summary>
    public string AspectText => VideoAspectRatio.ToLabel(Width, Height);

    /// <summary>是否有可用预览图（排序的第一关键字）。</summary>
    public bool HasPreview => !string.IsNullOrEmpty(PreviewPath);

    /// <summary>视频文件名（编辑器里用作一句话摘要）。</summary>
    public string FileName => Path.GetFileName(VideoPath);
}

/// <summary>
/// 扫描 <c>steamapps\workshop\content\431960\*\project.json</c>，挑出所有 video 类型的壁纸。
/// <para>
/// 健壮性要求（也是单测的重点）：<c>project.json</c> 缺失 / 损坏 / 非 UTF-8、视频文件不存在、
/// 预览图不存在，都不能让扫描抛异常。具体策略：
/// </para>
/// <list type="bullet">
/// <item>项目目录里没有 <c>project.json</c> → 静默跳过（本机 497 个目录里有 44 个如此，属正常）；</item>
/// <item>JSON 损坏 / 编码不是 UTF-8（也没有 BOM 表明是 UTF-16）→ 跳过并打一条 warn；</item>
/// <item><c>type</c> 不是 video（Scene / Web / 空）→ 跳过；</item>
/// <item>视频文件不存在 / 路径非法 → 跳过（选了也只会黑屏）；</item>
/// <item>预览图不存在 → **只跳过预览图**，条目保留、<see cref="WallpaperEngineVideo.PreviewPath"/>
/// 为 null（排序里排在最后，这也是「按是否有预览图排序」有意义的前提）；</item>
/// <item>视频宽高解析失败（webm / mkv / 文件头损坏）→ 条目保留，<see cref="WallpaperEngineVideo.Width"/>
/// 与 <see cref="WallpaperEngineVideo.Height"/> 为 0，界面上标「尺寸未知」，画布按画布比例预览。</item>
/// </list>
/// </summary>
public static class WallpaperEngineVideoScanner
{
    /// <summary>WE 用来表示「可以当视频播的壁纸」的那个 type 值（大小写不敏感）。</summary>
    public const string VideoProjectType = "video";

    /// <summary>没有 <c>preview</c> 字段 / 指向的文件不存在时，按这个顺序在同一目录里找预览图。</summary>
    public static readonly IReadOnlyList<string> PreviewFileNames =
        new[] { "preview.gif", "preview.jpg", "preview.jpeg", "preview.png" };

    /// <summary>按 <see cref="WallpaperEngineLocation"/> 扫描；位置为空 / 没找到内容目录时返回空列表。</summary>
    public static IReadOnlyList<WallpaperEngineVideo> Scan(WallpaperEngineLocation? location) =>
        Scan(location?.WorkshopContentRoot);

    /// <summary>按 workshop 内容目录扫描。目录不存在、无权限、枚举中断都只返回已读到的结果。</summary>
    public static IReadOnlyList<WallpaperEngineVideo> Scan(string? workshopContentRoot)
    {
        var videos = new List<WallpaperEngineVideo>();
        if (string.IsNullOrWhiteSpace(workshopContentRoot))
            return videos;

        string root;
        string[] directories;
        try
        {
            root = Path.GetFullPath(workshopContentRoot.Trim());
            if (!Directory.Exists(root))
                return videos;

            directories = Directory.GetDirectories(root);
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            Log.Warn($"Wallpaper Engine 壁纸目录枚举失败：{workshopContentRoot} - {ex.Message}");
            return videos;
        }

        foreach (var directory in directories)
        {
            var video = TryReadProject(directory);
            if (video is not null)
                videos.Add(video);
        }

        return Sort(videos);
    }

    /// <summary>
    /// 读单个壁纸项目；不是可用的视频壁纸时返回 null（不抛异常）。
    /// 公开出来是为了让单测能直接喂一个临时目录，不必搭整棵 workshop 目录树。
    /// </summary>
    public static WallpaperEngineVideo? TryReadProject(string? projectDirectory)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory))
            return null;

        string directory;
        try
        {
            directory = Path.GetFullPath(projectDirectory.Trim());
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return null;
        }

        var projectPath = Path.Combine(directory, "project.json");
        if (!File.Exists(projectPath))
            return null;

        var text = ReadProjectText(projectPath);
        if (text is null)
            return null;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            Log.Warn($"Wallpaper Engine 壁纸 project.json 解析失败，已跳过：{projectPath} - {ex.Message}");
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var type = ReadString(root, "type");
            if (!string.Equals(type?.Trim(), VideoProjectType, StringComparison.OrdinalIgnoreCase))
                return null;

            var file = ReadString(root, "file")?.Trim();
            if (string.IsNullOrEmpty(file))
            {
                Log.Warn($"Wallpaper Engine 视频壁纸没有 file 字段，已跳过：{projectPath}");
                return null;
            }

            var videoPath = ResolveExistingFile(directory, file);
            if (videoPath is null)
            {
                Log.Warn($"Wallpaper Engine 视频壁纸的视频文件不存在，已跳过：{projectPath} -> {file}");
                return null;
            }

            var workshopId = Path.GetFileName(directory.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var previewPath = ResolvePreview(directory, ReadString(root, "preview"));

            var title = ReadString(root, "title")?.Trim();
            if (string.IsNullOrEmpty(title))
                title = Path.GetFileNameWithoutExtension(videoPath);
            if (string.IsNullOrEmpty(title))
                title = workshopId;

            // 只读 mp4 头（moov → trak → tkhd），不解码；读不到就是「尺寸未知」，不影响条目本身
            Mp4VideoSize.TryRead(videoPath, out var width, out var height);

            return new WallpaperEngineVideo
            {
                WorkshopId = workshopId,
                Title = title,
                VideoPath = videoPath,
                PreviewPath = previewPath,
                ProjectDirectory = directory,
                Width = width,
                Height = height,
            };
        }
    }

    /// <summary>排序：有预览图的在前，然后按标题（忽略大小写），最后用 workshop id 保证稳定。</summary>
    public static IReadOnlyList<WallpaperEngineVideo> Sort(IEnumerable<WallpaperEngineVideo> videos) =>
        videos.OrderByDescending(video => video.HasPreview)
              .ThenBy(video => video.Title, StringComparer.OrdinalIgnoreCase)
              .ThenBy(video => video.WorkshopId, StringComparer.Ordinal)
              .ToList();

    // ---------------- 内部 ----------------

    /// <summary>按 BOM 判断编码后解码；既不是 UTF-8（无 BOM）也没有 UTF-16 BOM 时返回 null。</summary>
    private static string? ReadProjectText(string projectPath)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(projectPath);
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            Log.Warn($"Wallpaper Engine 壁纸 project.json 读取失败，已跳过：{projectPath} - {ex.Message}");
            return null;
        }

        if (bytes.Length == 0)
            return null;

        try
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                    .GetString(bytes, 3, bytes.Length - 3);

            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);

            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or ArgumentException)
        {
            Log.Warn($"Wallpaper Engine 壁纸 project.json 不是 UTF-8 编码，已跳过：{projectPath}");
            return null;
        }
    }

    private static string? ReadString(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;

            return property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()
                : null;
        }

        return null;
    }

    private static string? ResolveExistingFile(string directory, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;

        try
        {
            // project.json 里的 file 可能带子目录（"clips/a.mp4"），也可能带正斜杠
            var combined = Path.Combine(directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
            var full = Path.GetFullPath(combined);
            return File.Exists(full) ? full : null;
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// 预览图：先认 <c>project.json</c> 的 <c>preview</c>；没有或指向的文件不存在时，
    /// 在同一目录里按 <see cref="PreviewFileNames"/> 找（gif 是动态预览，WPF 的 Image 只画第一帧，够当缩略图）。
    /// </summary>
    private static string? ResolvePreview(string directory, string? previewField)
    {
        var declared = ResolveExistingFile(directory, previewField);
        if (declared is not null)
            return declared;

        foreach (var name in PreviewFileNames)
        {
            var candidate = ResolveExistingFile(directory, name);
            if (candidate is not null)
                return candidate;
        }

        return null;
    }

    private static bool IsRecoverable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or PathTooLongException or System.Security.SecurityException;
}
