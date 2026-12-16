using System.IO;
using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>抓出来的一帧（编码后的图片字节 + 真实像素尺寸）。由兜底抓帧器返回。</summary>
public sealed record DecodedVideoFrame(byte[] Bytes, int Width, int Height);

/// <summary>抓帧的结果：成功与否、帧文件路径、来自哪条路径、画面尺寸、给人看的说明。</summary>
public sealed record VideoFrameResult(
    bool Success,
    string? FramePath,
    VideoFrameOrigin Origin,
    int Width,
    int Height,
    string Message);

/// <summary>
/// <see cref="VideoFrameExtractor.EnsureFrame"/> 的可调项。默认值就是生产环境的行为；
/// 单测通过覆盖 <see cref="CacheRoot"/> / <see cref="FfmpegPath"/> / <see cref="FfmpegSearchPath"/> /
/// <see cref="MediaPlayerFallback"/> 来固定「有没有 ffmpeg」「兜底能不能用」这些分支。
/// </summary>
public sealed class VideoFrameExtractorOptions
{
    /// <summary>抓帧缓存根；null = <see cref="VideoFrameCache.DefaultRoot"/>。单测用它落到临时目录。</summary>
    public string? CacheRoot { get; init; }

    /// <summary>
    /// 显式指定的 ffmpeg 路径。**给了就只看它**：文件不存在时直接当「没有 ffmpeg」，
    /// 不再去 PATH 里找（否则单测无法稳定模拟「用户机器没装 ffmpeg」）。
    /// </summary>
    public string? FfmpegPath { get; init; }

    /// <summary>PATH 覆盖（<c>;</c> 分隔）；null = 环境变量 <c>PATH</c>。</summary>
    public string? FfmpegSearchPath { get; init; }

    /// <summary>
    /// 替换真正执行 ffmpeg 的动作（参数：视频路径、输出路径，返回是否成功）。null = 真跑 ffmpeg。
    /// 仅用于单测「ffmpeg 成功/失败」两条分支，不必在测试里依赖本机装没装 ffmpeg。
    /// </summary>
    public Func<string, string, bool>? FfmpegExtractor { get; init; }

    /// <summary>
    /// WPF <c>MediaPlayer</c> 兜底（由 App 层注入，Core 不碰 WPF）。
    /// 参数是视频绝对路径，返回编码好的一帧；返回 null 表示抓不到。
    /// </summary>
    public Func<string, DecodedVideoFrame?>? MediaPlayerFallback { get; init; }

    /// <summary>ffmpeg 从视频开头跳过多少秒再抓帧。</summary>
    public double StartSeconds { get; init; } = FfmpegFrameGrabber.StartSeconds;

    /// <summary>单条抓帧路径的超时（ffmpeg 进程 / 兜底线程各算各的）。</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>忽略已有缓存，强制重新抓（排查「缓存里的帧不对」时用）。</summary>
    public bool ForceRefresh { get; init; }
}

/// <summary>
/// 「拿到视频真实一帧」的总入口：先查缓存，再用 ffmpeg，最后用 WPF <c>MediaPlayer</c> 兜底，
/// 成功就写进 <see cref="VideoFrameCache"/>（<c>frame.jpg</c> + <c>frame.json</c>）。
/// <para>
/// 为什么分三级：ffmpeg 质量最好、支持任意容器，但用户机器上不一定装；
/// MediaPlayer 是系统自带解码器，不需要外部依赖，但只能解 WMF 认的容器、且必须在 STA 线程上跑；
/// 缓存则是「第二次打开设置窗口不要再等一次解码」。
/// </para>
/// <para>
/// **本方法是阻塞的**（ffmpeg 进程 / 兜底线程都会等）：调用方必须放到后台线程
/// （编辑器里是 <c>Task.Run</c>），绝不能在 UI 线程直接调。
/// </para>
/// </summary>
public static class VideoFrameExtractor
{
    /// <summary>串行化抓帧：同一时刻只跑一条 ffmpeg，避免多路解码一起抢 CPU / 磁盘。</summary>
    private static readonly object Gate = new();

