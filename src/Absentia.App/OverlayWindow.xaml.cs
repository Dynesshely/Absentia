using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Absentia.App.Services;
using Absentia.App.ViewModels;
using Absentia.Core;
using Absentia.Interop;

namespace Absentia.App;

/// <summary>全屏遮罩：文案全部来自 <see cref="ViewModels.OverlayViewModel"/>，这里只管原生定位。</summary>
public partial class OverlayWindow : Window
{
    /// <summary>模糊半径下限（设备无关像素）：低于它看不出效果，反而白白开一层软件渲染。</summary>
    private const double MinVisibleBlur = 0.6;

    private OverlayViewModel? _viewModel;

    /// <summary>视频壁纸的 libvlc 播放会话（没有视频背景时是 null）。</summary>
    private VideoPlaybackSession? _videoSession;

    /// <summary>当前会话在播的文件路径；用于「同一份视频不要重开解码」。</summary>
    private string? _videoPath;

    /// <summary>起播请求的代号：换视频 / 关窗都会 +1，过期的异步结果直接丢掉。</summary>
    private int _videoGeneration;

    /// <summary>「窗口创建 → 界面可见 → 视频首帧」的诊断计时（用户反馈卡顿时看日志里的这两行）。</summary>
    private readonly Stopwatch _sinceCreated = Stopwatch.StartNew();

