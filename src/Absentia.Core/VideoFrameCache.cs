using System.Text;
using System.Text.Json;

using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>
/// 抓帧缓存的「新鲜度」键：视频绝对路径 + 文件大小 + 最后写入时间（UTC Ticks）。
/// <para>
/// 为什么是这三项：同一个路径上的 <c>wallpaper.mp4</c> 可能被重新解包 / 被用户替换，
/// 只按路径判断会把旧帧当成新视频的画面。三项全匹配才算命中缓存，否则重新抓帧。
/// </para>
/// </summary>
public sealed record VideoFrameCacheKey(string VideoPath, long Size, long LastWriteUtcTicks)
{
    /// <summary>两个键是否指向同一份视频（路径按 Windows 习惯大小写不敏感）。</summary>
    public bool Matches(VideoFrameCacheKey? other) =>
        other is not null
        && string.Equals(VideoPath, other.VideoPath, StringComparison.OrdinalIgnoreCase)
        && Size == other.Size
        && LastWriteUtcTicks == other.LastWriteUtcTicks;
}

/// <summary>抓帧结果来自哪条路径（缓存 / ffmpeg / WPF MediaPlayer 兜底）。</summary>
public enum VideoFrameOrigin
{
    /// <summary>命中缓存，没有重新抓。</summary>
    Cache,

    /// <summary>由外部 ffmpeg 抓的帧。</summary>
    Ffmpeg,

    /// <summary>没有 ffmpeg，用 WPF <c>MediaPlayer</c> 抓的帧。</summary>
    MediaPlayer,

    /// <summary>两条路径都失败，没有可用的帧。</summary>
    Failed,
}

/// <summary><c>frame.json</c> 记录的内容：这个帧对应哪份视频、由谁抓的、画面多大。</summary>
public sealed record VideoFrameMetadata(
    VideoFrameCacheKey Key,
    VideoFrameOrigin Origin,
    int Width,
    int Height,
    long FrameSize);

/// <summary>
/// 从视频里抓出来的「真实画面帧」缓存：<c>%ProgramData%\Absentia\we-video-cache\&lt;视频所在目录名&gt;\frame.jpg</c>。
/// <para>
/// 为什么需要它：WE 的 <c>preview.gif</c> / <c>preview.jpg</c> 是**正方形缩略图**（本机实测 800×800），
/// 而视频是宽屏；拿方形缩略图当画面内容，用户根本看不出真实视频的哪一块会露在锁屏上。
/// 抓一帧真实画面存成 jpg 之后，画布预览与「画面位置」缩略图都按真实视频比例展示，
/// 白框盖住的位置就是锁屏上真正看得见的那一块。
/// </para>
/// <para>
/// 为什么放在 mpkg 解包缓存同一个子目录：mpkg 解出来的视频就在
/// <c>...\we-video-cache\&lt;mpkg 名&gt;\wallpaper.mp4</c>，把 <c>frame.jpg</c> 放在它旁边，
/// 视频与帧永远同生命周期，清缓存时一起被清掉，不会留下一堆孤儿帧。
/// </para>
/// <para>
/// 新鲜度：<c>frame.json</c> 里记录的「视频路径 + 大小 + 修改时间」与当前文件一致，
/// 且 <c>frame.jpg</c> 存在、字节数等于记录值，才算命中。任何一项对不上都重新抓帧，
/// 不会拿旧视频的画面冒充新壁纸。
/// </para>
/// </summary>
public static class VideoFrameCache
{
    /// <summary>缓存根目录沿用 mpkg 解包缓存：<c>%ProgramData%\Absentia\we-video-cache</c>。</summary>
    public static string DefaultRoot => WeVideoCache.DefaultRoot;

    /// <summary>帧文件名（固定放在视频所在目录名对应的子目录里）。</summary>
    public const string FrameFileName = "frame.jpg";

    /// <summary>记录帧来源与新鲜度的元数据文件名。</summary>
    public const string MetadataFileName = "frame.json";

    /// <summary>元数据格式版本：结构变化时递增，旧格式一律当过期处理。</summary>
    public const int MetadataVersion = 1;

    /// <summary>测试 / 排查时可以显式指定缓存根；传空就用 <see cref="DefaultRoot"/>。</summary>
    public static string ResolveRoot(string? root) =>
        string.IsNullOrWhiteSpace(root) ? DefaultRoot : Path.GetFullPath(root.Trim());