    /// <summary>
    /// 确保某个视频有可用的真实帧，返回帧文件路径。不会抛异常（失败走 <see cref="VideoFrameResult"/>）。
    /// </summary>
    public static VideoFrameResult EnsureFrame(string? videoPath, VideoFrameExtractorOptions? options = null)
    {
        options ??= new VideoFrameExtractorOptions();

        if (!VideoFrameCache.TryCreateKey(videoPath, out var key, out var keyError) || key is null)
            return Fail(keyError, 0, 0);

        lock (Gate)
        {
            if (!options.ForceRefresh && VideoFrameCache.IsFresh(key, options.CacheRoot))
            {
                var cached = VideoFrameCache.ReadMetadata(key.VideoPath, options.CacheRoot);
                return new VideoFrameResult(
                    true,
                    VideoFrameCache.FramePathFor(key.VideoPath, options.CacheRoot),
                    VideoFrameOrigin.Cache,
                    cached?.Width ?? 0,
                    cached?.Height ?? 0,
                    SizeText(CoreLoc.Get("videoFrameExtractor.cached", "已使用缓存的视频真实帧"), cached?.Width ?? 0, cached?.Height ?? 0));
            }

            var framePath = VideoFrameCache.FramePathFor(key.VideoPath, options.CacheRoot);
            var ffmpegPath = ResolveFfmpeg(options);
            var ffmpegError = string.Empty;

            // 输出目录先建好：ffmpeg 自己也会建，但注入的抓帧实现（单测 / 未来别的后端）不一定建
            if (!TryEnsureDirectory(Path.GetDirectoryName(framePath)))
            {
                ffmpegError = CoreLoc.Get("videoFrameExtractor.noCacheDir", "无法创建抓帧缓存目录");
            }

            if (ffmpegPath is not null && string.IsNullOrEmpty(ffmpegError))
            {
                var extracted = TryRunFfmpeg(ffmpegPath, key.VideoPath, framePath, options, out ffmpegError);
                if (extracted && TryReadOutputSize(framePath, out var frameSize))
                {
                    var videoSize = ReadVideoPixelSize(key.VideoPath);
                    VideoFrameCache.WriteMetadata(
                        key, VideoFrameOrigin.Ffmpeg, videoSize.Width, videoSize.Height, frameSize, options.CacheRoot);

                    return new VideoFrameResult(
                        true,
                        framePath,
                        VideoFrameOrigin.Ffmpeg,
                        videoSize.Width,
                        videoSize.Height,
                        SizeText(CoreLoc.Get("videoFrameExtractor.ffmpeg", "已用 ffmpeg 提取视频真实帧"), videoSize.Width, videoSize.Height));
                }

                if (string.IsNullOrWhiteSpace(ffmpegError))
                    ffmpegError = CoreLoc.Get("videoFrameExtractor.ffmpegNoFrame", "ffmpeg 没有产出有效的帧文件");

                Log.Warn($"ffmpeg 抓帧失败，改用 MediaPlayer 兜底：{key.VideoPath} - {ffmpegError}");
            }
            else
            {
                ffmpegError = CoreLoc.Get("videoFrameExtractor.ffmpegMissing", "PATH 里没有 ffmpeg");
            }

            var fallbackError = string.Empty;
            if (options.MediaPlayerFallback is { } fallback)
            {
                var decoded = TryRunFallback(fallback, key.VideoPath, out fallbackError);
                if (decoded is { Bytes.Length: > 0 })
                {
                    try
                    {
                        var directory = Path.GetDirectoryName(framePath);
                        if (!string.IsNullOrEmpty(directory))
                            Directory.CreateDirectory(directory);

                        File.WriteAllBytes(framePath, decoded.Bytes);
                        VideoFrameCache.WriteMetadata(
                            key, VideoFrameOrigin.MediaPlayer, decoded.Width, decoded.Height, decoded.Bytes.LongLength, options.CacheRoot);

                        return new VideoFrameResult(
                            true,
                            framePath,
                            VideoFrameOrigin.MediaPlayer,
                            decoded.Width,
                            decoded.Height,
                            SizeText(CoreLoc.Get("videoFrameExtractor.mediaPlayer", "已用 MediaPlayer 提取视频真实帧"), decoded.Width, decoded.Height));
                    }
                    catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
                    {
                        fallbackError = CoreLoc.Get("videoFrameExtractor.writeFrameFailedPrefix", "写入帧文件失败：") + ex.Message;
                    }
                }
                else if (string.IsNullOrWhiteSpace(fallbackError))
                {
                    fallbackError = CoreLoc.Get("videoFrameExtractor.mediaPlayerNoFrame", "MediaPlayer 没有抓到画面");
                }
            }
            else
            {
                fallbackError = CoreLoc.Get("videoFrameExtractor.mediaPlayerMissing", "没有可用的 MediaPlayer 兜底");
            }

            var message = CoreLoc.Format("videoFrameExtractor.unableFormat", "无法提取视频帧（{0}；{1}）", ffmpegError, fallbackError);
            Log.Warn(message + "：" + key.VideoPath);
            return Fail(message, 0, 0);
        }
    }

