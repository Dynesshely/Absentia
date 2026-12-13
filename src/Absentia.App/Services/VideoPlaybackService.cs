using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Absentia.Core;
using LibVLCSharp.Shared;

// 这个文件同时用到 WPF 的 System.Windows.Media 与 LibVLCSharp.Shared，两个命名空间里都有 MediaPlayer
using VlcPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace Absentia.App.Services;

/// <summary>
/// libvlc 播放服务（App 层唯一的 libvlc 入口）。
/// <para>
/// 为什么不再用 WPF 的 <see cref="System.Windows.Controls.MediaElement"/>：它底下是
/// Windows Media Foundation / <c>wmp.dll</c>，而 Windows 11 已经把这个组件移除了 ——
/// 本机实测 <see cref="System.Windows.Media.MediaPlayer"/> 抛 <c>InvalidWmpVersionException</c>，
/// 于是「视频壁纸」这条路整条断掉（遮罩黑屏 / 只显示纯色）。libvlc 自己带解码器
/// （H.264 / HEVC / VP9 / MKV / WebM 都行），不依赖系统里装了什么。
/// </para>
/// <para>
/// <b>为什么不用 <c>LibVLCSharp.WPF.VideoView</c></b>（它内部是 ForegroundWindow + HwndHost）：
/// 那条路是「airspace」方案，视频面由另一个顶层窗口画，于是
/// ① 同窗口里压在视频上方的 WPF 内容（锁屏的时间 / 提示卡片、编辑器的属性面板）会被盖住，
/// 除非把整层内容塞进 <c>VideoView.Content</c> 再换一个窗口画；
/// ② 视频不参与 WPF 的 <c>Opacity</c> / <c>BlurEffect</c>，而锁屏背景层两样都在用；
/// ③ 分层窗口（<c>AllowsTransparency</c>）与多显示器各开一个窗口时行为很难预测。
/// 所以这里走 libvlc 的 <b>vmem 自定义渲染</b>：libvlc 把解码后的帧交给我们的回调，
/// 我们拷进一块 <see cref="WriteableBitmap"/>，再由普通 <c>Image</c> 画出来 ——
/// 于是视频就是一层普通 WPF 像素，裁剪 / 平移 / 模糊 / 透明度 / 分层窗口全都照旧
/// （<see cref="VideoPlacement"/> 那套几何不用改）。离屏探针实测：4K60 的 H.264 视频
/// 用 1920×1080 的输出尺寸能稳定跑到 58fps。
/// </para>
/// </summary>
public static class VideoPlaybackService
{
    /// <summary>libvlc 的进程级单例。第一次真正要用时才初始化（不播视频时一个 dll 都不加载）。</summary>
    private static readonly Lazy<LibVLC?> LazyLibVlc = new(CreateLibVlc, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>后台预热的单次任务，见 <see cref="EnsureInitializedAsync"/>。</summary>
    private static readonly Lazy<Task> WarmUpTask = new(StartWarmUp, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// 已经解析过文件头的视频尺寸：键是「路径 + 大小 + 修改时间」，值是视频真实宽高。
    /// <para>
    /// 为什么要缓存：<c>Media.Parse</c> 是一次真正的文件头解析（首次还要加载 demuxer 模块），
    /// 同一份视频反复开关编辑器 / 遮罩时没必要一遍遍重来（实测首次 142ms、之后 8ms）。
    /// </para>
    /// </summary>
    private static readonly ConcurrentDictionary<string, (int Width, int Height)> SizeCache = new(StringComparer.OrdinalIgnoreCase);

    private static string? _unavailableReason;

    /// <summary>libvlc 能不能用（找不到原生库 / 初始化抛异常时为 false，原因见 <see cref="UnavailableReason"/>）。</summary>
    public static bool IsAvailable => LibVlc is not null;

    /// <summary>不能用的原因（能用时为 null）。给界面与日志用的一句话。</summary>
    public static string? UnavailableReason => _unavailableReason;

    /// <summary>进程级 <see cref="LibVLC"/> 实例；初始化失败时是 null（同一进程只尝试一次）。</summary>
    public static LibVLC? LibVlc
    {
        get
        {
            try
            {
                return LazyLibVlc.Value;
            }
            catch (Exception ex) when (ex is DllNotFoundException or InvalidOperationException or TypeInitializationException)
            {
                _unavailableReason ??= ex.Message;
                return null;
            }
        }
    }

    /// <summary>建一路播放会话。<b>必须在 UI 线程调用</b>（会话持有 <see cref="WriteableBitmap"/>）。</summary>
    /// <remarks>
    /// 冷启动时这里会**同步**触发 libvlc 初始化（加载 100MB 插件，实测 7.6~8.9 秒）。
    /// 界面路径请改用 <see cref="CreateSessionAsync"/>，别把这段等待放到 UI 线程上。
    /// </remarks>
    public static VideoPlaybackSession? CreateSession(Dispatcher? dispatcher = null)
    {
        var libVlc = LibVlc;
        if (libVlc is null)
            return null;

        return new VideoPlaybackSession(libVlc, dispatcher ?? Dispatcher.CurrentDispatcher);
    }

    /// <summary>
    /// 建一路播放会话，但**不在界面线程上等 libvlc 初始化**。
    /// <para>
    /// 冷启动时 <see cref="LibVlc"/> 要加载 106MB 插件（本机实测 7.6~8.9 秒，取决于文件缓存冷热）。
    /// 以前窗口的 <c>Loaded</c> 里直接同步调用 <see cref="CreateSession"/>，于是遮罩 / 编辑器
    /// 在那几秒里整个冻住。现在先等预热完成，再回 <paramref name="dispatcher"/> 上建会话 ——
    /// 用户看到的是「界面先出来，视频稍后出现」。
    /// </para>
    /// </summary>
    public static async Task<VideoPlaybackSession?> CreateSessionAsync(Dispatcher? dispatcher = null)
    {
        var target = dispatcher ?? Dispatcher.CurrentDispatcher;

        await EnsureInitializedAsync().ConfigureAwait(false);

        if (target.CheckAccess())
            return CreateSession(target);

        return await target.InvokeAsync(() => CreateSession(target)).Task.ConfigureAwait(false);
    }

    /// <summary>libvlc 是否已经初始化过（预热过、或已经播过视频）。</summary>
    public static bool IsInitialized => LazyLibVlc.IsValueCreated;

    /// <summary>
    /// 后台预热 libvlc（加载原生库 + 扫描并加载 plugins）。
    /// <para>
    /// 实测这一段冷启动要 7.6~8.9 秒（106MB / 323 个插件 DLL，冷文件缓存 + 杀软扫描）。
    /// 放在启动时预热，用户真正打开编辑器 / 遮罩时它已经是热的（126~130ms 以内）。
    /// </para>
    /// <para>
    /// 多次调用拿到同一个任务；**任何调用方都不会被阻塞**。预热失败不影响其它功能：
    /// 原因会写进日志与 <see cref="UnavailableReason"/>，视频背景照旧退回静态帧 / 纯色。
    /// </para>
    /// </summary>
    public static Task EnsureInitializedAsync() => WarmUpTask.Value;

    private static Task StartWarmUp() =>
        // 独立线程而不是线程池：这是一次性、可能阻塞好几秒的加载，
        // 扔进线程池会和摄像头抓帧 / UI 的续体抢线程。
        Task.Factory.StartNew(
            static () =>
            {
                try
                {
                    // 已经自降优先级：预热不该和用户正在干的事抢 CPU
                    Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;

                    var clock = Stopwatch.StartNew();
                    var libVlc = LibVlc;
                    if (libVlc is null)
                    {
                        Log.Warn("视频：libvlc 预热失败（"
                            + (_unavailableReason ?? "未知原因") + "），视频背景会退回静态帧 / 纯色");
                        return;
                    }

                    Log.Info($"视频：libvlc 预热完成，用时 {clock.Elapsed.TotalMilliseconds:F0} ms（全程不占用界面线程）");
                }
                catch (Exception ex)
                {
                    // 预热只是优化：失败绝不能让启动挂掉，也不能影响其它功能
                    Log.Warn("视频：libvlc 预热异常 - " + ex);
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    /// <summary>
    /// 视频文件的缓存键：路径 + 大小 + 修改时间。文件变了键就变，旧缓存自然失效。
    /// </summary>
    private static string? BuildFileKey(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
                return null;

            return string.Concat(fullPath, "|", info.Length, "|", info.LastWriteTimeUtc.Ticks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>取缓存的视频真实宽高（命中就省掉一次 <c>Media.Parse</c>）。</summary>
    internal static bool TryGetCachedSize(string fullPath, out int width, out int height)
    {
        width = 0;
        height = 0;

        var key = BuildFileKey(fullPath);
        if (key is null || !SizeCache.TryGetValue(key, out var size))
            return false;

        if (size.Width <= 0 || size.Height <= 0)
            return false;

        width = size.Width;
        height = size.Height;
        return true;
    }

    /// <summary>记住某个视频的真实宽高（只缓存解析成功的文件）。</summary>
    internal static void CacheSize(string fullPath, int width, int height)
    {
        if (width <= 0 || height <= 0)
            return;

        var key = BuildFileKey(fullPath);
        if (key is null)
            return;

        // 只是个去重缓存：条目攒多了整体丢掉，不做 LRU
        if (SizeCache.Count > 64)
            SizeCache.Clear();

        SizeCache[key] = (width, height);
    }

    /// <summary>
    /// 只读视频真实宽高（不播放）。blocking 调用（libvlc 要解析文件头），**必须在后台线程调用**。
    /// <para>
    /// 用途：编辑器属性面板那枚白框的几何全靠视频真实比例。原来的 <see cref="Mp4VideoSize"/>
    /// 只认 mp4 的 <c>tkhd</c>，webm / mkv 一律读不到 → 白框被置灰、拖不动。libvlc 解析
    /// （<c>Media.Parse</c> + 视频轨信息）对所有这些容器都成立，所以用它兜底。
    /// </para>
    /// </summary>
    /// <param name="path">视频文件路径。</param>
    /// <param name="width">视频宽（像素）；失败时 0。</param>
    /// <param name="height">视频高（像素）；失败时 0。</param>
    /// <param name="timeoutMs">解析超时（毫秒）。</param>
    public static bool TryReadVideoSize(string? path, out int width, out int height, int timeoutMs = 4000)
    {
        width = 0;
        height = 0;

        var libVlc = LibVlc;
        if (libVlc is null || string.IsNullOrWhiteSpace(path))
            return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        // 同一份文件（路径 + 大小 + 修改时间）解析过就不必再解析一次
        if (TryGetCachedSize(fullPath, out width, out height))
            return true;

        Media? media = null;
        try
        {
            media = new Media(libVlc, new Uri(fullPath, UriKind.Absolute));

            // Parse 本身是异步的（返回 Task）：这里同步等结果，调用方保证自己在后台线程
            var status = media.Parse(MediaParseOptions.ParseLocal, timeoutMs <= 0 ? 4000 : timeoutMs)
                .GetAwaiter().GetResult();

            if (status != MediaParsedStatus.Done)
            {
                Log.Warn($"视频尺寸：libvlc 解析未成功（{status}）- {path}");
                return false;
            }

            if (!TryPickVideoSize(media, out width, out height))
                return false;

            CacheSize(fullPath, width, height);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or ArgumentException or NotSupportedException or VLCException)
        {
            Log.Warn("视频尺寸：libvlc 读取失败 - " + ex.Message);
            return false;
        }
        finally
        {
            media?.Dispose();
        }
    }

    /// <summary>已解析的 <see cref="Media"/> 里有没有视频轨。</summary>
    internal static bool TryHasVideoTrack(Media media)
    {
        try
        {
            foreach (var track in media.Tracks)
            {
                if (track.TrackType == TrackType.Video)
                    return true;
            }
        }
        catch (VLCException)
        {
            // 读轨道失败时按「有」处理：让播放器自己试一次，失败会走 EncounteredError
            return true;
        }

        return false;
    }

    /// <summary>从已解析的 <see cref="Media"/> 里挑第一条视频轨的宽高。</summary>
    internal static bool TryPickVideoSize(Media media, out int width, out int height)
    {
        width = 0;
        height = 0;

        MediaTrack[] tracks;
        try
        {
            tracks = media.Tracks;
        }
        catch (VLCException)
        {
            return false;
        }

        foreach (var track in tracks)
        {
            if (track.TrackType != TrackType.Video)
                continue;

            var video = track.Data.Video;
            if (!VideoAspectRatio.IsKnown((int)video.Width, (int)video.Height))
                continue;

            width = (int)video.Width;
            height = (int)video.Height;
            return true;
        }

        return false;
    }

    private static LibVLC? CreateLibVlc()
    {
        try
        {
            // 原生 libvlc.dll + plugins/ 由 NuGet 包 VideoLAN.LibVLC.Windows 随构建输出，
            // 所以用户机器上不需要装过 VLC。Core.Initialize 会自己找 libvlc/win-x64 那一套。
            // 注意写全名：本项目自己也有 Absentia.Core 命名空间，裸写 Core 会解析到它。
            LibVLCSharp.Shared.Core.Initialize();
        }
        catch (Exception ex)
        {
            _unavailableReason = "libvlc 原生库加载失败（" + ex.GetType().Name + "）：" + ex.Message;
            Log.Error("视频：libvlc 初始化失败 - " + ex);
            return null;
        }

        try
        {
            // --quiet/--no-osd/--no-video-title-show：不给遮罩上画任何 VLC 自己的 UI
            // --no-snapshot-preview：不要它顺手截图
            // --no-video-on-top：别去改窗口的置顶状态（遮罩自己管这个）
            var libVlc = new LibVLC(
                "--no-video-title-show",
                "--no-osd",
                "--no-snapshot-preview",
                "--no-video-on-top",
                "--quiet");

            // VLC 的错误只出现在这个事件里（解码失败 / 找不到解码器 / 文件损坏）。
            // 级别太低的（Debug/Notice）不落盘，否则一个视频能刷几十行。
            libVlc.Log += OnLibVlcLog;

            Log.Info("视频：libvlc 已就绪，版本 " + libVlc.Version);
            return libVlc;
        }
        catch (Exception ex) when (ex is InvalidOperationException or VLCException or DllNotFoundException)
        {
            _unavailableReason = "libvlc 创建实例失败：" + ex.Message;
            Log.Error("视频：libvlc 创建实例失败 - " + ex);
            return null;
        }
    }

    private static void OnLibVlcLog(object? sender, LogEventArgs e)
    {
        switch (e.Level)
        {
            case LogLevel.Error:
                Log.Error("libvlc[" + e.Module + "] " + e.Message);
                break;

            case LogLevel.Warning:
                Log.Warn("libvlc[" + e.Module + "] " + e.Message);
                break;

            // Debug / Notice 只在调试输出里看一眼（Debug.WriteLine），不落盘
            default:
                System.Diagnostics.Debug.WriteLine("libvlc[" + e.Level + "][" + e.Module + "] " + e.Message);
                break;
        }
    }
}

/// <summary>
/// 一路 libvlc 播放会话：把解码后的帧渲染进一块 <see cref="WriteableBitmap"/>。
/// <para>
/// <b>vmem 的输出尺寸会「拉伸填满」，不做黑边</b>（离屏探针实测：16:9 的视频请求 720×720，
/// 四边都没有黑边，画面被拉伸）。所以 <see cref="PlayAsync"/> 一定先解析出视频真实宽高，
/// 再按同比例申请输出尺寸（<see cref="VideoOutputSize"/>）；两者比例一致时这条「拉伸」等于无感。
/// 只有解析不出尺寸的坏文件会退回 16:9 —— 那种情况画面比例已经无从得知，日志里会留一条 warn。
/// </para>
/// <para>
/// 生命周期：<see cref="PlayAsync"/> 打开（异步解析文件头 → 定输出尺寸 → 起播），
/// <see cref="Stop"/> 停下的同时释放原生句柄。**整条链路都要在 UI 线程调用**，
/// 只有 libvlc 的 vmem 回调跑在它自己的视频输出线程上。
/// </para>
/// <para>
/// 帧握手：<c>Lock</c> 回调拿住帧缓冲（信号量），<c>Display</c> 回调放开；
/// UI 线程拷贝时也拿同一个信号量，拿不到就**跳过这一帧**（丢帧好过卡住解码线程）。
/// </para>
/// </summary>
public sealed class VideoPlaybackSession : IDisposable
{
    private readonly LibVLC _libVlc;
    private readonly Dispatcher _dispatcher;

    /// <summary>帧缓冲的互斥：libvlc 写入期间 UI 不读，UI 读期间 libvlc 不写。</summary>
    private readonly SemaphoreSlim _frameGate = new(1, 1);

    // vmem 回调的委托实例必须自己持住：交给 libvlc 的是函数指针，GC 掉就会崩
    private readonly VlcPlayer.LibVLCVideoLockCb _lockCallback;
    private readonly VlcPlayer.LibVLCVideoUnlockCb _unlockCallback;
    private readonly VlcPlayer.LibVLCVideoDisplayCb _displayCallback;

    private VlcPlayer? _player;
    private Media? _media;

    private WriteableBitmap? _bitmap;
    private IntPtr _buffer = IntPtr.Zero;
    private int _bufferBytes;
    private uint _pitch;

    private int _inFrame;
    private int _dirty;
    private int _flushScheduled;
    private long _displayedFrames;
    private volatile bool _stopping;
    private bool _disposed;

    /// <summary>「Play() 调用 → 首帧到达」的计时（诊断日志用）。</summary>
    private readonly Stopwatch _startClock = new();
    private int _firstFrameLogged;

    internal VideoPlaybackSession(LibVLC libVlc, Dispatcher dispatcher)
    {
        _libVlc = libVlc;
        _dispatcher = dispatcher;
        _lockCallback = OnLock;
        _unlockCallback = OnUnlock;
        _displayCallback = OnDisplay;
    }

    /// <summary>这一路正在播（或正在起播）。</summary>
    public bool IsPlaying => _player is { IsPlaying: true };

    /// <summary>当前画面的位图；起播前是 null。同一实例会被就地更新，所以 Image.Source 只需要设一次。</summary>
    public ImageSource? Frame => _bitmap;

    /// <summary>已经拿到过至少一帧（首帧到达前 <see cref="Frame"/> 是空白的）。</summary>
    public bool HasFrame => DisplayedFrames > 0;

    /// <summary>libvlc 交过来的帧数（诊断用：能看出解码有没有真的跑起来、大概多少 fps）。</summary>
    public long DisplayedFrames => Interlocked.Read(ref _displayedFrames);

    /// <summary>交给 libvlc 的解码输出宽（像素）。比例与视频一致，可能小于视频原始尺寸。</summary>
    public int OutputWidth { get; private set; }

    /// <summary>交给 libvlc 的解码输出高（像素）。</summary>
    public int OutputHeight { get; private set; }

    /// <summary>视频真实宽度（像素）；解析不出时为 0。<see cref="VideoPlacement"/> 用它算画面矩形。</summary>
    public int SourceWidth { get; private set; }

    /// <summary>视频真实高度（像素）；解析不出时为 0。</summary>
    public int SourceHeight { get; private set; }

    /// <summary>播不了（文件不存在 / 解码失败 / libvlc 报错）。参数是给人看的原因，回调在 UI 线程。</summary>
    public event EventHandler<string>? Failed;

    /// <summary>
    /// 打开并循环播放一个视频文件。返回 false 表示没起来（原因已通过 <see cref="Failed"/> 与日志给出）。
    /// </summary>
    /// <param name="videoPath">视频文件路径。</param>
    /// <param name="muted">静音（编辑器里一律静音；锁屏也不出声）。</param>
    /// <param name="maxLongSide">解码输出的长边上限，见 <see cref="VideoOutputSize"/>。</param>
    public async Task<bool> PlayAsync(string videoPath, bool muted = true, int maxLongSide = VideoOutputSize.DefaultMaxLongSide)
    {
        if (_disposed)
            return false;

        Stop();

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(videoPath.Trim());
            if (!File.Exists(fullPath))
                return Fail("视频文件不存在：" + fullPath);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail("视频路径不可用：" + ex.Message);
        }

        Media media;
        try
        {
            media = new Media(_libVlc, new Uri(fullPath, UriKind.Absolute));
        }
        catch (Exception ex) when (ex is VLCException or ArgumentException)
        {
            return Fail("libvlc 打不开这个视频：" + ex.Message);
        }

        if (muted)
            media.AddOption(":no-audio");

        // 循环交给 libvlc 自己做（:input-repeat），比自己监听「播完」再 seek 回去可靠，
        // 而且循环时不会重新解码文件头、画面不闪。
        media.AddOption(":input-repeat=65535");

        // 解析文件头拿真实宽高：vmem 的输出尺寸必须与视频同比例，否则画面会被拉变形。
        // 同一份文件（路径 + 大小 + 修改时间）解析过就直接用缓存 —— 反复开关编辑器 / 遮罩
        // 不必一遍遍重新解析（首次 142ms、命中缓存 <1ms）。
        int sourceWidth;
        int sourceHeight;
        if (VideoPlaybackService.TryGetCachedSize(fullPath, out sourceWidth, out sourceHeight))
        {
            Log.Info($"视频：尺寸命中缓存 {sourceWidth}×{sourceHeight}，跳过 Media.Parse - {Path.GetFileName(fullPath)}");
        }
        else
        {
            var parseClock = Stopwatch.StartNew();
            var (status, parsedWidth, parsedHeight) = await Task.Run(() => ProbeSize(media)).ConfigureAwait(true);
            var parseMs = parseClock.Elapsed.TotalMilliseconds;

            if (_disposed)
            {
                media.Dispose();
                return false;
            }

            // 解析阶段就明确知道播不了（不是视频 / 文件损坏 / 没有画面）：没必要再起一路解码器去撞墙。
            // 实测：往 .mp4 里写一段文本，Parse 会「成功」但一条视频轨都没有 —— 不看这一步就会先黑一下再报错。
            if (status == MediaParsedStatus.Failed)
            {
                media.Dispose();
                return Fail("libvlc 无法解析这个文件（不是视频，或文件已损坏）：" + fullPath);
            }

            if (status == MediaParsedStatus.Done && !VideoPlaybackService.TryHasVideoTrack(media))
            {
                media.Dispose();
                return Fail("这个文件里没有视频轨道（不是视频，或容器损坏）：" + fullPath);
            }

            sourceWidth = parsedWidth;
            sourceHeight = parsedHeight;

            VideoPlaybackService.CacheSize(fullPath, sourceWidth, sourceHeight);

            Log.Info($"视频：Media.Parse 用时 {parseMs:F0} ms（{status}，源 {sourceWidth}×{sourceHeight}）"
                + " - " + Path.GetFileName(fullPath));
        }

        var (outputWidth, outputHeight) = VideoOutputSize.Compute(sourceWidth, sourceHeight, maxLongSide);

        // StartCore 一开始就接管 media 的所有权（无论成败），失败时它自己 Stop() 释放，
        // 所以这里不能再 dispose 一次（同一个原生句柄释放两次会崩）。
        return await _dispatcher
            .InvokeAsync(() => StartCore(media, sourceWidth, sourceHeight, outputWidth, outputHeight, muted))
            .Task;
    }

    /// <summary>暂停（画面冻结在最后一帧，不解码）。</summary>
    public void Pause()
    {
        if (_player is { } player && player.CanPause && player.IsPlaying)
            player.SetPause(true);
    }

    /// <summary>继续播放（已暂停时）。</summary>
    public void Resume()
    {
        if (_player is { } player && !player.IsPlaying)
            player.SetPause(false);
    }

    /// <summary>停下来并释放原生资源。可重复调用。</summary>
    public void Stop()
    {
        // 先置位：vmem 回调看到它就不再等信号量，否则 Stop() 会和我们自己的拷贝互相等待
        _stopping = true;

        try
        {
            _player?.Stop();
        }
        catch (Exception ex) when (ex is VLCException or ObjectDisposedException or InvalidOperationException)
        {
            Log.Warn("视频：停止播放时出错 - " + ex.Message);
        }

        try
        {
            _player?.Dispose();
        }
        catch (Exception ex) when (ex is VLCException or ObjectDisposedException)
        {
            Log.Warn("视频：释放播放器时出错 - " + ex.Message);
        }

        _player = null;

        try
        {
            _media?.Dispose();
        }
        catch (Exception ex) when (ex is VLCException or ObjectDisposedException)
        {
            Log.Warn("视频：释放媒体时出错 - " + ex.Message);
        }

        _media = null;

        if (_buffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
        }

        _bufferBytes = 0;
        _pitch = 0;
        Interlocked.Exchange(ref _dirty, 0);
        Interlocked.Exchange(ref _inFrame, 0);
        Interlocked.Exchange(ref _firstFrameLogged, 0);
        _stopping = false;
    }

    /// <summary>停播 + 作废：之后的回调一律不再碰子资源。</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
        _bitmap = null;
    }

    // ---------------- 内部：起播 ----------------

    private bool StartCore(Media media, int sourceWidth, int sourceHeight, int outputWidth, int outputHeight, bool muted)
    {
        try
        {
            _media = media;
            SourceWidth = sourceWidth;
            SourceHeight = sourceHeight;
            OutputWidth = outputWidth;
            OutputHeight = outputHeight;

            _pitch = (uint)(outputWidth * 4);
            _bufferBytes = (int)(_pitch * outputHeight);
            _buffer = Marshal.AllocHGlobal(_bufferBytes);

            // RV32 = 32 位 BGRA（小端），与 WPF 的 PixelFormats.Bgra32 完全一致，不用再转一次
            _bitmap = new WriteableBitmap(outputWidth, outputHeight, 96, 96, PixelFormats.Bgra32, null);

            var player = new VlcPlayer(_libVlc);
            player.EncounteredError += OnPlayerEncounteredError;
            player.SetVideoFormat("RV32", (uint)outputWidth, (uint)outputHeight, _pitch);
            player.SetVideoCallbacks(_lockCallback, _unlockCallback, _displayCallback);

            player.Mute = muted;
            if (muted)
                player.Volume = 0;

            // 计时从 Play() 之前开始：「起播 → 首帧」才是用户体感的等待
            _startClock.Restart();

            var playClock = Stopwatch.StartNew();
            var playStarted = player.Play(media);
            var playMs = playClock.Elapsed.TotalMilliseconds;

            if (!playStarted)
            {
                player.EncounteredError -= OnPlayerEncounteredError;
                player.Dispose();
                Stop();
                return Fail("libvlc 起播失败（Play 返回 false）：" + media.Mrl);
            }

            _player = player;
            Log.Info($"视频：开始播放 {Path.GetFileName(media.Mrl)}"
                + $" 源 {sourceWidth}×{sourceHeight} → 输出 {outputWidth}×{outputHeight}"
                + (muted ? "（静音）" : string.Empty)
                + $"，Play() 同步耗时 {playMs:F0} ms");
            return true;
        }
        catch (Exception ex) when (ex is VLCException or OutOfMemoryException or ArgumentException or InvalidOperationException)
        {
            Stop();
            return Fail("视频：初始化播放失败 - " + ex.Message);
        }
    }

    /// <summary>
    /// 解析文件头（后台线程），拿真实宽高。
    /// <para>
    /// 解析状态要一并返回：<see cref="MediaParsedStatus.Failed"/> 就是「这不是能播的文件」，
    /// 调用方据此在起播前就退回纯色，而不是先黑一下就闪。读不到尺寸但文件可解析（少见封装）时
    /// 返回 (0, 0)，由 <see cref="VideoOutputSize"/> 退回 16:9。
    /// </para>
    /// </summary>
    private static (MediaParsedStatus Status, int Width, int Height) ProbeSize(Media media)
    {
        try
        {
            var status = media.Parse(MediaParseOptions.ParseLocal, 5000).GetAwaiter().GetResult();
            if (status == MediaParsedStatus.Done && VideoPlaybackService.TryPickVideoSize(media, out var width, out var height))
                return (status, width, height);

            Log.Warn("视频：解析不出视频轨尺寸（" + status + "），按 16:9 输出");
            return (status, 0, 0);
        }
        catch (Exception ex) when (ex is VLCException or InvalidOperationException or ObjectDisposedException)
        {
            Log.Warn("视频：解析文件头失败 - " + ex.Message);
            return (MediaParsedStatus.Failed, 0, 0);
        }
    }

    private void OnPlayerEncounteredError(object? sender, EventArgs e) =>
        Fail("libvlc 报错（解码器缺失 / 文件损坏 / 不支持的容器）");

    private bool Fail(string reason)
    {
        Log.Warn("视频：" + reason);

        if (_dispatcher.CheckAccess())
            Failed?.Invoke(this, reason);
        else
            _dispatcher.BeginInvoke(new Action(() => Failed?.Invoke(this, reason)));

        return false;
    }

    // ---------------- vmem 回调（libvlc 的视频输出线程） ----------------

    private IntPtr OnLock(IntPtr opaque, IntPtr planes)
    {
        // 正在停：不再等信号量（否则 Stop 会与这里互等），直接把缓冲交出去
        if (!_stopping)
        {
            // 超时兜底：UI 线程万一卡在一帧拷贝上，也不能把 libvlc 的视频输出线程永久挂住
            var taken = _frameGate.Wait(TimeSpan.FromMilliseconds(400));
            Interlocked.Exchange(ref _inFrame, taken ? 1 : 0);
        }
        else
        {
            Interlocked.Exchange(ref _inFrame, 0);
        }

        Marshal.WriteIntPtr(planes, _buffer);
        return _buffer;
    }

    private void OnUnlock(IntPtr opaque, IntPtr picture, IntPtr planes)
    {
        // 锁/显示是成对的，真正放手放在 OnDisplay 里（那时画面已经完整写进缓冲）。
    }

    private void OnDisplay(IntPtr opaque, IntPtr picture)
    {
        Interlocked.Increment(ref _displayedFrames);

        // 首帧落地的耗时（诊断）：这一行是「起播之后多久才有画面」的唯一证据
        if (Interlocked.Exchange(ref _firstFrameLogged, 1) == 0)
        {
            Log.Info($"视频：首帧已到达，Play → 首帧 {_startClock.Elapsed.TotalMilliseconds:F0} ms"
                + $"（输出 {OutputWidth}×{OutputHeight}）");
        }

        if (Interlocked.Exchange(ref _inFrame, 0) == 1)
        {
            try
            {
                _frameGate.Release();
            }
            catch (SemaphoreFullException)
            {
                // 计数已经回到 1：说明 Stop 抢在前面动过，忽略
            }
        }

        if (_stopping || _disposed)
            return;

        Interlocked.Exchange(ref _dirty, 1);

        // 合并刷新：一帧还没交给 UI 就不要排队第二帧（4K60 每秒 60 次 BeginInvoke 会把 UI 线程压住）
        if (Interlocked.Exchange(ref _flushScheduled, 1) == 1)
            return;

        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(FlushFrame));
        }
        catch (InvalidOperationException)
        {
            // Dispatcher 已经在关闭：没人要这一帧了
            Interlocked.Exchange(ref _flushScheduled, 0);
        }
    }

    /// <summary>把最新一帧从帧缓冲拷进 <see cref="WriteableBitmap"/>（UI 线程）。</summary>
    private void FlushFrame()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);

        if (_disposed || _bitmap is null || _buffer == IntPtr.Zero || _bufferBytes <= 0)
            return;

        if (Interlocked.Exchange(ref _dirty, 0) == 0)
            return;

        // 拿不到就跳过：说明 libvlc 正在写同一块缓冲，这一帧不要了（下一帧马上就到）
        if (!_frameGate.Wait(0))
            return;

        try
        {
            _bitmap.WritePixels(
                new System.Windows.Int32Rect(0, 0, _bitmap.PixelWidth, _bitmap.PixelHeight),
                _buffer,
                _bufferBytes,
                (int)_pitch);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException)
        {
            Log.Warn("视频：画面拷进位图失败 - " + ex.Message);
        }
        finally
        {
            try
            {
                _frameGate.Release();
            }
            catch (SemaphoreFullException)
            {
                // 已经放开过，忽略
            }
        }
    }
}