    /// <summary>
    /// 某个视频的缓存子目录名：取「视频所在目录名」（如
    /// <c>...\we-video-cache\3258032485\wallpaper.mp4</c> → <c>3258032485</c>），非法文件名字符换成下划线。
    /// </summary>
    public static string FolderNameFor(string videoPath)
    {
        string? name;
        try
        {
            name = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(videoPath)));
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            name = Path.GetFileName(Path.GetDirectoryName(videoPath));
        }

        if (string.IsNullOrWhiteSpace(name))
            return "video";

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
            builder.Append(invalid.Contains(ch) ? '_' : ch);

        var text = builder.ToString().Trim().TrimEnd('.');
        if (text.Length == 0)
            return "video";

        return text.Length > 120 ? text[..120] : text;
    }

    /// <summary>某个视频的缓存子目录绝对路径。</summary>
    public static string DirectoryFor(string videoPath, string? root = null) =>
        Path.Combine(ResolveRoot(root), FolderNameFor(videoPath));

    /// <summary>抓出来的帧应该落在哪（<c>...\&lt;目录名&gt;\frame.jpg</c>）。</summary>
    public static string FramePathFor(string videoPath, string? root = null) =>
        Path.Combine(DirectoryFor(videoPath, root), FrameFileName);

    /// <summary>某个视频的抓帧元数据文件路径（<c>...\&lt;目录名&gt;\frame.json</c>）。</summary>
    public static string MetadataPathFor(string videoPath, string? root = null) =>
        Path.Combine(DirectoryFor(videoPath, root), MetadataFileName);

    /// <summary>按视频的当前文件信息生成新鲜度键；文件不存在 / 路径非法时返回 false 并给出中文原因。</summary>
    public static bool TryCreateKey(string? videoPath, out VideoFrameCacheKey? key, out string error)
    {
        key = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(videoPath))
        {
            error = CoreLoc.Get("videoFrameCache.noPath", "没有指定视频路径");
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(videoPath.Trim());
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            error = CoreLoc.Get("videoFrameCache.invalidPathPrefix", "视频路径不合法：") + ex.Message;
            return false;
        }

        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                error = CoreLoc.Get("videoFrameCache.fileNotFoundPrefix", "找不到这个视频文件：") + fullPath;
                return false;
            }

            key = new VideoFrameCacheKey(fullPath, info.Length, info.LastWriteTimeUtc.Ticks);
            return true;
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            error = CoreLoc.Get("videoFrameCache.readInfoFailedPrefix", "读取视频文件信息失败：") + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 缓存能不能直接用：元数据存在、与 <paramref name="key"/> 完全匹配，
    /// 且 <c>frame.jpg</c> 存在、字节数与记录一致。
    /// </summary>
    public static bool IsFresh(VideoFrameCacheKey? key, string? root = null)
    {
        if (key is null || string.IsNullOrWhiteSpace(key.VideoPath))
            return false;

        var metadata = ReadMetadata(key.VideoPath, root);
        if (metadata is null || !metadata.Key.Matches(key) || metadata.FrameSize <= 0)
            return false;

        try
        {
            var frame = new FileInfo(FramePathFor(key.VideoPath, root));
            return frame.Exists && frame.Length == metadata.FrameSize;
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            return false;
        }
    }

    /// <summary>读某个视频的抓帧元数据；没有 / 坏了 / 版本不对都返回 null（当作过期）。</summary>
    public static VideoFrameMetadata? ReadMetadata(string? videoPath, string? root = null)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            return null;

        try
        {
            return ReadMetadataFile(MetadataPathFor(videoPath, root));
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            return null;
        }
    }

    /// <summary>直接读一个元数据文件；坏文件返回 null，不抛异常。</summary>
    public static VideoFrameMetadata? ReadMetadataFile(string? metadataPath)
    {
        if (string.IsNullOrWhiteSpace(metadataPath))
            return null;

        try
        {
            if (!File.Exists(metadataPath))
                return null;

            using var document = JsonDocument.Parse(File.ReadAllText(metadataPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (ReadInt64(root, "version") != MetadataVersion)
                return null;

            var videoPath = ReadString(root, "videoPath");
            var videoSize = ReadInt64(root, "videoSize") ?? 0;
            var ticks = ReadInt64(root, "videoLastWriteUtcTicks") ?? 0;
            var frameSize = ReadInt64(root, "frameSize") ?? 0;
            if (string.IsNullOrWhiteSpace(videoPath) || videoSize <= 0 || frameSize <= 0)
                return null;

            return new VideoFrameMetadata(
                new VideoFrameCacheKey(videoPath.Trim(), videoSize, ticks),
                ParseOrigin(ReadString(root, "origin")),
                (int)(ReadInt64(root, "width") ?? 0),
                (int)(ReadInt64(root, "height") ?? 0),
                frameSize);
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex) || ex is JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 抓帧成功后写元数据。写失败只记日志、返回 false —— 帧文件本身已经可用，
    /// 只是下次会重新抓一遍。
    /// </summary>
    public static bool WriteMetadata(
        VideoFrameCacheKey key,
        VideoFrameOrigin origin,
        int width,
        int height,
        long frameSize,
        string? root = null)
    {
        ArgumentNullException.ThrowIfNull(key);

        try
        {
            var path = MetadataPathFor(key.VideoPath, root);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var payload = new MetadataPayload(
                MetadataVersion,
                key.VideoPath,
                key.Size,
                key.LastWriteUtcTicks,
                origin.ToString(),
                Math.Max(0, width),
                Math.Max(0, height),
                Math.Max(0, frameSize),
                DateTime.UtcNow.ToString("o"));

            File.WriteAllText(
                path,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                }),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            return true;
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            Log.Warn($"写入视频抓帧元数据失败：{key.VideoPath} - {ex.Message}");
            return false;
        }
    }

    /// <summary>作废一份抓帧缓存（只删标记，帧文件留着等下覆盖）。</summary>
    public static void Invalidate(string? videoPath, string? root = null)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            return;

        try
        {
            var path = MetadataPathFor(videoPath, root);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            Log.Warn($"清除视频抓帧元数据失败：{videoPath} - {ex.Message}");
        }
    }

    private static VideoFrameOrigin ParseOrigin(string? text) =>
        Enum.TryParse<VideoFrameOrigin>(text, ignoreCase: true, out var origin) ? origin : VideoFrameOrigin.Failed;

    private static string? ReadString(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;

            return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
        }

        return null;
    }

    private static long? ReadInt64(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out var number))
                return number;

            return null;
        }

        return null;
    }

    private sealed record MetadataPayload(
        int Version,
        string VideoPath,
        long VideoSize,
        long VideoLastWriteUtcTicks,
        string Origin,
        int Width,
        int Height,
        long FrameSize,
        string UpdatedUtc);
}