    /// <summary>找 ffmpeg：显式指定优先且只看它；否则按 PATH 找。</summary>
    private static string? ResolveFfmpeg(VideoFrameExtractorOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.FfmpegPath))
        {
            var explicitPath = options.FfmpegPath.Trim();
            try
            {
                return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;
            }
            catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
            {
                return null;
            }
        }

        return FfmpegFrameGrabber.FindExecutable(options.FfmpegSearchPath);
    }

    private static bool TryRunFfmpeg(
        string ffmpegPath,
        string videoPath,
        string framePath,
        VideoFrameExtractorOptions options,
        out string error)
    {
        error = string.Empty;

        try
        {
            if (options.FfmpegExtractor is { } runner)
                return runner(videoPath, framePath);

            return FfmpegFrameGrabber.TryExtract(
                ffmpegPath, videoPath, framePath, options.Timeout, options.StartSeconds, out error);
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            error = CoreLoc.Get("videoFrameExtractor.runFfmpegFailedPrefix", "运行 ffmpeg 失败：") + ex.Message;
            return false;
        }
    }

    private static DecodedVideoFrame? TryRunFallback(
        Func<string, DecodedVideoFrame?> fallback,
        string videoPath,
        out string error)
    {
        error = string.Empty;

        try
        {
            return fallback(videoPath);
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            error = CoreLoc.Get("videoFrameExtractor.mediaPlayerGrabFailedPrefix", "MediaPlayer 抓帧失败：") + ex.Message;
            return null;
        }
    }

    /// <summary>从 mp4 头读视频像素尺寸（用来写进元数据，也用来算画布上的显示矩形）。</summary>
    private static (int Width, int Height) ReadVideoPixelSize(string videoPath) =>
        Mp4VideoSize.TryRead(videoPath, out var width, out var height) ? (width, height) : (0, 0);

    private static bool TryEnsureDirectory(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
            return true;

        try
        {
            Directory.CreateDirectory(directory);
            return true;
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            Log.Warn($"创建抓帧缓存目录失败：{directory} - {ex.Message}");
            return false;
        }
    }

    private static bool TryReadOutputSize(string framePath, out long size)
    {
        size = 0;

        try
        {
            var file = new FileInfo(framePath);
            if (!file.Exists || file.Length <= 0)
                return false;

            size = file.Length;
            return true;
        }
        catch (Exception ex) when (MpkgReader.IsRecoverable(ex))
        {
            return false;
        }
    }

    private static VideoFrameResult Fail(string message, int width, int height) =>
        new(false, null, VideoFrameOrigin.Failed, width, height, message);

    private static string SizeText(string prefix, int width, int height) =>
        VideoAspectRatio.IsKnown(width, height)
            ? CoreLoc.Format("videoFrameExtractor.sizeFormat", "{0}（{1}）", prefix, VideoAspectRatio.ToSizeText(width, height))
            : prefix;
}
