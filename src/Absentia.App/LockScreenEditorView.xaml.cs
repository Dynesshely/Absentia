using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Absentia.App.ViewModels;

namespace Absentia.App;

/// <summary>
/// 锁屏布局编辑器的视图层（宿主是全屏窗口 <see cref="LockScreenEditorWindow"/>）。
/// 业务状态全在 <see cref="LockScreenEditorViewModel"/> 里，
/// 这里只做视图交互：按可用空间算画布缩放、把鼠标拖拽翻译成设计坐标改动、把「退出编辑器」转成一个事件。
/// </summary>
public partial class LockScreenEditorView : UserControl
{
    /// <summary>工具条上「退出编辑器」被点：视图只发意图，真正关窗由宿主窗口处理。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>画布外面那圈 1px 边框，两侧合计 2px；算可用空间时要扣掉。</summary>
    private const double CanvasFrameThickness = 2;

    /// <summary>组件宽高的下限（设计坐标），避免拖成 0 之后再也点不中。</summary>
    private const double MinDesignSize = 8;

    private ComponentItemViewModel? _dragItem;
    private bool _dragging;
    private bool _resizing;
    private Point _dragOrigin;
    private double _originX;
    private double _originY;
    private double _originWidth;
    private double _originHeight;
    private LockScreenEditorViewModel? _subscribedViewModel;

    public LockScreenEditorView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private LockScreenEditorViewModel? ViewModel => DataContext as LockScreenEditorViewModel;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Unsubscribe();
        Subscribe(e.NewValue as LockScreenEditorViewModel);
        UpdatePreviewScale();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 「重置为默认布局」会改画布尺寸，缩放比例要跟着重算
        if (e.PropertyName is nameof(LockScreenEditorViewModel.CanvasWidth) or nameof(LockScreenEditorViewModel.CanvasHeight))
            UpdatePreviewScale();
    }

    private void Subscribe(LockScreenEditorViewModel? viewModel)
    {
        if (viewModel is null || ReferenceEquals(_subscribedViewModel, viewModel))
            return;

        _subscribedViewModel = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    /// <summary>
    /// 断开对 ViewModel 的订阅。编辑器现在是一个开/关的窗口：ViewModel 由设置页长期持有，
    /// 视图每次打开都是新实例，关窗时必须退订，否则 VM 会一直拖着一个已经销毁的视图。
    /// </summary>
    private void Unsubscribe()
    {
        if (_subscribedViewModel is null)
            return;

        _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _subscribedViewModel = null;
    }

    // ---------------- 缩放 ----------------

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        // 同一个窗口再次显示时要重新订阅（Unloaded 里已经退订）
        Subscribe(viewModel);
        viewModel.StartPreviewClock();
        UpdatePreviewScale();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel?.StopPreviewClock();
        Unsubscribe();
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);

    private void PreviewHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdatePreviewScale();

    private void UpdatePreviewScale()
    {
        if (ViewModel is not { } viewModel)
            return;

        var width = PreviewHost.ActualWidth - CanvasFrameThickness;
        var height = PreviewHost.ActualHeight - CanvasFrameThickness;
        if (width <= 0 || height <= 0)
            return;

        viewModel.SetPreviewScale(Math.Min(width / viewModel.CanvasWidth, height / viewModel.CanvasHeight));
    }

    // ---------------- 拖拽 / 缩放 ----------------

    private void PreviewHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 画布之外（黑边）按下等同于点空白处
        if (ViewModel is { } viewModel)
            viewModel.SelectedItem = null;
    }

    private void DesignSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        var source = e.OriginalSource as DependencyObject;
        var item = FindItem(source);
        if (item is null)
        {
            viewModel.SelectedItem = null;
            return;
        }

        viewModel.SelectedItem = item;
        e.Handled = true;

        var scale = viewModel.PreviewScale;
        if (scale <= 0)
            return;

        var position = e.GetPosition(DesignSurface);
        _dragItem = item;
        _resizing = IsResizeHandle(source);
        _dragOrigin = new Point(position.X / scale, position.Y / scale);
        _originX = item.X;
        _originY = item.Y;
        _originWidth = item.Width;
        _originHeight = item.Height;
        _dragging = true;
        DesignSurface.CaptureMouse();
    }

    private void DesignSurface_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || _dragItem is not { } item || ViewModel is not { } viewModel)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag();
            return;
        }

        var scale = viewModel.PreviewScale;
        if (scale <= 0)
            return;

        var position = e.GetPosition(DesignSurface);
        var deltaX = position.X / scale - _dragOrigin.X;
        var deltaY = position.Y / scale - _dragOrigin.Y;

        if (_resizing)
        {
            item.Width = Math.Max(MinDesignSize, Math.Round(_originWidth + deltaX));
            item.Height = Math.Max(MinDesignSize, Math.Round(_originHeight + deltaY));

            // 宽高改动可能让贴边的坐标越界，模型 setter 里会再夹一次
        }
        else
        {
            item.X = Math.Round(_originX + deltaX);
            item.Y = Math.Round(_originY + deltaY);
        }

        e.Handled = true;
    }

    private void DesignSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => EndDrag();

    private void DesignSurface_LostMouseCapture(object sender, MouseEventArgs e) => EndDrag(releaseCapture: false);

    private void EndDrag(bool releaseCapture = true)
    {
        if (!_dragging)
            return;

        _dragging = false;
        _dragItem = null;
        _resizing = false;

        if (releaseCapture && DesignSurface.IsMouseCaptured)
            DesignSurface.ReleaseMouseCapture();
    }

    // ---------------- 命中测试 ----------------

    /// <summary>从命中的元素往上找，直到组件根（DataContext 是 ComponentItemViewModel）。</summary>
    private static ComponentItemViewModel? FindItem(DependencyObject? source)
    {
        for (var node = source; node is not null; node = ParentOf(node))
        {
            if (node is FrameworkElement { DataContext: ComponentItemViewModel item })
                return item;
        }

        return null;
    }

    /// <summary>命中的是不是右下角的缩放手柄（模板里用 Tag="resize" 标记，手柄在组件根里面）。</summary>
    private static bool IsResizeHandle(DependencyObject? source)
    {
        for (var node = source; node is not null; node = ParentOf(node))
        {
            if (node is FrameworkElement { Tag: "resize" })
                return true;

            if (node is FrameworkElement { DataContext: ComponentItemViewModel })
                return false;
        }

        return false;
    }

    private static DependencyObject? ParentOf(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : null;
}
