using System.Text;
using System.Text.Json;

using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>从 mpkg 导入一次的结果：成功时带一个「预渲染（mpkg）」条目，失败时带一句给人看的中文原因。</summary>
public sealed class MpkgImportResult
{
    /// <summary>是否导入成功（成功即视频已经在缓存里、可以直接播）。</summary>
    public bool Success { get; init; }

    /// <summary>失败原因（成功时为空字符串）。</summary>
    public string Error { get; init; } = string.Empty;

    /// <summary>导入出来的条目；失败时为 null。</summary>
    public WallpaperEngineVideo? Video { get; init; }

    /// <summary>这次是否直接命中缓存（没有重新解包）。</summary>
    public bool FromCache { get; init; }

    public static MpkgImportResult Fail(string error) =>
        new() { Success = false, Error = string.IsNullOrWhiteSpace(error) ? CoreLoc.Get("mpkg.importFailed", "导入 mpkg 失败") : error };

    public static MpkgImportResult Ok(WallpaperEngineVideo video, bool fromCache) =>
        new() { Success = true, Video = video, FromCache = fromCache };
}

/// <summary>
/// 把用户手动导出的 WE <c>.mpkg</c> 变成「可以直接播的视频壁纸」。
/// <para>
/// 流程：解析 mpkg（<see cref="MpkgReader"/>）→ 找 <c>wallpaper.mp4</c>（没有就明确报错）→
/// 按 <see cref="WeVideoCache"/> 的新鲜度规则决定是否解包 → 从 <c>project.json</c> 读标题 →
/// 顺带把 <c>preview.jpg</c> 也解到同一目录（编辑器画布要用预览图，且渲染层按「视频同目录找
/// preview.*」的既有规则就能直接找到它）。
/// </para>
/// <para>
/// 约定：**不抛异常**。所有失败都翻译成 <see cref="MpkgImportResult.Fail"/>，文案直接显示在
/// 选择器对话框里（用户拖进来的可能根本不是 mpkg）。
/// </para>
/// </summary>
public static class WallpaperEngineMpkgImporter
{
    /// <summary>mpkg 里能直接播的那个视频条目名。</summary>
    public const string VideoEntryName = WeVideoCache.VideoFileName;

    /// <summary>标题来源条目名。</summary>
    public const string ProjectEntryName = "project.json";

    /// <summary>project.json 的读取上限（防御坏文件里一个荒唐的大小）。</summary>
    public const long MaxProjectBytes = 4L * 1024 * 1024;

    /// <summary>预览图条目名（按优先级）。解到缓存目录里，编辑器画布与选择器缩略图都能用。</summary>
    public static readonly IReadOnlyList<string> PreviewEntryNames =
        new[] { "preview.jpg", "preview.png", "preview.jpeg", "preview.gif" };

    /// <summary>预览图条目的解包上限（再大就不值得为一张缩略图写盘）。</summary>
    public const long MaxPreviewBytes = 32L * 1024 * 1024;

