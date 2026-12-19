using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Absentia.App.Localization;
using Absentia.App.Services;
using Absentia.App.ViewModels;
using Absentia.Core;

namespace Absentia.App;

/// <summary>
/// 锁屏布局编辑器的视图层（宿主是全屏窗口 <see cref="LockScreenEditorWindow"/>）。
/// 业务状态全在 <see cref="LockScreenEditorViewModel"/> 里，
/// 这里只做视图交互：按可用空间算画布缩放、把鼠标手势翻译成 VM 调用
/// （点选 / Ctrl 追加 / 框选 / 成组拖动 / 右下角手柄改尺寸 / 左侧图层点选），
/// 以及把「退出编辑器」转成一个事件。属性面板已常驻右栏，不再是右键弹出。
/// </summary>
public partial class LockScreenEditorView : UserControl
{
    /// <summary>工具条上「退出编辑器」被点：视图只发意图，真正关窗由宿主窗口处理。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>画布外面那圈 1px 边框，两侧合计 2px；算可用空间时要扣掉。</summary>
    private const double CanvasFrameThickness = 2;

    /// <summary>组件宽高的下限（设计坐标），避免拖成 0 之后再也点不中。</summary>
    private const double MinDesignSize = 8;

    /// <summary>框选矩形的边长阈值（预览像素）：小于它当作一次点击，不触发框选。</summary>
    private const double MarqueeThreshold = 3;

    private ComponentItemViewModel? _dragItem;
    private bool _dragging;
    private bool _resizing;
    private Point _dragOrigin;
    private double _originX;
    private double _originY;
    private double _originWidth;
    private double _originHeight;

    private bool _marqueeing;
    private bool _marqueeAdditive;
    private Point _marqueeStart;

    // ---- 属性面板里的「画面位置」白框拖动 ----
    /// <summary>按下了白框（鼠标已被白框捕获）；能不能真的改变画面另外看 <c>CanDragVideoCrop</c>。</summary>
    private bool _cropPressed;
    private ComponentItemViewModel? _cropItem;
    private Point _cropDragStart;
    private double _cropOriginOffsetX;
    private double _cropOriginOffsetY;
    private double _cropTravelX;
    private double _cropTravelY;
    private int _cropMoveCount;
    private bool _cropLoggedFirstMove;

    // ---- 画布背景的真实播放（libvlc）----
    private VideoPlaybackSession? _canvasVideoSession;
    private string? _canvasVideoPlayingPath;

    /// <summary>起播请求的代号：换视频 / 卸载视图都会 +1，过期的异步结果直接丢掉。</summary>
    private int _canvasVideoGeneration;

    /// <summary>「视图 Loaded → 视频首帧」的诊断计时（用户反馈编辑器卡顿时看日志）。</summary>
    private readonly System.Diagnostics.Stopwatch _sinceLoaded = new();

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
        ApplyBackgroundBlur();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 「重置为默认布局」会改画布尺寸，缩放比例要跟着重算
        if (e.PropertyName is nameof(LockScreenEditorViewModel.CanvasWidth) or nameof(LockScreenEditorViewModel.CanvasHeight))
            UpdatePreviewScale();

        // 背景模糊半径是「设计稿像素」，要按预览缩放换算成屏幕像素
        if (e.PropertyName is nameof(LockScreenEditorViewModel.CanvasBackgroundBlur)
            or nameof(LockScreenEditorViewModel.PreviewScale))
            ApplyBackgroundBlur();

