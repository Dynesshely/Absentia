using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Absentia.App.ViewModels;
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
        SizeChanged += (_, _) => ApplyBackgroundBlur();
        Closed += OnClosed;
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
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(OverlayViewModel.BackgroundBlur))
            ApplyBackgroundBlur();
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
        // 释放壁纸捕获引用 + 停表：遮罩关掉之后没有任何理由继续抓桌面
        _viewModel.Stop();
        _viewModel = null;
    }
}