    /// <summary>
    /// 导入一个 mpkg：解析 → （必要时）解包到缓存 → 返回条目。
    /// </summary>
    /// <param name="mpkgPath">用户选中的 mpkg 路径。</param>
    /// <param name="cacheRoot">缓存根（null = <see cref="WeVideoCache.DefaultRoot"/>）；单测用它指到临时目录。</param>
    /// <param name="progress">解包进度 0~1（可选）；由调用方决定是否切回 UI 线程。</param>
    public static MpkgImportResult Import(string? mpkgPath, string? cacheRoot = null, IProgress<double>? progress = null)
    {
        var read = MpkgReader.Open(mpkgPath);
        if (!read.Success || read.Archive is null)
            return MpkgImportResult.Fail(read.Error);

        var archive = read.Archive;

        if (archive.Find(VideoEntryName) is null)
        {
            var names = archive.Entries.Count == 0
                ? CoreLoc.Get("mpkg.emptyPackage", "空包")
                : string.Join(CoreLoc.Get("mpkg.nameSeparator", "、"), archive.Entries.Select(entry => entry.Name));
            return MpkgImportResult.Fail(
                CoreLoc.Format("mpkg.noWallpaperFormat", "这个 mpkg 里没有 wallpaper.mp4（包内只有：{0}）。", names)
                + CoreLoc.Get("mpkg.noWallpaperDetail", "WE 只有在移动端把场景壁纸「预渲染为视频」再导出时，包里才会带这个文件。"));
        }

        if (!WeVideoCache.TryCreateKey(archive.Path, out var key, out var keyError) || key is null)
            return MpkgImportResult.Fail(keyError);

        var videoPath = WeVideoCache.VideoPathFor(archive.Path, cacheRoot);
        var fromCache = WeVideoCache.IsFresh(key, cacheRoot);

        string? previewFileName;
        long videoSize;

        if (fromCache)
        {
            var metadata = WeVideoCache.ReadMetadata(archive.Path, cacheRoot);
            videoSize = metadata?.VideoSize ?? 0;
            previewFileName = metadata?.PreviewFileName;
        }
        else
        {
            var directory = Path.GetDirectoryName(videoPath);
            if (string.IsNullOrEmpty(directory))
                return MpkgImportResult.Fail(CoreLoc.Get("mpkg.invalidCachePathPrefix", "解包缓存路径不合法：") + videoPath);

            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
            {
                return MpkgImportResult.Fail(CoreLoc.Get("mpkg.createCacheDirFailedPrefix", "创建解包缓存目录失败：") + ex.Message);
            }

            // 先作废旧标记：解到一半失败时，下一次不会误判成「缓存是新鲜的」
            WeVideoCache.Invalidate(archive.Path, cacheRoot);

            var extracted = archive.Extract(VideoEntryName, videoPath, progress);
            if (!extracted.Success)
                return MpkgImportResult.Fail(extracted.Error);

            try
            {
                videoSize = new FileInfo(videoPath).Length;
            }
            catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
            {
                return MpkgImportResult.Fail(CoreLoc.Get("mpkg.readExtractedVideoFailedPrefix", "解包后读不到视频文件：") + ex.Message);
            }

            if (videoSize <= 0)
                return MpkgImportResult.Fail(CoreLoc.Get("mpkg.emptyVideo", "解包出来的 wallpaper.mp4 是空文件"));

            previewFileName = ExtractPreview(archive, directory);
            WeVideoCache.WriteMetadata(key, videoSize, TryReadProjectTitle(archive) ?? string.Empty, previewFileName, cacheRoot);
        }

        // 标题：优先 mpkg 里的 project.json（每次导入都重新读，几 KB，比缓存标题可靠）
        var title = TryReadProjectTitle(archive);
        if (string.IsNullOrWhiteSpace(title))
            title = Path.GetFileNameWithoutExtension(archive.Path);
        if (string.IsNullOrWhiteSpace(title))
            title = WeVideoCache.FolderNameFor(archive.Path);

        var previewPath = ResolveCachedPreview(videoPath, previewFileName);
        Mp4VideoSize.TryRead(videoPath, out var width, out var height);

        return MpkgImportResult.Ok(
            new WallpaperEngineVideo
            {
                WorkshopId = WeVideoCache.FolderNameFor(archive.Path),
                Title = title,
                VideoPath = videoPath,
                PreviewPath = previewPath,
                ProjectDirectory = Path.GetDirectoryName(videoPath) ?? string.Empty,
                Width = width,
                Height = height,
                Source = WallpaperEngineVideoSource.PrerenderedMpkg,
                MpkgPath = archive.Path,
            },
            fromCache);
    }

