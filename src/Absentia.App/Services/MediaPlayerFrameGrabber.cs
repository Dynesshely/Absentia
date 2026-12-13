using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Absentia.Core;

namespace Absentia.App.Services;

/// <summary>
/// WPF <c>MediaPlayer</c> 抓帧：ffmpeg 不存在 / 抓失败时的兜底，**不依赖任何外部程序**。
/// </summary>
/// <remarks>
/// <para>
/// 为什么必须自己开 STA 线程：<see cref="MediaPlayer"/> 是 <c>DispatcherObject</c>，
/// 它的 <c>MediaOpened</c> / <c>MediaFailed</c> 事件要靠消息泵派发；直接在线程池线程上
/// <c>Open</c> 之后阻塞等待，事件永远等不到。这里起一个独立的 STA 线程 + 私有 Dispatcher，
/// 用 <see cref="Dispatcher.PushFrame"/> 在等待期间继续泵消息，抓完再把线程关掉。
/// </para>
/// <para>
/// 抓帧方式：<c>Position = 0.5s</c> → <c>Play()</c> → 泵 300ms 让解码器真正解出一帧 →
/// 用 <see cref="VideoDrawing"/> + <see cref="DrawingVisual"/> + <see cref="RenderTargetBitmap"/>
/// 把当前画面渲染成位图 → 编码成 JPEG。尺寸取 <c>NaturalVideoWidth/Height</c>（视频真实宽高），
/// 所以缩略图与画布上的比例永远是对的。
/// </para>
/// <para>
/// 这是**尽力而为**的兜底：容器不被 WMF 支持（部分 webm / mkv）、系统缺解码器、
/// 或者 <see cref="RenderTargetBitmap"/> 在无硬件合成环境下拿不到视频层时，
/// 都会返回 null，由调用方退回 WE 的 preview 缩略图。
/// </para>
/// </remarks>
public static class MediaPlayerFrameGrabber
{
    /// <summary>从视频开头跳过多少秒再抓帧（与 ffmpeg 路径保持一致，避开黑帧 / 片头）。</summary>
    private const double StartSeconds = 0.5;

    /// <summary>开始播放后等多久再抓（给解码器出帧的时间）。</summary>
    private static readonly TimeSpan DecodeDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>JPEG 编码质量（0~100）。</summary>
    private const int JpegQuality = 90;

    /// <summary>
    /// 抓一帧。**阻塞**调用方线程直到抓完或超时，必须在后台线程调用。
    /// 失败返回 null，不抛异常。
    /// </summary>
    public static DecodedVideoFrame? TryGrab(string? videoPath, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            return null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(videoPath.Trim());
            if (!File.Exists(fullPath))
                return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (timeout <= TimeSpan.Zero)
            timeout = TimeSpan.FromSeconds(10);

        DecodedVideoFrame? result = null;

        // SetApartmentState 必须在 Start 之前调用；MediaPlayer 要求 STA
        var thread = new Thread(() =>
        {
            try
            {
                result = Grab(fullPath, timeout);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException
                                           or System.Runtime.InteropServices.COMException
                                           or NotSupportedException or UnauthorizedAccessException)
            {
                Log.Warn($"MediaPlayer 抓帧失败：{fullPath} - {ex.Message}");
                result = null;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        })
        {
            IsBackground = true,
            Name = "Absentia.VideoFrameGrabber",
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        // 线程内部自己有超时；这里多给 2 秒收尾时间，超时就不再等（后台线程不会阻止进程退出）
        var joinTimeout = timeout + TimeSpan.FromSeconds(2);
        if (!thread.Join(joinTimeout))
        {
            Log.Warn($"MediaPlayer 抓帧线程超时（{joinTimeout.TotalSeconds:0.#} 秒）：{fullPath}");
            return null;
        }

        return result;
    }

    private static DecodedVideoFrame? Grab(string videoPath, TimeSpan timeout)
    {
        var player = new MediaPlayer
        {
            Volume = 0,
            IsMuted = true,
            ScrubbingEnabled = true,
        };

        var opened = false;
        var failed = false;
        var failureReason = string.Empty;

        try
        {
            // MediaOpened / MediaFailed 都是靠 Dispatcher 派发的，必须 Pump 消息才能收到
            var waitFrame = new DispatcherFrame();
            player.MediaOpened += (_, _) =>
            {
                opened = true;
                waitFrame.Continue = false;
            };
            player.MediaFailed += (_, args) =>
            {
                failed = true;
                // 典型原因：系统没装 / 禁用了 Windows Media Player（InvalidWmpVersionException）、
                // 容器不被 WMF 支持、文件损坏。写进日志，免得用户只看到「抓不到帧」。
                failureReason = args.ErrorException?.Message ?? string.Empty;
                waitFrame.Continue = false;
            };

            var timeoutTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = timeout,
            };
            timeoutTimer.Tick += (_, _) =>
            {
                timeoutTimer.Stop();
                waitFrame.Continue = false;
            };
            timeoutTimer.Start();

            player.Open(new Uri(videoPath, UriKind.Absolute));
            Dispatcher.PushFrame(waitFrame);
            timeoutTimer.Stop();

            if (!opened || failed)
            {
                Log.Warn($"MediaPlayer 无法打开视频（{(string.IsNullOrWhiteSpace(failureReason) ? "未知原因" : failureReason)}）：{videoPath}");
                return null;
            }

            var width = player.NaturalVideoWidth;
            var height = player.NaturalVideoHeight;
            if (width <= 0 || height <= 0)
                return null;

            // 跳到 0.5s 再播一小会：直接抓 0 秒经常是黑帧 / 还没出画面
            try
            {
                player.Position = TimeSpan.FromSeconds(StartSeconds);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                // 某些容器不允许 seek：那就从当前位置抓
            }

            player.Play();
            PumpFor(DecodeDelay);

            var drawing = new VideoDrawing
            {
                Player = player,
                Rect = new Rect(0, 0, width, height),
            };

            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
                context.DrawDrawing(drawing);

            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();

            var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));

            using var stream = new MemoryStream();
            encoder.Save(stream);
            if (stream.Length == 0)
                return null;

            return new DecodedVideoFrame(stream.ToArray(), width, height);
        }
        finally
        {
            try
            {
                player.Stop();
                player.Close();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                // 关闭失败无关紧要，线程要结束了
            }
        }
    }

    /// <summary>在当前线程泵 <paramref name="duration"/> 那么久消息（期间视频继续解码）。</summary>
    private static void PumpFor(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = duration,
        };

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };

        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