    public OverlayWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += (_, _) =>
        {
            // 窗口尺寸变了：模糊半径要按新的缩放换算，视频画面的绝对矩形也要重算
            ApplyBackgroundBlur();
            ApplyVideoPlacement();
        };
        Loaded += (_, _) =>
        {
            Log.Info($"遮罩：窗口创建 → 界面可见（Loaded）{_sinceCreated.Elapsed.TotalMilliseconds:F0} ms");
            ApplyVideoSource();
            ApplyVideoPlacement();
        };
        ContentRendered += (_, _) =>
            Log.Info($"遮罩：窗口创建 → 首帧已渲染 {_sinceCreated.Elapsed.TotalMilliseconds:F0} ms");
        Closed += OnClosed;
    }

    /// <summary>
    /// 把遮罩切成**非分层**窗口。
    /// <para>
    /// 历史原因：旧的 <see cref="System.Windows.Controls.MediaElement"/> 依赖 DWM 单独合成的视频面，
    /// <c>AllowsTransparency=True</c> 的窗口拿不到那一层。现在视频走 libvlc + <c>Image</c>
    /// （就是普通 WPF 像素，分层窗口也能画），所以这条不再是「必须」——
    /// 但视频背景是每帧都在变的整屏内容，分层窗口每帧都要多合成一遍 alpha 通道，
    /// 而这类窗口用不上 ClearType。所以仍然只在
    /// <see cref="BackgroundMode.WallpaperEngineVideo"/> 模式下切（transparent 模式照旧分层），
    /// 并由窗口自己的底色 <c>OverlayBg</c> 顶上原来透出去的那块。
    /// </para>
    /// <para>必须在 <see cref="Window.Show"/> 之前调用：窗口一旦建好 HWND，改这两个属性会抛异常。</para>
    /// </summary>
    public void UseOpaqueVideoWindow()
    {
        try
        {
            AllowsTransparency = false;
            // 与 DesignTokens.xaml 的 OverlayBg 同值（#0A0B0D）：资源字典不可用时的兜底
            Background = TryFindResource("OverlayBg") as Brush
                ?? new SolidColorBrush(Color.FromRgb(0x0A, 0x0B, 0x0D));
        }
        catch (InvalidOperationException ex)
        {
            // 已经 Show 过了：不崩，让视频层自己去失败（MediaFailed 会退回纯色）
            Log.Warn("遮罩：切换到非分层窗口失败，视频壁纸可能只显示黑屏 - " + ex.Message);
        }
    }

    /// <summary>按物理像素铺满指定显示器（进程为 per-monitor v2 DPI 感知）。</summary>
    public void PlaceOn(RECT bounds)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        NativeMethods.SetWindowPos(handle, NativeMethods.HWND_TOPMOST,
            bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOACTIVATE);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = e.NewValue as OverlayViewModel;

        if (_viewModel is not null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        ApplyBackgroundBlur();
        ApplyVideoSource();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(OverlayViewModel.BackgroundBlur):
                ApplyBackgroundBlur();
                break;
            case nameof(OverlayViewModel.BackgroundVideoSource):
                ApplyVideoSource();
                break;
            case nameof(OverlayViewModel.BackgroundVideoStretch):
            case nameof(OverlayViewModel.BackgroundVideoOffsetX):
            case nameof(OverlayViewModel.BackgroundVideoOffsetY):
                ApplyVideoPlacement();
                break;
        }
    }

    /// <summary>
    /// 按 ViewModel 的 <see cref="OverlayViewModel.BackgroundVideoSource"/> 开 / 停 libvlc 播放会话。
    /// 媒体是懒打开的：只有真的显示视频时才会去读盘、拉解码器。
    /// <para>
    /// 同一个视频（路径相同）已经很近地在播就不重开 —— 这个方法是「设置变了就重来一遍」，
    /// 但 offset / 填充方式的改动不该让画面黑一下。
    /// </para>
    /// </summary>
    private void ApplyVideoSource()
    {
        var viewModel = _viewModel;
        if (viewModel?.ShowBackgroundVideo != true || viewModel.BackgroundVideoSource is not { } source)
        {
            StopVideo();
            return;
        }

        // 窗口还没加载时先不动：Loaded 里会再调一次
        if (!IsLoaded)
            return;

        var path = source.LocalPath;
        if (_videoSession is { } existing && string.Equals(_videoPath, path, StringComparison.OrdinalIgnoreCase))
        {
            // 同一份视频已经在播：只刷一次位置，不重启解码
            ApplyVideoPlacement();
            return;
        }

        StopVideo();

        _ = StartVideoAsync(viewModel, path, _videoGeneration);
    }

    /// <summary>
    /// 起一路播放会话并把画面挂到 <c>BackgroundVideo</c>。
    /// <para>
    /// <b>为什么异步</b>：冷启动时建会话会同步触发 libvlc 初始化（加载 106MB 插件，
    /// 本机实测 7.6~8.9 秒）。改动前这一段直接在 <see cref="ApplyVideoSource"/> 里同步跑，
    /// 遮罩的文案卡片跟着一起冻住 —— 用户看到的「遮罩出来卡好几秒」就是它。
    /// 现在先让窗口出来，预热完成后在后台起播，失败照旧退回纯色。
    /// </para>
    /// </summary>
    private async Task StartVideoAsync(OverlayViewModel viewModel, string path, int generation)
    {
        VideoPlaybackSession? session;
        try
        {
            session = await VideoPlaybackService.CreateSessionAsync(Dispatcher).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // 视频只是遮罩的一层背景：任何意外都退回纯色，绝不能让遮罩挂掉
            Log.Warn("背景：创建视频会话失败 - " + ex);
            return;
        }

        // 期间用户已经解锁 / 换了视频 / 窗口已经关了：这次结果没人要
        if (!ReferenceEquals(_viewModel, viewModel) || generation != _videoGeneration || !IsLoaded)
        {
            session?.Dispose();
            return;
        }

        if (session is null)
        {
            viewModel.ReportVideoFailure(VideoPlaybackService.UnavailableReason ?? "libvlc 不可用");
            return;
        }

        _videoSession = session;
        _videoPath = path;

        // 失败（解码器缺失 / 文件损坏 / 容器不支持）→ 退回纯色 + 写日志，不留黑屏
        session.Failed += (_, reason) =>
        {
            if (!ReferenceEquals(_videoSession, session))
                return;

            StopVideo();
            _viewModel?.ReportVideoFailure(reason);
        };

        await PlayVideoAsync(session, path).ConfigureAwait(true);
    }

    /// <summary>
    /// 遮罩这块屏要申请多大的解码输出（长边像素）。
    /// <para>
    /// 为什么按屏幕物理尺寸算：vmem 的帧要整块拷进 WPF 位图，尺寸越大每帧的拷贝越贵
    /// （都是 UI 线程上的 memcpy）；太小则整屏放大发虚。
    /// </para>
    /// <para>
    /// 上限从 2560 降到 1920（见 <see cref="VideoOutputSize.OverlayMaxLongSide"/>）：
    /// 本机 5120×2160 的屏实测 4K60 源 2560×1440 占单核 102%、每秒拷 844MB；
    /// 1920×1080 只占 68%、每秒拷 474MB，锁屏背景的观感没区别。
    /// </para>
    /// </summary>
    private int ComputeOverlayVideoLongSide()
    {
        var dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var width = BackgroundHost.ActualWidth * dpiScale;
        var height = BackgroundHost.ActualHeight * dpiScale;

        if (width <= 0 || height <= 0)
            return VideoOutputSize.OverlayMaxLongSide;

        return (int)Math.Clamp(
            Math.Max(width, height), VideoOutputSize.OverlayMinLongSide, VideoOutputSize.OverlayMaxLongSide);
    }

    /// <summary>起播（异步解析文件头）；成功后把位图挂到 <c>BackgroundVideo</c> 并按 offset 摆好。</summary>
    private async Task PlayVideoAsync(VideoPlaybackSession session, string path)
    {
        var started = await session.PlayAsync(path, muted: true, ComputeOverlayVideoLongSide()).ConfigureAwait(true);
        if (!started || !ReferenceEquals(_videoSession, session))
            return;

        BackgroundVideo.Source = session.Frame;

        // 现在知道真实宽高（以及我们申请的输出尺寸）了：这一刻才能精确摆放画面
        ApplyVideoPlacement();
        Log.Info("背景：开始播放 Wallpaper Engine 视频壁纸 - " + path);
        Log.Info($"遮罩：窗口创建 → 视频画面就绪 {_sinceCreated.Elapsed.TotalMilliseconds:F0} ms"
            + $"（源 {session.SourceWidth}×{session.SourceHeight} → 输出 {session.OutputWidth}×{session.OutputHeight}）");
    }

    private void StopVideo()
    {
        // 作废在途的起播（换视频 / 隐藏遮罩 / 关窗：晚到的会话一律丢弃）
        _videoGeneration++;

        var session = _videoSession;
        _videoSession = null;
        _videoPath = null;
        BackgroundVideo.Source = null;

        try
        {
            session?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn("背景：停止视频播放时出错 - " + ex.Message);
        }
    }

    /// <summary>
    /// 按当前 offset 摆放视频画面（绝对定位，等价于把 UniformToFill 的结果平移到用户拖出来的位置）。
    /// <para>
    /// 为什么不用 <c>HorizontalAlignment</c> / <c>VerticalAlignment</c>：那两个属性只有三档，
    /// 而且渲染层拿不到「内容比容器大多少」，没法把画面精确移动 0~1 之间的任意比例。
    /// 这里改成「显式宽高 + Canvas 定位」：宽高由 <see cref="VideoPlacement"/> 按视频真实宽高比
    /// 与填充方式算出（Stretch=Fill 配上正确的比例等价于 UniformToFill），
    /// 位置在 UniformToFill 下是 <c>-offset × 溢出量</c>，其它填充方式居中。
    /// </para>
    /// <para>
    /// 视频还没起播（真实宽高未知）时 VideoPlacement 退回「铺满窗口、居中」，
    /// 也就是改动前的表现，不会出现一闪而过的错位。
    /// </para>
    /// <para>
    /// 宽高取自 libvlc 解析出来的**视频原始尺寸**（<see cref="VideoPlaybackSession.SourceWidth"/>），
    /// 而不是我们申请的 vmem 输出尺寸：解码输出为了省带宽会缩小（见 <see cref="VideoOutputSize"/>），
    /// 但比例一致，用原始尺寸更符合 <c>None / 原始尺寸</c> 那一档的语义。
    /// </para>
    /// </summary>
    private void ApplyVideoPlacement()
    {
        var hostWidth = BackgroundHost.ActualWidth;
        var hostHeight = BackgroundHost.ActualHeight;
        if (hostWidth <= 0 || hostHeight <= 0)
            return;

        var videoWidth = _videoSession?.SourceWidth ?? 0;
        var videoHeight = _videoSession?.SourceHeight ?? 0;

        var rect = VideoPlacement.Compute(
            hostWidth,
            hostHeight,
            videoWidth,
            videoHeight,
            _viewModel?.BackgroundVideoStretch ?? LockScreenBackground.DefaultVideoStretch,
            _viewModel?.BackgroundVideoOffsetX ?? VideoOffset.Default,
            _viewModel?.BackgroundVideoOffsetY ?? VideoOffset.Default);

        if (rect.Width <= 0 || rect.Height <= 0)
            return;

        BackgroundVideo.Width = rect.Width;
        BackgroundVideo.Height = rect.Height;
        Canvas.SetLeft(BackgroundVideo, rect.X);
        Canvas.SetTop(BackgroundVideo, rect.Y);
    }

    /// <summary>
    /// 背景模糊：模型里的半径是「设计稿像素」，这里按「窗口宽 / 画布宽」换算成设备无关像素，
    /// 保持与组件整体缩放一致（Viewbox 也是按同一比例铺满的）。
    /// 半径为 0 时把 Effect 置空 —— 留着 BlurEffect 哪怕 Radius=0 也会多一层离屏渲染。
    /// </summary>
    private void ApplyBackgroundBlur()
    {
        var designRadius = _viewModel?.BackgroundBlur ?? 0;
        if (designRadius <= 0)
        {
            BackgroundHost.Effect = null;
            return;
        }

        var canvasWidth = _viewModel?.Layout?.CanvasWidth ?? 0;
        var actualWidth = BackgroundHost.ActualWidth;
        var scale = canvasWidth > 0 && actualWidth > 0 ? actualWidth / canvasWidth : 1.0;
        var radius = designRadius * scale;

        if (radius < MinVisibleBlur)
        {
            BackgroundHost.Effect = null;
            return;
        }

        BackgroundHost.Effect = new BlurEffect
        {
            Radius = radius,
            KernelType = KernelType.Gaussian,
            RenderingBias = RenderingBias.Performance,
        };
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_viewModel is null)
            return;

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        StopVideo();
        // 释放壁纸捕获引用 + 停表：遮罩关掉之后没有任何理由继续抓桌面
        _viewModel.Stop();
        _viewModel = null;
    }
}