        // 画布背景换了视频（或切走视频模式）：重开 / 停掉 libvlc 播放会话
        if (e.PropertyName is nameof(LockScreenEditorViewModel.CanvasVideoPath))
            UpdateCanvasVideo();
    }

    /// <summary>
    /// 画布背景层的模糊：与真实遮罩同一套换算（设计稿半径 × 画布缩放）。
    /// 半径为 0 时把 Effect 置空，避免白白多一层离屏渲染。
    /// </summary>
    private void ApplyBackgroundBlur()
    {
        var viewModel = ViewModel;
        var designRadius = viewModel?.CanvasBackgroundBlur ?? 0;
        var scale = viewModel?.PreviewScale ?? 0;

        if (designRadius <= 0 || scale <= 0)
        {
            CanvasBackgroundHost.Effect = null;
            return;
        }

        var radius = designRadius * scale;
        CanvasBackgroundHost.Effect = radius < 0.6
            ? null
            : new BlurEffect { Radius = radius, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };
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

    // ---------------- 画布背景的真实播放（libvlc） ----------------
    // 画布背景不再只显示一张抓出来的静态帧：这里按 VM 给的视频路径开一路 libvlc 播放会话，
    // 帧画在 CanvasVideoLive 那一层（独立于静态帧，见 LockScreenEditorView.xaml）。
    // 关键点：**画面尺寸 / 位置仍由 VM 的 CanvasVideoRect* 决定**（VideoPlacement 同一套公式），
    // 所以填充方式与「画面位置」在编辑器里看到的效果与锁屏遮罩完全一致。
    // 播放器是视图的资源：窗口关掉（Unloaded）就 dispose，不留解码线程。

    /// <summary>按当前 VM 状态决定要不要开 / 换 / 停画布背景的播放会话。</summary>
    private void UpdateCanvasVideo()
    {
        var path = ViewModel?.CanvasVideoPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            StopCanvasVideo();
            return;
        }

        // 同一份视频已经在播：不重启解码（换填充方式 / 拖白框会高频触发这里）
        if (_canvasVideoSession is not null
            && string.Equals(_canvasVideoPlayingPath, path, StringComparison.OrdinalIgnoreCase))
            return;

        StopCanvasVideo();

        _ = StartCanvasVideoAsync(path, _canvasVideoGeneration);
    }

    /// <summary>
    /// 建会话并起播。
    /// <para>
    /// <b>为什么异步</b>：冷启动时建会话会同步触发 libvlc 初始化（加载 106MB 插件，
    /// 本机实测 7.6~8.9 秒）。改动前这一段在视图的 <c>Loaded</c> 里同步跑，
    /// 于是「点开编辑器 → 整个屏幕冻住好几秒」。现在先让界面出来（实测 &lt; 0.5s），
    /// 预热完成后在后台起播，首帧到了再把画面挂上去。
    /// </para>
    /// </summary>
    private async Task StartCanvasVideoAsync(string path, int generation)
    {
        VideoPlaybackSession? session;
        try
        {
            session = await VideoPlaybackService.CreateSessionAsync(Dispatcher).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // 起播只是画面上多一层视频：任何意外都不能让编辑器崩掉
            Log.Warn("编辑器：创建视频会话失败 - " + ex);
            return;
        }

        // 期间换了视频 / 编辑器已经关掉：这次结果没人要
        if (generation != _canvasVideoGeneration || !IsLoaded)
        {
            session?.Dispose();
            return;
        }

        if (session is null)
        {
            Log.Warn("编辑器：画布背景无法播放视频（libvlc 不可用："
                + (VideoPlaybackService.UnavailableReason ?? "未知原因") + "），退回静态帧 - " + path);
            return;
        }

        _canvasVideoSession = session;
        _canvasVideoPlayingPath = path;

        session.Failed += (_, reason) =>
        {
            if (!ReferenceEquals(_canvasVideoSession, session))
                return;

            Log.Warn("编辑器：画布背景的视频播放失败，退回静态帧 - " + reason);
            StopCanvasVideo();
        };

        await PlayCanvasVideoAsync(session, path).ConfigureAwait(true);
    }

    private async Task PlayCanvasVideoAsync(VideoPlaybackSession session, string path)
    {
        var playClock = System.Diagnostics.Stopwatch.StartNew();
        var started = await session.PlayAsync(path, muted: true).ConfigureAwait(true);
        if (!started || !ReferenceEquals(_canvasVideoSession, session))
            return;

        CanvasVideoLive.Source = session.Frame;
        CanvasVideoLiveLayer.Visibility = Visibility.Visible;
        Log.Info($"编辑器：画布背景开始 libvlc 播放 - {path}"
            + $"（源 {session.SourceWidth}×{session.SourceHeight} → 输出 {session.OutputWidth}×{session.OutputHeight}）");
        Log.Info($"编辑器：视图可见 → 视频画面就绪 {_sinceLoaded.Elapsed.TotalMilliseconds:F0} ms"
            + $"（PlayAsync {playClock.Elapsed.TotalMilliseconds:F0} ms）");
    }

    private void StopCanvasVideo()
    {
        // 作废在途的起播（换视频 / 关窗：晚到的会话一律丢弃）
        _canvasVideoGeneration++;

        var session = _canvasVideoSession;
        _canvasVideoSession = null;
        _canvasVideoPlayingPath = null;

        CanvasVideoLive.Source = null;
        CanvasVideoLiveLayer.Visibility = Visibility.Collapsed;

        try
        {
            session?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn("编辑器：停止画布视频播放时出错 - " + ex.Message);
        }
    }

    // ---------------- 缩放 / 尺寸回送 ----------------

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        // 同一个窗口再次显示时要重新订阅（Unloaded 里已经退订）
        Subscribe(viewModel);
        viewModel.StartPreviewClock();
        UpdatePreviewScale();

        // 诊断计时要在起播请求之前开始：这一刻界面已经可见，视频还在后台起播
        _sinceLoaded.Restart();
        Log.Info($"编辑器：界面可见（视图 Loaded），VM 构造 → 画面就绪 {viewModel.MillisecondsSinceCreated:F0} ms");

        UpdateCanvasVideo();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // 窗口关掉了就没有理由继续解码：立刻停掉画布背景的播放
        StopCanvasVideo();
        ViewModel?.StopPreviewClock();
        Unsubscribe();
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>属性面板标题旁的 ✕：面板常驻右栏，这里只取消选中（回到「未选中」提示）。</summary>
    private void PropertyPanelClose_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.ClearSelection();

    /// <summary>
    /// 左栏图层行被点击：普通点击 = 单选，Ctrl+点击 = 追加 / 取消选中（与画布上同一套选中语义）。
    /// 行尾的眼睛开关有自己的 CheckBox 事件，不会冒泡到这里。
    /// </summary>
    private void LayerRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { } viewModel
            || sender is not FrameworkElement { DataContext: ComponentItemViewModel item })
            return;

        e.Handled = true;
        DesignSurface.Focus();
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            viewModel.ToggleSelection(item);
        else
            viewModel.SelectSingle(item);
    }

    private void PreviewHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdatePreviewScale();

    /// <summary>属性面板量到新高度（不同 Kind 的字段数量不同）：把尺寸回送给 VM，让它重算避让位置。</summary>
    private void PropertyPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ViewModel is { } viewModel)
            viewModel.SetPropertyPanelSize(e.NewSize.Width, e.NewSize.Height);
    }

    private void UpdatePreviewScale()
    {
        if (ViewModel is not { } viewModel)
            return;

        var width = PreviewHost.ActualWidth - CanvasFrameThickness;
        var height = PreviewHost.ActualHeight - CanvasFrameThickness;
        if (width <= 0 || height <= 0)
            return;

        viewModel.SetPreviewScale(Math.Min(width / viewModel.CanvasWidth, height / viewModel.CanvasHeight));

        // 属性面板的避让算的是整个根视觉的尺寸（面板层和画布层一样大）
        var hostWidth = Root.ActualWidth > 0 ? Root.ActualWidth : width;
        var hostHeight = Root.ActualHeight > 0 ? Root.ActualHeight : height;
        viewModel.SetHostSize(hostWidth, hostHeight);

        ApplyBackgroundBlur();
    }

    /// <summary>
    /// Esc 的第一处理人：框选进行中就取消框选；否则返回 false 由宿主窗口关窗。
    /// 属性面板已常驻右栏，不再占用一次 Esc。
    /// </summary>
    public bool TryHandleEscape()
    {
        if (_marqueeing)
        {
            AbortMarquee();
            return true;
        }

        return false;
    }

    // ---------------- 左键：点选 / 框选 / 拖动 ----------------

    private void PreviewHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 画布之外（黑边）按下等同于点空白处
        if (ViewModel is not { } viewModel)
            return;

        DesignSurface.Focus();
        e.Handled = true;
        viewModel.ClosePropertyPanel();
        viewModel.ClearSelection();
    }

    private void PreviewHost_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 右键落在画布外的黑边上：只关面板，不动选中
        e.Handled = true;
        ViewModel?.ClosePropertyPanel();
    }

    private void DesignSurface_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        e.Handled = true;
        var item = FindItem(e.OriginalSource as DependencyObject);
        if (item is null)
        {
            viewModel.ClosePropertyPanel();
            viewModel.ClearSelection();
            return;
        }

        // 属性面板常驻右栏：右键组件把它设为单选，右侧随即显示它的属性（多选时右键会收敛为单选）
        viewModel.SelectSingle(item);
    }

    private void DesignSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        // 点击画布（包括开始拖动）把键盘焦点从属性面板的文本框移过来，
        // 否则之后按 Ctrl+Z 仍然是 TextBox 自己的撤销，编辑器的 Undo 收不到。
        DesignSurface.Focus();

        var source = e.OriginalSource as DependencyObject;
        var item = FindItem(source);
        var additive = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        if (item is null)
        {
            // 空白处按下：关面板，然后开始框选（Ctrl 时是追加框选）
            e.Handled = true;
            viewModel.ClosePropertyPanel();
            if (!additive)
                viewModel.ClearSelection();

            StartMarquee(e, additive);
            return;
        }

        if (e.ClickCount >= 2)
        {
            // 双击 = 选中这一项（属性已在常驻右栏里），不进入拖动，免得手一抖离开原位
            e.Handled = true;
            viewModel.SelectSingle(item);
            return;
        }

        viewModel.SelectForDrag(item, additive);
        e.Handled = true;

        var scale = viewModel.PreviewScale;
        if (scale <= 0)
            return;

        var position = e.GetPosition(DesignSurface);
        _dragItem = item;
        _resizing = IsResizeHandle(source) && viewModel.SelectionCount == 1;
        _dragOrigin = new Point(position.X / scale, position.Y / scale);
        _originX = item.X;
        _originY = item.Y;
        _originWidth = item.Width;
        _originHeight = item.Height;
        viewModel.BeginGroupDrag();
        _dragging = true;
        DesignSurface.CaptureMouse();
    }

    private void DesignSurface_MouseMove(object sender, MouseEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        if (_marqueeing)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                AbortMarquee();
                return;
            }

            ShowMarquee(_marqueeStart, e.GetPosition(DesignSurface));
            e.Handled = true;
            return;
        }

        if (!_dragging || _dragItem is not { } item)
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
            // 改尺寸只作用于主选中项（多选时手柄不参与缩放，拖动是整组平移）
            item.Width = Math.Max(MinDesignSize, Math.Round(_originWidth + deltaX));
            item.Height = Math.Max(MinDesignSize, Math.Round(_originHeight + deltaY));
        }
        else
        {
            // 整组平移：VM 按开始拖动时记下的坐标 + 增量回写
            viewModel.DragSelectionBy(deltaX, deltaY);
        }

        e.Handled = true;
    }

    private void DesignSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_marqueeing)
        {
            FinishMarquee(e);
            return;
        }

        EndDrag();
    }

    private void DesignSurface_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_marqueeing)
            AbortMarquee();

        EndDrag(releaseCapture: false);
    }

    private void EndDrag(bool releaseCapture = true)
    {
        if (!_dragging)
            return;

        _dragging = false;
        _dragItem = null;
        _resizing = false;
        ViewModel?.EndGroupDrag();

        if (releaseCapture && DesignSurface.IsMouseCaptured)
            DesignSurface.ReleaseMouseCapture();
    }

    // ---------------- 画面位置：拖动白框 ----------------
    // 白框的几何（尺寸 / 可移动范围）由 Core 的 VideoCropGeometry 算好并绑到 Border 上，
    // 这里只做一件事：把鼠标位移 ÷ 可移动范围换算成 0~1 的 offset 增量。
    // 用「按下时记下起点」的方式（与画布拖动组件同一套做法），避免逐帧累积误差。

    /// <summary>
    /// 白框按下。**无论当前填充方式能不能裁切都进来**（白框不再绑 <c>IsEnabled</c>）——
    /// 之前那一版把 <c>IsEnabled</c> 绑到 <c>IsVideoCropEnabled</c>，而 WPF 对禁用元素不做输入命中测试，
    /// 鼠标按下连事件都到不了这里，用户看到的就是「白框完全拖不动，也没人告诉我为什么」。
    /// 现在拖不动会明确说出来（属性面板 + 工具条状态行），并给一键切到「铺满并裁切」的入口。
    /// </summary>
    private void VideoCropThumb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel?.SelectedItem is not { } item)
            return;

        e.Handled = true;

        _cropPressed = true;
        _cropItem = item;
        _cropDragStart = e.GetPosition(VideoCropThumb);
        _cropOriginOffsetX = item.BackgroundVideoOffsetX;
        _cropOriginOffsetY = item.BackgroundVideoOffsetY;
        _cropTravelX = item.CropTravelX;
        _cropTravelY = item.CropTravelY;
        _cropMoveCount = 0;
        _cropLoggedFirstMove = false;

        // 诊断日志：用户反馈「白框拖不动」时，先看这一行就知道按没按到、为什么拖不动
        Log.Info($"编辑器：白框按下 stretch={item.BackgroundVideoStretch}"
            + $" 视频={item.VideoPixelSizeText} travel=({_cropTravelX:0.#},{_cropTravelY:0.#})"
            + $" 可拖={item.CanDragVideoCrop} offset=({_cropOriginOffsetX:0.###},{_cropOriginOffsetY:0.###})");

        if (!item.CanDragVideoCrop)
        {
            var reason = item.IsVideoCropAvailable
                ? Loc.Get("editor.cropBlocked.sizeUnknown")
                : Loc.Get("editor.cropBlocked.noTravel");
            item.ReportVideoCropBlocked(reason);
            ViewModel?.ReportVideoCropBlocked(reason);
        }

        VideoCropThumb.CaptureMouse();
    }

    private void VideoCropThumb_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_cropPressed || _cropItem is not { } item)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndCropDrag();
            return;
        }

        e.Handled = true;
        _cropMoveCount++;

        // 拖不动（方式不裁切 / 尺寸未知）：位移不写回，但日志里留一次「确实收到事件」的证据
        if (!item.CanDragVideoCrop)
        {
            if (!_cropLoggedFirstMove)
            {
                _cropLoggedFirstMove = true;
                Log.Info("编辑器：白框收到 MouseMove 但当前不可拖（CanDragVideoCrop=false），位移已忽略");
            }

            return;
        }

        var position = e.GetPosition(VideoCropThumb);
        var beforeX = item.BackgroundVideoOffsetX;
        var beforeY = item.BackgroundVideoOffsetY;

        // 可移动范围为 0 的方向（画面没有溢出）不参与拖动：位移除以 0 会得到无穷大
        if (_cropTravelX > 0.5)
            item.BackgroundVideoOffsetX = _cropOriginOffsetX + (position.X - _cropDragStart.X) / _cropTravelX;

        if (_cropTravelY > 0.5)
            item.BackgroundVideoOffsetY = _cropOriginOffsetY + (position.Y - _cropDragStart.Y) / _cropTravelY;

        var changed = Math.Abs(item.BackgroundVideoOffsetX - beforeX) > 0.000001
                      || Math.Abs(item.BackgroundVideoOffsetY - beforeY) > 0.000001;

        if (changed)
        {
            // 拖动真的改变了画面：把过时的「拖不动」提示撤掉
            item.ClearVideoCropNotice();
            ViewModel?.ClearVideoCropStatus();

            if (!_cropLoggedFirstMove)
            {
                _cropLoggedFirstMove = true;
                Log.Info($"编辑器：白框开始生效 offset=({_cropOriginOffsetX:0.###},{_cropOriginOffsetY:0.###}) → "
                    + $"({item.BackgroundVideoOffsetX:0.###},{item.BackgroundVideoOffsetY:0.###})"
                    + $" 鼠标位移=({position.X - _cropDragStart.X:0.#},{position.Y - _cropDragStart.Y:0.#})");
            }
        }
    }

    private void VideoCropThumb_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_cropPressed)
            return;

        e.Handled = true;
        EndCropDrag();
    }

    private void VideoCropThumb_LostMouseCapture(object sender, MouseEventArgs e) => EndCropDrag(releaseCapture: false);

    private void EndCropDrag(bool releaseCapture = true)
    {
        if (!_cropPressed)
            return;

        _cropPressed = false;
        var item = _cropItem;
        _cropItem = null;

        if (releaseCapture && VideoCropThumb.IsMouseCaptured)
            VideoCropThumb.ReleaseMouseCapture();

        if (item is null)
            return;

        // 诊断日志：一次拖动结束时的总结（鼠标事件数 + offset 起止）——用户反馈拖不动时看这一行
        Log.Info($"编辑器：白框松开 移动事件={_cropMoveCount} 生效={_cropLoggedFirstMove}"
            + $" offset=({_cropOriginOffsetX:0.###},{_cropOriginOffsetY:0.###}) → "
            + $"({item.BackgroundVideoOffsetX:0.###},{item.BackgroundVideoOffsetY:0.###})");
    }

    // ---------------- 框选 ----------------

    private void StartMarquee(MouseButtonEventArgs e, bool additive)
    {
        _marqueeStart = e.GetPosition(DesignSurface);
        _marqueeAdditive = additive;
        _marqueeing = true;
        ShowMarquee(_marqueeStart, _marqueeStart);
        DesignSurface.CaptureMouse();
    }

    private void ShowMarquee(Point from, Point to)
    {
        var x = Math.Min(from.X, to.X);
        var y = Math.Min(from.Y, to.Y);
        var width = Math.Abs(from.X - to.X);
        var height = Math.Abs(from.Y - to.Y);

        Canvas.SetLeft(MarqueeBox, x);
        Canvas.SetTop(MarqueeBox, y);
        MarqueeBox.Width = width;
        MarqueeBox.Height = height;
        MarqueeBox.Visibility = width >= 1 || height >= 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FinishMarquee(MouseButtonEventArgs e)
    {
        var end = e.GetPosition(DesignSurface);
        var start = _marqueeStart;
        var additive = _marqueeAdditive;
        var scale = ViewModel?.PreviewScale ?? 0;

        _marqueeing = false;
        MarqueeBox.Visibility = Visibility.Collapsed;
        if (DesignSurface.IsMouseCaptured)
            DesignSurface.ReleaseMouseCapture();

        if (scale <= 0)
            return;

        // 预览像素 → 设计坐标；太小的矩形当作一次点击，不改变选中
        var width = Math.Abs(start.X - end.X);
        var height = Math.Abs(start.Y - end.Y);
        if (width < MarqueeThreshold && height < MarqueeThreshold)
            return;

        var x = Math.Min(start.X, end.X) / scale;
        var y = Math.Min(start.Y, end.Y) / scale;
        ViewModel?.SelectInRect(x, y, width / scale, height / scale, additive);
    }

    private void AbortMarquee()
    {
        _marqueeing = false;
        MarqueeBox.Visibility = Visibility.Collapsed;

        if (DesignSurface.IsMouseCaptured)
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

    private void ManageProfiles_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.Owner is not { } owner)
            return;

        var dialog = new LockScreenProfileManagerWindow(owner) { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
    }

}
