using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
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
            ApplyVideoSource();
            ApplyVideoPlacement();
        };
        Closed += OnClosed;
    }

    /// <summary>
    /// 把遮罩切成**非分层**窗口 —— 视频壁纸模式必须这么做。
    /// <para>
    /// 原因：<see cref="System.Windows.Controls.MediaElement"/> 的视频面由 DWM 单独合成，
    /// <c>AllowsTransparency=True</c>（WS_EX_LAYERED + 逐像素 alpha）的窗口拿不到这一层，
    /// 实际表现是「窗口其它内容都在、视频区域透明/黑」。代价是这类窗口不能再有逐像素透明，
    /// 所以只在背景模式是 <see cref="BackgroundMode.WallpaperEngineVideo"/> 时切（transparent
    /// 模式仍然要分层），并由窗口自己的底色 <c>OverlayBg</c> 顶上原来透出去的那块。
    /// </para>
    /// <para>必须在 <see cref="Window.Show"/> 之前调用：窗口一旦建好 HWND，改这两个属性会抛异常。</para>
    /// </summary>
    public void UseOpaqueVideoWindow()
    {
        try
        {
            AllowsTransparency = false;
            Background = TryFindResource("OverlayBg") as Brush
                ?? new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x10));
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
    /// 按 ViewModel 的 <see cref="OverlayViewModel.BackgroundVideoSource"/> 开 / 停 MediaElement。
    /// 媒体文件是懒打开的：只有真的显示视频时才会去读盘、拉解码器。
    /// </summary>
    private void ApplyVideoSource()
    {
        var source = _viewModel?.BackgroundVideoSource;
        if (source is null)
        {
            StopVideo();
            return;
        }

        // 窗口还没加载时 Play() 会被忽略（LoadedBehavior=Manual）；Loaded 里会再调一次
        if (!IsLoaded)
            return;

        try
        {
            if (BackgroundVideo.Source != source)
                BackgroundVideo.Source = source;

            // 画面位置（offset）在 Source 设好之后就要跟上：MediaOpened 之前 NaturalVideoWidth 为 0，
            // VideoPlacement 会退回「铺满窗口 + 居中」（等于改动前的行为），首帧到达后再精确摆放。
            ApplyVideoPlacement();

            BackgroundVideo.Position = TimeSpan.Zero;
            BackgroundVideo.Play();
            Log.Info("背景：开始播放 Wallpaper Engine 视频壁纸 - " + source.LocalPath);
        }
        catch (Exception ex)
        {
            Log.Warn("背景：启动视频播放失败 - " + ex.Message);
            _viewModel?.ReportVideoFailure(ex.Message);
        }
    }

    private void StopVideo()
    {
        try
        {
            BackgroundVideo.Stop();
            BackgroundVideo.Close();
            BackgroundVideo.Source = null;
        }
        catch (Exception ex)
        {
            Log.Warn("背景：停止视频播放时出错 - " + ex.Message);
        }
    }

    /// <summary>
    /// 媒体打开后再确认一次在播：`Play()` 如果在文件还没打开时调用，有可能被 MediaElement 忽略
    /// （LoadedBehavior=Manual 时没有"自动开播"兜底），这里补一次。
    /// </summary>
    private void OnBackgroundVideoOpened(object sender, RoutedEventArgs e)
    {
        if (_viewModel?.ShowBackgroundVideo != true)
            return;

        try
        {
            // 首帧到达后才知道视频真实宽高：这一刻才能算出画面该占多大、偏移多少
            ApplyVideoPlacement();

            // MediaElement 没有 SyncState 之类的只读状态可查，再次 Play() 对"已经在播"是幂等的
            BackgroundVideo.Play();
        }
        catch (Exception ex)
        {
            Log.Warn("背景：视频打开后启动播放失败 - " + ex.Message);
        }
    }

    /// <summary>MediaElement 没有原生循环开关：播完把位置拉回 0 再播。</summary>
    private void OnBackgroundVideoEnded(object sender, RoutedEventArgs e)
    {
        if (_viewModel?.ShowBackgroundVideo != true)
            return;

        try
        {
            BackgroundVideo.Position = TimeSpan.Zero;
            BackgroundVideo.Play();
        }
        catch (Exception ex)
        {
            Log.Warn("背景：视频循环播放失败 - " + ex.Message);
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
    /// 视频还没打开（<c>NaturalVideoWidth = 0</c>）时 VideoPlacement 退回「铺满窗口、居中」，
    /// 也就是改动前的表现，不会出现一闪而过的错位。
    /// </para>
    /// </summary>
    private void ApplyVideoPlacement()
    {
        var hostWidth = BackgroundHost.ActualWidth;
        var hostHeight = BackgroundHost.ActualHeight;
        if (hostWidth <= 0 || hostHeight <= 0)
            return;

        var rect = VideoPlacement.Compute(
            hostWidth,
            hostHeight,
            BackgroundVideo.NaturalVideoWidth,
            BackgroundVideo.NaturalVideoHeight,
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

    /// <summary>解码器缺失 / 文件损坏 / 不支持的容器：退回纯色，日志里留下原因。</summary>
    private void OnBackgroundVideoFailed(object sender, ExceptionRoutedEventArgs e) =>
        _viewModel?.ReportVideoFailure(e.ErrorException?.Message);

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