    /// <summary>
    /// 扫描解包缓存里已经导入过的包（选择器重新打开时用）。
    /// 只认「元数据在 + 视频文件存在且大小对得上」的目录，坏 / 半截的缓存直接跳过。
    /// </summary>
    public static IReadOnlyList<WallpaperEngineVideo> ScanCache(string? cacheRoot = null)
    {
        var videos = new List<WallpaperEngineVideo>();

        string root;
        string[] directories;
        try
        {
            root = WeVideoCache.ResolveRoot(cacheRoot);
            if (!Directory.Exists(root))
                return videos;

            directories = Directory.GetDirectories(root);
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            Log.Warn("扫描 mpkg 解包缓存失败：" + ex.Message);
            return videos;
        }

        foreach (var directory in directories)
        {
            var metadata = WeVideoCache.ReadMetadataFile(Path.Combine(directory, WeVideoCache.MetadataFileName));
            if (metadata is null)
                continue;

            var videoPath = Path.Combine(directory, WeVideoCache.VideoFileName);

            try
            {
                var info = new FileInfo(videoPath);
                if (!info.Exists || info.Length != metadata.VideoSize)
                    continue;

                Mp4VideoSize.TryRead(videoPath, out var width, out var height);
                var title = string.IsNullOrWhiteSpace(metadata.Title)
                    ? Path.GetFileName(directory)
                    : metadata.Title;

                videos.Add(new WallpaperEngineVideo
                {
                    WorkshopId = Path.GetFileName(directory),
                    Title = title,
                    VideoPath = videoPath,
                    PreviewPath = ResolveCachedPreview(videoPath, metadata.PreviewFileName),
                    ProjectDirectory = directory,
                    Width = width,
                    Height = height,
                    Source = WallpaperEngineVideoSource.PrerenderedMpkg,
                    MpkgPath = metadata.Key.MpkgPath,
                });
            }
            catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
            {
                Log.Warn($"跳过损坏的 mpkg 缓存目录：{directory} - {ex.Message}");
            }
        }

        return WallpaperEngineVideoScanner.Sort(videos);
    }

    /// <summary>
    /// 读 mpkg 里 <c>project.json</c> 的 <c>title</c>（大小写不敏感、允许注释与尾逗号）。
    /// 条目不存在 / 不是 JSON / 没有 title / 读到的是空串 → null，由调用方退回文件名。
    /// </summary>
    public static string? TryReadProjectTitle(MpkgArchive? archive)
    {
        if (archive is null)
            return null;

        var bytes = archive.ReadEntryBytes(ProjectEntryName, MaxProjectBytes);
        if (bytes is null || bytes.Length == 0)
            return null;

        var text = DecodeText(bytes);
        if (text is null)
            return null;

        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            foreach (var property in root.EnumerateObject())
            {
                if (!string.Equals(property.Name, "title", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (property.Value.ValueKind != JsonValueKind.String)
                    return null;

                var title = property.Value.GetString()?.Trim();
                return string.IsNullOrEmpty(title) ? null : title;
            }

            return null;
        }
        catch (JsonException ex)
        {
            Log.Warn($"mpkg 里的 project.json 不是合法 JSON：{archive.Path} - {ex.Message}");
            return null;
        }
    }

    // ---------------- 内部 ----------------

    /// <summary>把 preview.* 解到缓存目录；没有任何可用预览图时返回 null（条目照样能用，只是没有缩略图）。</summary>
    private static string? ExtractPreview(MpkgArchive archive, string directory)
    {
        foreach (var name in PreviewEntryNames)
        {
            var entry = archive.Find(name);
            if (entry is null || entry.Size <= 0 || entry.Size > MaxPreviewBytes)
                continue;

            var destination = Path.Combine(directory, name);
            var result = archive.Extract(name, destination);
            if (result.Success)
                return name;

            Log.Warn($"mpkg 预览图解包失败：{archive.Path} -> {name} - {result.Error}");
        }

        return null;
    }

    /// <summary>缓存目录里的预览图：先用元数据记录的文件名，再按 WE 的常规文件名找。</summary>
    private static string? ResolveCachedPreview(string videoPath, string? declared)
    {
        string? directory;
        try
        {
            directory = Path.GetDirectoryName(videoPath);
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            return null;
        }

        if (string.IsNullOrEmpty(directory))
            return null;

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(declared))
            candidates.Add(declared.Trim());
        candidates.AddRange(WallpaperEngineVideoScanner.PreviewFileNames);

        foreach (var name in candidates)
        {
            try
            {
                var path = Path.Combine(directory, name);
                if (File.Exists(path))
                    return path;
            }
            catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>按 BOM 判断编码后解码 JSON；既不是 UTF-8（无 BOM）也没有 UTF-16 BOM 时返回 null。</summary>
    private static string? DecodeText(byte[] bytes)
    {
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
            return null;
        }
    }
}
