using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using Absentia.App.Localization;
using Absentia.App.Mvvm;
using Absentia.Core;

namespace Absentia.App.Services;

/// <summary>异步抓帧的结果：图片（可能是真实帧，也可能是退路的 WE 缩略图）+ 状态说明。</summary>
/// <param name="Image">可画的图片；null 表示连缩略图都没有（画布上只能退回纯色）。</param>
/// <param name="IsFallback">true = 这是 WE 的正方形缩略图，不是真实帧。</param>
/// <param name="Status">给属性面板看的一句话（成功 / 为什么退回缩略图）。</param>
public sealed record VideoFrameLoadResult(ImageSource? Image, bool IsFallback, string Status);

/// <summary>
/// 编辑器用的「视频真实帧」加载器：后台抓帧 + 回 UI 线程交付。
/// <para>
/// 为什么必须异步：ffmpeg 启动 + 解码一帧本机实测 ~370ms（3840×2160 视频），
/// MediaPlayer 兜底还要等 MediaOpened + 300ms 解码。放在 UI 线程上做，
/// 拖「填充方式」滑块会一顿一顿的。
/// </para>
/// <para>
/// 并发策略：只有**最后一次**请求的结果会被交付（每次请求递增代号，回调时代号对不上就丢弃）；
/// 同一个视频重复请求会命中 Core 的磁盘缓存，几乎只花一次文件 stat 的时间。
/// </para>
/// </summary>
public sealed class VideoFrameService
{
    private readonly Dispatcher _dispatcher;
    private int _generation;

    public VideoFrameService(Dispatcher? dispatcher = null) =>
        _dispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;

    /// <summary>
    /// 请求某个视频的真实帧。<paramref name="apply"/> 在 UI 线程回调；
    /// 若之后又发起了新请求，本次结果会被直接丢弃（不会出现旧视频的帧盖住新视频）。
    /// </summary>
    public void Request(string videoPath, Action<VideoFrameLoadResult> apply)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        ArgumentNullException.ThrowIfNull(apply);

        var generation = Interlocked.Increment(ref _generation);

        Task.Run(() =>
        {
            // 排队期间用户可能已经换了视频：连抓帧都不用开始（Core 里那条 ffmpeg 是串行的）
            if (generation != Volatile.Read(ref _generation))
                return;

            var result = Load(videoPath);

            // 抓帧期间用户可能又换了视频 / 换了壁纸：过期结果直接扔掉
            if (generation != Volatile.Read(ref _generation))
                return;

            try
            {
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation != Volatile.Read(ref _generation))
                        return;

                    apply(result);
                }));
            }
            catch (Exception ex) when (ex is InvalidOperationException or TaskCanceledException)
            {
                // 应用正在退出 / Dispatcher 已关闭：结果没人要了
            }
        });
    }

    private static VideoFrameLoadResult Load(string videoPath)
    {
        // 1) 真实帧：ffmpeg 优先，MediaPlayer 兜底（Core 里的编排器）
        VideoFrameResult extraction;
        try
        {
            extraction = VideoFrameExtractor.EnsureFrame(videoPath, new VideoFrameExtractorOptions
            {
                MediaPlayerFallback = path => MediaPlayerFrameGrabber.TryGrab(path, TimeSpan.FromSeconds(10)),
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            extraction = new VideoFrameResult(false, null, VideoFrameOrigin.Failed, 0, 0, Loc.Get("videoFrame.errorPrefix") + ex.Message);
        }

        if (extraction.Success && extraction.FramePath is { } framePath)
        {
            var image = BackgroundVisuals.LoadImage(framePath);
            if (image is not null)
                return new VideoFrameLoadResult(image, IsFallback: false, extraction.Message);
        }

        // 2) 退路：WE 自己写的正方形缩略图（至少比纯色有信息量）
        var previewPath = LockScreenBackground.FindPreviewFile(videoPath);
        var preview = previewPath is null ? null : BackgroundVisuals.LoadImage(previewPath);
        if (preview is not null)
        {
            return new VideoFrameLoadResult(
                preview,
                IsFallback: true,
                Loc.Get("videoFrame.fallbackThumbnailPrefix") + extraction.Message);
        }

        return new VideoFrameLoadResult(
            null,
            IsFallback: true,
            Loc.Get("videoFrame.fallbackColorPrefix") + extraction.Message);
    }
}
