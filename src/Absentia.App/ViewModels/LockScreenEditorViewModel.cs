using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Absentia.App.Localization;
using Absentia.App.Mvvm;
using Absentia.App.Services;
using Absentia.Core;

namespace Absentia.App.ViewModels;

/// <summary>
/// 锁屏布局编辑器的 ViewModel（宿主是全屏窗口 <c>LockScreenEditorWindow</c>）：
/// 持有画布上的组件集合、选中集与工具条命令。
/// <para>
/// 设计要点：
/// </para>
/// <list type="bullet">
/// <item>编辑器打开时复制一份 <see cref="LockScreenLayout"/>（见 <see cref="LockScreenComponentFactory.Clone"/>），
/// 因此设置窗口「取消」不会把改动写回内存里的设置对象；</item>
/// <item>每个 <see cref="ComponentItemViewModel"/> 直接包着模型对象，属性面板的双向绑定改的就是模型，
/// 画布预览从模型派生，所以「改哪里、画布上立刻变」不需要额外的同步代码；</item>
/// <item>画布缩放只在视图层：<see cref="PreviewScale"/> 由视图按可用空间算好送进来，
/// 模型里始终是 3413×1440 的设计坐标；</item>
/// <item>选中是一个集合（Ctrl+点击 累加、空白处拖框选），单选时属性面板显示整份属性，
/// 多选时只显示「N 个组件」与共有属性，拖动则整组一起移动；</item>
/// <item>属性面板不再是常驻的右侧栏，而是右键组件时在鼠标位置弹出来的浮动卡片，
/// 位置由 <see cref="PlacePropertyPanel"/> 按窗口大小避让边缘。</item>
/// </list>
/// </summary>
public sealed partial class LockScreenEditorViewModel : ObservableObject
{
    private static ComponentKindOption[] Kinds =>
    [
        new(ComponentKind.Brand, Loc.Get("component.kind.brand")),
        new(ComponentKind.Clock, Loc.Get("component.kind.clock")),
        new(ComponentKind.Date, Loc.Get("component.kind.date")),
        new(ComponentKind.Status, Loc.Get("component.kind.status")),
        new(ComponentKind.Subtitle, Loc.Get("component.kind.subtitle")),
        new(ComponentKind.Hint, Loc.Get("component.kind.hint")),
        new(ComponentKind.ModeLabel, Loc.Get("component.kind.modelabel")),
        new(ComponentKind.Text, Loc.Get("editor.prop.text")),
        new(ComponentKind.Background, Loc.Get("common.background")),
    ];

    /// <summary>属性面板与鼠标锚点之间的间距（屏幕像素）。</summary>
    private const double PanelGap = 12;

    /// <summary>属性面板距窗口边缘的最小留白（屏幕像素）。</summary>
    private const double PanelEdge = 8;

    /// <summary>属性面板宽度（屏幕像素）：视图绑定它，定位算法也用它，避免两处写字面量。</summary>
    private const double PanelWidth = 340;

    private readonly Action<LockScreenLayout>? _saveLayout;
    private readonly DispatcherTimer _previewClock;

    /// <summary>当前选中的组件，顺序即点选顺序；最后一个是「主选中」（单选属性面板显示它）。</summary>
    private readonly List<ComponentItemViewModel> _selection = [];

    /// <summary>成组拖动开始时记下的原始坐标；拖动过程中只按增量回写，避免误差累积。</summary>
    private readonly List<DragOrigin> _dragOrigins = [];

    private ComponentItemViewModel? _selectedItem;
    private ComponentKindOption _selectedAddKind;
    private double _canvasWidth = 3413;
    private double _canvasHeight = 1440;
    private double _previewScale = 0.2;
    private string _statusText = string.Empty;
    private bool _statusIsError;
    private bool _isDirty;
    private DateTime _now = DateTime.Now;

    // ---- 右键属性面板的状态：是否打开、锚点、面板自身量到的尺寸、宿主可用尺寸 ----
    private bool _isPropertyPanelOpen;
    private Point _panelAnchor;
    private double _panelX;
    private double _panelY;
    private double _panelHeight = 320;
    private double _hostWidth = 1920;
    private double _hostHeight = 1080;

    // ---- 画布背景预览（与遮罩用同一套规则，见 OverlayViewModel.RefreshBackground）----
    private Brush _canvasBackgroundBrush = Brushes.Transparent;
    private ImageSource? _canvasBackgroundImage;
    private ImageSource? _canvasBackgroundFrame;

    // 视频壁纸在画布 / 裁剪缩略图上显示的画面：**从视频里抓的真实帧**（抓不到才退回 WE 缩略图）
    private ImageSource? _canvasVideoImage;
    private bool _canvasVideoImageIsFallback;
    private bool _canvasVideoFrameLoading;
    private string _canvasVideoFrameStatus = string.Empty;
    private string? _canvasVideoFrameKey;
    private int _canvasVideoFrameRequest;
    private readonly VideoFrameService _videoFrameService;

    private string _canvasVideoStretch = LockScreenBackground.DefaultVideoStretch;
    private string? _canvasVideoPath;
    private double _canvasVideoOffsetX = VideoOffset.Default;
    private double _canvasVideoOffsetY = VideoOffset.Default;
    private double _canvasBackgroundOpacity = 1.0;
    private double _canvasBackgroundBlur;
    private bool _canvasShowColor;
    private bool _canvasShowImage;
    private bool _canvasShowWallpaper;
    private bool _canvasShowVideoPreview;
    private bool _canvasShowTransparent;

    // 视频壁纸的「真实画面」矩形：视频宽高从 mp4 头里读，矩形按填充方式 + offset 算（见 VideoPlacement）
    private int _canvasVideoWidth;
    private int _canvasVideoHeight;
    private double _canvasVideoRectX;
    private double _canvasVideoRectY;
    private double _canvasVideoRectWidth;
    private double _canvasVideoRectHeight;

    /// <summary>上一次读 mp4 头用的「路径 + 修改时间」：拖白框会高频重算，同一文件不该反复读盘。</summary>
    private string? _canvasVideoSizeKey;

    /// <summary>上一次用 libvlc 解析尺寸的文件键 / 请求号（与 mp4 头那条路互不干扰）。</summary>
    private string? _canvasVideoSizeProbeKey;
    private int _canvasVideoSizeProbe;

    /// <summary>回 UI 线程用（抓帧 / libvlc 解析都在后台线程跑）。</summary>
    private readonly Dispatcher _dispatcher;

    /// <summary>
    /// 从 VM 构造（= 打开设置页时）开始计时的诊断表。
    /// 用户反馈「编辑器出来卡好几秒」时，日志里这几行能量出每一段各花多久。
    /// </summary>
    private readonly System.Diagnostics.Stopwatch _sinceCreated = System.Diagnostics.Stopwatch.StartNew();

    private bool _canvasWallpaperAttached;

    /// <param name="layout">要编辑的布局（会被复制，不会改到传进来的实例）。</param>
    /// <param name="saveLayout">工具条「保存」的实现（由 SettingsViewModel 注入：写 settings.json + ApplySettings）。</param>
    public LockScreenEditorViewModel(LockScreenLayout? layout = null, Action<LockScreenLayout>? saveLayout = null)
    {
        _saveLayout = saveLayout;

        var source = layout ?? LockScreenLayout.Default();
        _canvasWidth = source.CanvasWidth > 0 ? source.CanvasWidth : 3413;
        _canvasHeight = source.CanvasHeight > 0 ? source.CanvasHeight : 1440;

        _selectedAddKind = Kinds[^1];

        AddCommand = new RelayCommand(AddSelectedKind);
        AddBackgroundCommand = new RelayCommand(AddOrSelectBackground);
        DeleteCommand = new RelayCommand(DeleteSelected, () => HasSelection);
        ResetCommand = new RelayCommand(ResetToDefault);
        SaveCommand = new RelayCommand(Save);
        PreviewCommand = new RelayCommand(PreviewCurrentLayout);
        AlignCommand = new RelayCommand<string>(AlignSelection, _ => HasSelection);
        DistributeCommand = new RelayCommand<string>(DistributeSelection, _ => SelectionCount >= 3);
        UndoCommand = new RelayCommand(Undo, () => CanUndo);
        RedoCommand = new RelayCommand(Redo, () => CanRedo);
        SetMultiAlignCommand = new RelayCommand<string>(SetMultiAlign);

        // 抓帧是后台活，结果要回到 UI 线程；这里必须拿到「真正在跑消息泵」的那个 Dispatcher
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _videoFrameService = new VideoFrameService(_dispatcher);

        foreach (var component in source.Components)
            AddItem(new ComponentItemViewModel(LockScreenComponentFactory.Clone(component), _previewScale));

        _previewClock = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _previewClock.Tick += (_, _) => RefreshPreviews();

        RefreshPreviews();
        RefreshCanvasBackground();
        ResetHistory();

        // 诊断：构造本身花了多久（附件 / 背景 / 视频帧请求都在这一步发起）
        Log.Info($"编辑器：ViewModel 构造完成，用时 {_sinceCreated.Elapsed.TotalMilliseconds:F0} ms");
    }

    /// <summary>从「打开设置页构造 VM」到现在过了多少毫秒（诊断日志用）。</summary>
    public double MillisecondsSinceCreated => _sinceCreated.Elapsed.TotalMilliseconds;

    /// <summary>设置页 ViewModel：顶部「锁屏配置」下拉共享它的配置列表与当前选中项。</summary>
    public SettingsViewModel? Owner { get; set; }

    /// <summary>
    /// 切换到另一套锁屏配置时，由 SettingsViewModel 调用：原地替换画布组件，
    /// 保留同一个 VM 实例（窗口 DataContext、预览时钟和视图订阅都不用重挂）。
    /// </summary>
    public void LoadLayout(LockScreenLayout layout, string? statusText = null)
    {
        ArgumentNullException.ThrowIfNull(layout);

        ClearSelection();
        foreach (var item in Components.ToList())
            RemoveItem(item);
        _dragOrigins.Clear();

        CanvasWidth = layout.CanvasWidth > 0 ? layout.CanvasWidth : LockScreenLayout.BaseCanvasWidth;
        CanvasHeight = layout.CanvasHeight > 0 ? layout.CanvasHeight : LockScreenLayout.BaseCanvasHeight;

        if (layout.Components is not null)
            foreach (var component in layout.Components)
                AddItem(new ComponentItemViewModel(LockScreenComponentFactory.Clone(component), _previewScale));

        RefreshPreviews();
        RefreshCanvasBackground();
        IsDirty = false;
        _showingVideoCropStatus = false;
        StatusText = statusText ?? Loc.Get("editor.status.profileLoaded");
        StatusIsError = false;
        Log.Info($"编辑器：已加载锁屏配置（{Components.Count} 个组件）");
        ResetHistory();
    }

    // ---------------- 画布 ----------------

    /// <summary>设计稿宽度（设计坐标 = 主屏物理像素）。启动时按主屏对齐；重置默认 / 换屏时按比例缩放。</summary>
    public double CanvasWidth
    {
        get => _canvasWidth;
        private set
        {
            if (Math.Abs(_canvasWidth - value) < 0.001)
                return;

            _canvasWidth = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PreviewCanvasWidth));
            RefreshCanvasVideoBounds();
            foreach (var item in Components)
                item.SetCanvasSize(_canvasWidth, _canvasHeight);
        }
    }

    /// <summary>设计稿高度（坐标单位，不是像素）。</summary>
    public double CanvasHeight
    {
        get => _canvasHeight;
        private set
        {
            if (Math.Abs(_canvasHeight - value) < 0.001)
                return;

            _canvasHeight = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PreviewCanvasHeight));
            RefreshCanvasVideoBounds();
            foreach (var item in Components)
                item.SetCanvasSize(_canvasWidth, _canvasHeight);
        }
    }

    /// <summary>设计坐标 → 预览像素 的比例；由视图按可用空间计算后调用 <see cref="SetPreviewScale"/>。</summary>
    public double PreviewScale => _previewScale;

    /// <summary>画布实际像素宽（给画布元素与容器用）。</summary>
    public double PreviewCanvasWidth => Math.Round(CanvasWidth * _previewScale, 2);

    public double PreviewCanvasHeight => Math.Round(CanvasHeight * _previewScale, 2);

    public ObservableCollection<ComponentItemViewModel> Components { get; } = [];

    public IReadOnlyList<ComponentKindOption> AddKindOptions => Kinds;

    /// <summary>「添加组件」下拉当前选的 Kind。</summary>
    public ComponentKindOption SelectedAddKind
    {
        get => _selectedAddKind;
        set
        {
            if (value is not null)
                SetProperty(ref _selectedAddKind, value);
        }
    }

    // ---------------- 选中（单选 / 多选） ----------------

    /// <summary>当前选中的组件（顺序即点选顺序）。画布上每个选中项都画高亮框。</summary>
    public IReadOnlyList<ComponentItemViewModel> SelectedItems => _selection;

    /// <summary>主选中项：单选属性面板绑定它，多选时是最后点中的那个。</summary>
    public ComponentItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (value is null)
            {
                ClearSelection();
                return;
            }

            SelectSingle(value);
        }
    }

    public int SelectionCount => _selection.Count;

    public bool HasSelection => _selection.Count > 0;

    public bool HasSingleSelection => _selection.Count == 1;

    /// <summary>多选：属性面板切成「N 个组件 + 共有属性」的紧凑视图。</summary>
    public bool HasMultipleSelection => _selection.Count > 1;

    public bool NoSelection => _selection.Count == 0;

    /// <summary>工具条上的选中摘要：「未选中」/「「时钟」」/「3 个组件」。</summary>
    public string SelectionSummary => _selection.Count switch
    {
        0 => Loc.Get("editor.selection.none"),
        1 => Loc.Format("editor.selection.singleFormat", _selection[0].KindLabel),
        var count => Loc.Format("editor.selection.countFormat", count.ToString(CultureInfo.InvariantCulture)),
    };

    /// <summary>属性面板标题：单选时是「组件属性」，多选时是「N 个组件」。</summary>
    public string PropertyPanelTitle => _selection.Count > 1
        ? SelectionSummary
        : Loc.Get("editor.property.title");

    /// <summary>
    /// 多选时属性面板里的一行说明：「提示卡片、状态标题」。
    /// 种类去重，超过 4 种只显示前 4 种再跟一个「等」。
    /// </summary>
    public string MultiSelectionKindsText
    {
        get
        {
            if (_selection.Count == 0)
                return string.Empty;

            var labels = _selection.Select(item => item.KindLabel).Distinct().ToList();
            var shown = string.Join(Loc.Get("editor.selection.labelSeparator"), labels.Take(4));
            return labels.Count > 4 ? shown + Loc.Get("editor.selection.moreSuffix") : shown;
        }
    }

    /// <summary>对齐候选项（所有组件共用一套）。</summary>
    public IReadOnlyList<AlignOption> AlignOptions => ComponentItemViewModel.AlignChoices;

    /// <summary>有未保存的修改（拖拽、属性面板、增删、重置、对齐都会置位）。</summary>
    public bool IsDirty
    {
        get => _isDirty;
        private set => SetProperty(ref _isDirty, value);
    }

    /// <summary>工具条下方的状态行。</summary>
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>状态行现在显示的是不是「白框拖不动」那条（用于只在需要时清掉它）。</summary>
    private bool _showingVideoCropStatus;

    /// <summary>
    /// 视图在「白框按下但拖不动」时调用：把原因写到工具条状态行。
    /// <para>
    /// 为什么还要写状态行：属性面板里那段说明可能正好被滚出视野，
    /// 用户按下去没反应又看不到解释，就会以为坏了。状态行一直在屏幕底部。
    /// </para>
    /// </summary>
    /// <param name="message">给人看的原因（已完整成句）。</param>
    public void ReportVideoCropBlocked(string message)
    {
        StatusText = message;
        StatusIsError = true;
        _showingVideoCropStatus = true;
    }

    /// <summary>拖动真的生效了：把状态行上那条「拖不动」撤掉（别的提示不动）。</summary>
    public void ClearVideoCropStatus()
    {
        if (!_showingVideoCropStatus)
            return;

        _showingVideoCropStatus = false;
        StatusText = string.Empty;
        StatusIsError = false;
    }

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    // ---------------- 命令 ----------------

    public RelayCommand AddCommand { get; }

    /// <summary>「背景」按钮：没有背景组件就加一个，有就选中它（背景在画布上只是一枚标记）。</summary>
    public RelayCommand AddBackgroundCommand { get; }

    public RelayCommand DeleteCommand { get; }

    public RelayCommand ResetCommand { get; }

    public RelayCommand SaveCommand { get; }

    /// <summary>用当前编辑中的布局（含未保存改动）启动一次全屏锁屏预览。</summary>
    public RelayCommand PreviewCommand { get; }

    /// <summary>对齐命令，参数是 "Left" / "Center" / "Right" / "Top" / "Middle" / "Bottom"。</summary>
    public RelayCommand<string> AlignCommand { get; }

    /// <summary>等间距分布命令，参数是 "Horizontal" / "Vertical"（至少 3 个选中才可用）。</summary>
    public RelayCommand<string> DistributeCommand { get; }

    // ---------------- 选中操作（视图的手势翻译成这些调用） ----------------

    /// <summary>只选中一个（普通左键点击）。</summary>
    public void SelectSingle(ComponentItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        SetSelection([item]);
    }

    /// <summary>Ctrl+点击：已选中就取消，否则追加到选中集。</summary>
    public void ToggleSelection(ComponentItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (_selection.Remove(item))
        {
            item.IsSelected = false;
            _selectedItem = _selection.Count > 0 ? _selection[^1] : null;

            if (_selection.Count == 0)
                ClosePropertyPanel();

            RaiseSelectionChanged();
            return;
        }

        SetSelection([.. _selection, item]);
    }

    /// <summary>
    /// 按住鼠标准备拖动时的选中规则：Ctrl 追加；点到已选中项时**保留整组**（这样拖动是整组移动），
    /// 只把主选中换成它；点到未选中项则是普通单选。
    /// </summary>
    public void SelectForDrag(ComponentItemViewModel item, bool additive)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (additive)
        {
            if (!_selection.Contains(item))
                SetSelection([.. _selection, item]);

            return;
        }

        if (!_selection.Contains(item))
        {
            SelectSingle(item);
            return;
        }

        if (!ReferenceEquals(_selectedItem, item))
        {
            _selectedItem = item;
            RaiseSelectionChanged();
        }
    }

    /// <summary>清空选中（点画布空白处 / 删除后 / 重置）。</summary>
    public void ClearSelection()
    {
        if (_selection.Count > 0)
        {
            foreach (var item in _selection)
                item.IsSelected = false;

            _selection.Clear();
            _selectedItem = null;
        }

        // 面板总是要关：它可能是从一个已经被删除的组件上打开的
        ClosePropertyPanel();

        if (_selection.Count == 0)
            RaiseSelectionChanged();
    }

    /// <summary>
    /// 框选：参数是**设计坐标**的矩形。与矩形相交的组件都会被选中；
    /// <paramref name="additive"/> 为 true 时（Ctrl 框选）追加而不是替换。
    /// </summary>
    public void SelectInRect(double x, double y, double width, double height, bool additive = false)
    {
        if (width < 0)
        {
            x += width;
            width = -width;
        }

        if (height < 0)
        {
            y += height;
            height = -height;
        }

        var hits = Components
            .Where(item => item.X < x + width && x < item.X + item.Width &&
                           item.Y < y + height && y < item.Y + item.Height)
            .ToList();

        if (additive)
            SetSelection([.. _selection, .. hits]);
        else
            SetSelection(hits);
    }

    /// <summary>成组拖动的起点：记下当前选中集的原始坐标。</summary>
    public void BeginGroupDrag()
    {
        _dragOrigins.Clear();
        foreach (var item in _selection)
            _dragOrigins.Add(new DragOrigin(item, item.X, item.Y));
    }

    /// <summary>成组拖动：所有选中项按设计坐标增量平移（视图把像素增量换算成设计坐标后调用）。</summary>
    public void DragSelectionBy(double deltaX, double deltaY)
    {
        if (_dragOrigins.Count == 0)
            return;

        foreach (var origin in _dragOrigins)
        {
            origin.Item.X = Math.Round(origin.X + deltaX);
            origin.Item.Y = Math.Round(origin.Y + deltaY);
        }
    }

    /// <summary>拖动结束：丢掉起点快照。</summary>
    public void EndGroupDrag() => _dragOrigins.Clear();

    // ---------------- 多选共有属性（属性面板的多选视图） ----------------

    /// <summary>多选时的字号输入框；各组件不一致时显示空串。</summary>
    public string MultiFontSizeText
    {
        get => CommonValue(item => item.FontSizeText) ?? string.Empty;
        set
        {
            if (_selection.Count < 2 || !TryParseNumber(value, out var size))
                return;

            foreach (var item in _selection)
                item.FontSize = size;

            NotifyMultiSelectionProperties();
        }
    }

    /// <summary>多选时的颜色输入框；各组件不一致时显示空串。</summary>
    public string MultiColor
    {
        get => CommonValue(item => item.Color) ?? string.Empty;
        set
        {
            if (_selection.Count < 2 || string.IsNullOrWhiteSpace(value))
                return;

            foreach (var item in _selection)
                item.Color = value;

            NotifyMultiSelectionProperties();
        }
    }

    /// <summary>多选时的对齐下拉；各组件不一致时为 null（下拉显示空）。</summary>
    public AlignOption? MultiSelectedAlign
    {
        get
        {
            var common = CommonValue(item => item.Align);
            if (common is null || _selection.Count == 0)
                return null;

            return _selection[0].AlignOptions
                .FirstOrDefault(option => string.Equals(option.Value, common, StringComparison.OrdinalIgnoreCase));
        }
        set
        {
            if (value is null || _selection.Count < 2)
                return;

            foreach (var item in _selection)
                item.Align = value.Value;

            NotifyMultiSelectionProperties();
        }
    }

    /// <summary>多选时的「在锁屏上可见」三态勾选框：混合状态是 null。</summary>
    public bool? MultiVisible
    {
        get
        {
            if (_selection.Count == 0)
                return null;

            var first = _selection[0].Visible;
            return _selection.All(item => item.Visible == first) ? first : null;
        }
        set
        {
            // 三态勾选框被点到「不确定」时忽略这次输入，但仍然回弹一次绑定，
            // 否则勾选框会停在 null 上而实际所有组件仍是同一个值。
            if (value is null || _selection.Count < 2)
            {
                NotifyMultiSelectionProperties();
                return;
            }

            foreach (var item in _selection)
                item.Visible = value.Value;

            NotifyMultiSelectionProperties();
        }
    }

    // ---------------- 右键属性面板 ----------------

    /// <summary>面板是否打开（右键组件打开，点画布空白处 / Esc / 再右键关闭）。</summary>
    public bool IsPropertyPanelOpen => _isPropertyPanelOpen;

    /// <summary>面板左上角的屏幕 X（根视觉的坐标系）。</summary>
    public double PropertyPanelX => _panelX;

    public double PropertyPanelY => _panelY;

    /// <summary>面板宽度（屏幕像素，视图绑定它）。</summary>
    public double PropertyPanelWidth => PanelWidth;

    /// <summary>面板最大高度：窗口高度减两侧留白，内容超高时面板内部滚动。</summary>
    public double PropertyPanelMaxHeight => Math.Max(180, _hostHeight - PanelEdge * 2);

    /// <summary>打开面板并把它摆在锚点旁边（右键 / 双击组件时调用）。</summary>
    public void OpenPropertyPanel(ComponentItemViewModel item, Point anchor)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (!_selection.Contains(item))
            SetSelection([item]);

        _panelAnchor = anchor;
        SetPropertyPanelOpen(true);
        PlacePropertyPanel();
    }

    /// <summary>再右键同一个组件：面板已经为它打开时收起，否则打开。</summary>
    public void TogglePropertyPanel(ComponentItemViewModel item, Point anchor)
    {
        if (_isPropertyPanelOpen && _selection.Count == 1 && ReferenceEquals(_selectedItem, item))
        {
            ClosePropertyPanel();
            return;
        }

        OpenPropertyPanel(item, anchor);
    }

    /// <summary>保持面板打开、只换锚点（选中项变化后让面板跟手）。</summary>
    public void RevealPropertyPanel(Point anchor)
    {
        if (!_isPropertyPanelOpen)
            return;

        _panelAnchor = anchor;
        PlacePropertyPanel();
    }

    /// <summary>关闭面板（点画布空白处 / Esc / 再右键 / 删除选中后）。</summary>
    public void ClosePropertyPanel()
    {
        if (!_isPropertyPanelOpen)
            return;

        SetPropertyPanelOpen(false);
    }

    /// <summary>宿主（根视觉）尺寸变化：用于避让边缘重算位置。</summary>
    public void SetHostSize(double width, double height)
    {
        if (width <= 0 || height <= 0)
            return;

        if (Math.Abs(width - _hostWidth) < 0.5 && Math.Abs(height - _hostHeight) < 0.5)
            return;

        _hostWidth = width;
        _hostHeight = height;
        OnPropertyChanged(nameof(PropertyPanelMaxHeight));

        if (_isPropertyPanelOpen)
            PlacePropertyPanel();
    }

    /// <summary>视图量到面板实际高度后回送（不同 Kind 的字段数量不同，面板高度会变）。</summary>
    public void SetPropertyPanelSize(double width, double height)
    {
        if (width <= 0 || height <= 0)
            return;

        if (Math.Abs(height - _panelHeight) < 0.5)
            return;

        _panelHeight = height;

        if (_isPropertyPanelOpen)
            PlacePropertyPanel();
    }

    // ---------------- 供视图调用（缩放 / 时钟 / 保存） ----------------

    /// <summary>
    /// 视图量好可用空间后调用：等比缩放到画布刚好放得下（只缩不放，避免小画布被放大糊掉）。
    /// 只刷新派生属性，不改模型。
    /// </summary>
    public void SetPreviewScale(double scale)
    {
        if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0)
            return;

        scale = Math.Clamp(scale, 0.02, 1.5);
        if (Math.Abs(scale - _previewScale) < 0.0001)
            return;

        _previewScale = scale;
        OnPropertyChanged(nameof(PreviewScale));
        OnPropertyChanged(nameof(PreviewCanvasWidth));
        OnPropertyChanged(nameof(PreviewCanvasHeight));

        // 画布尺寸变了，视频画面矩形要跟着重算（尤其是 None：原始像素要乘缩放）
        RefreshCanvasVideoBounds();

        foreach (var item in Components)
            item.SetScale(scale);
    }

    /// <summary>时钟预览节拍（视图 Loaded 时启动、Unloaded 时停止，避免窗口关掉后还在跑）。</summary>
    public void StartPreviewClock()
    {
        _previewClock.Start();
        // 视图重新打开时补一次：Wallpaper Engine 预览可能在上次关闭时被释放了
        RefreshCanvasBackground();
    }

    public void StopPreviewClock()
    {
        _previewClock.Stop();
        // 编辑器关掉后没有理由继续抓桌面（遮罩自己会按需申请）
        DetachCanvasWallpaper();
    }

    /// <summary>外部（设置窗口底部的「保存」）已经提交了布局，清掉未保存标记。</summary>
    public void MarkSaved() => IsDirty = false;

    /// <summary>
    /// 重新读取主屏物理分辨率；如果和当前画布不同，就把编辑中的整块画布按比例缩放过去（未保存的修改也保留）。
    /// 打开编辑器前调用，覆盖「设置窗口一直开着时用户改了显示分辨率」的情况。
    /// </summary>
    public void SyncCanvasToCurrentDisplay()
    {
        if (!LockScreenCanvas.TryGetPrimaryScreenSize(out var width, out var height))
            return;
        if (Math.Abs(width - CanvasWidth) < 0.001 && Math.Abs(height - CanvasHeight) < 0.001)
            return;

        var layout = ToLayout();
        if (!layout.FitCanvasTo(width, height))
            return;

        ClearSelection();
        foreach (var item in Components.ToList())
            RemoveItem(item);

        _canvasWidth = width;
        _canvasHeight = height;

        foreach (var component in layout.Components)
            AddItem(new ComponentItemViewModel(component, _previewScale));

        OnPropertyChanged(nameof(CanvasWidth));
        OnPropertyChanged(nameof(CanvasHeight));
        OnPropertyChanged(nameof(PreviewCanvasWidth));
        OnPropertyChanged(nameof(PreviewCanvasHeight));
        RefreshCanvasVideoBounds();
        IsDirty = true;
        ResetHistory();
    }

    /// <summary>把当前编辑结果导出成布局模型。组件逐个复制，外部的设置对象拿到的是快照。</summary>
    public LockScreenLayout ToLayout() => new()
    {
        CanvasWidth = CanvasWidth,
        CanvasHeight = CanvasHeight,
        Components = Components.Select(item => LockScreenComponentFactory.Clone(item.Model)).ToList(),
    };

    // ---------------- 画布背景预览 ----------------
    // 画布最底层画什么，与遮罩的 OverlayViewModel.RefreshBackground 是同一套规则：
    // 纯色 / 图片 / Wallpaper Engine 实时画面 / 视频壁纸预览图（/ 透明白格）互斥，图片不可用时退回纯色。
    // 背景组件本身在画布上只画一枚可点中的标记（见 ComponentItemViewModel.BackgroundChipText）。

    /// <summary>画布背景层是否要显示（只要有任意一层要画）。</summary>
    public bool CanvasBackgroundVisible =>
        _canvasShowColor || _canvasShowImage || _canvasShowWallpaper || _canvasShowVideoPreview
        || _canvasShowTransparent;

    public Brush CanvasBackgroundBrush
    {
        get => _canvasBackgroundBrush;
        private set => SetProperty(ref _canvasBackgroundBrush, value);
    }

    public ImageSource? CanvasBackgroundImage
    {
        get => _canvasBackgroundImage;
        private set => SetProperty(ref _canvasBackgroundImage, value);
    }

    public ImageSource? CanvasBackgroundFrame
    {
        get => _canvasBackgroundFrame;
        private set => SetProperty(ref _canvasBackgroundFrame, value);
    }

    /// <summary>
    /// 视频壁纸在画布 / 「画面位置」缩略图上显示的画面：**从视频里抓出来的真实帧**
    /// （<c>frame.jpg</c>，见 <see cref="VideoFrameService"/> / Core 的 <see cref="VideoFrameExtractor"/>）。
    /// <para>
    /// 为什么不再直接用 WE 的 preview 图：它是**正方形缩略图**，用户看到的永远是方形图被裁来裁去，
    /// 根本判断不出真实视频的哪一块会露出来。真实帧是 16:9，铺进
    /// <see cref="CanvasVideoRectWidth"/> × <see cref="CanvasVideoRectHeight"/> 的矩形时比例才对。
    /// </para>
    /// <para>
    /// 抓不到帧（ffmpeg 和 MediaPlayer 都失败）时才退回 WE 的 preview 图，
    /// 并用 <see cref="CanvasVideoImageIsFallback"/> / <see cref="CanvasVideoFrameStatus"/> 说明情况。
    /// </para>
    /// </summary>
    public ImageSource? CanvasVideoImage
    {
        get => _canvasVideoImage;
        private set => SetProperty(ref _canvasVideoImage, value);
    }

    /// <summary>当前画面是不是退路的 WE 缩略图（true = 没抓到真实帧）。</summary>
    public bool CanvasVideoImageIsFallback
    {
        get => _canvasVideoImageIsFallback;
        private set => SetProperty(ref _canvasVideoImageIsFallback, value);
    }

    /// <summary>正在后台抓帧（画布与缩略图上显示「正在提取视频帧…」占位）。</summary>
    public bool CanvasVideoFrameLoading
    {
        get => _canvasVideoFrameLoading;
        private set => SetProperty(ref _canvasVideoFrameLoading, value);
    }

    /// <summary>抓帧结果的一句话说明（成功用了哪条路径 / 为什么退回缩略图），属性面板直接显示。</summary>
    public string CanvasVideoFrameStatus
    {
        get => _canvasVideoFrameStatus;
        private set => SetProperty(ref _canvasVideoFrameStatus, value);
    }

    /// <summary>
    /// 画布上视频内容的填充方式（与遮罩 MediaElement 的 Stretch 同一套规则）。
    /// 预览图本身是 WE 的 preview.gif / preview.jpg，但**先按视频真实宽高比装进一块矩形**，
    /// 再决定这块矩形在画布上怎么摆（<see cref="VideoPreviewLayout"/>），
    /// 所以编辑器里看到的裁切 / 留边与真实视频一致，改「填充方式」也能立刻看到差别。
    /// </summary>
    public string CanvasVideoStretch
    {
        get => _canvasVideoStretch;
        private set
        {
            if (!SetProperty(ref _canvasVideoStretch, value))
                return;

            RefreshCanvasVideoBounds();
        }
    }

    /// <summary>
    /// 画布背景正在显示的那个视频文件（绝对路径）；不是视频背景 / 路径不可用时为 null。
    /// <para>
    /// 视图拿它去开 libvlc 播放会话（<see cref="Services.VideoPlaybackService"/>），
    /// 于是画布背景是**真在播的视频**，而不是一张抓出来的静态帧。
    /// 路径解析沿用 <see cref="LockScreenBackground.ResolveVideoPath"/>（文件不存在 / 扩展名不像视频 → null），
    /// 与遮罩、C++ overlay 用同一份判据。
    /// </para>
    /// </summary>
    public string? CanvasVideoPath
    {
        get => _canvasVideoPath;
        private set => SetProperty(ref _canvasVideoPath, value);
    }

    /// <summary>
    /// 画布上视频画面的横向位置，0~1（与锁屏遮罩同一个字段、同一套语义）。
    /// 与真实遮罩同源：只有 UniformToFill 下 <see cref="VideoPlacement"/> 才按 offset 挪画面，
    /// 其它填充方式一律居中，所以编辑器里看到的裁切位置与锁屏一致。
    /// </summary>
    public double CanvasVideoOffsetX
    {
        get => _canvasVideoOffsetX;
        private set
        {
            if (!SetProperty(ref _canvasVideoOffsetX, value))
                return;

            RefreshCanvasVideoBounds();
        }
    }

    /// <summary>画布上视频画面的纵向位置，规则同 <see cref="CanvasVideoOffsetX"/>。</summary>
    public double CanvasVideoOffsetY
    {
        get => _canvasVideoOffsetY;
        private set
        {
            if (!SetProperty(ref _canvasVideoOffsetY, value))
                return;

            RefreshCanvasVideoBounds();
        }
    }

    /// <summary>
    /// 画布上「视频画面」矩形左上角的 X（预览像素）。由 <see cref="VideoPlacement"/> 按视频真实宽高比、
    /// 填充方式与 offset 算出，XAML 用 Canvas.Left 摆 preview 图 —— 超出画布的部分由画布裁掉。
    /// </summary>
    public double CanvasVideoRectX
    {
        get => _canvasVideoRectX;
        private set => SetProperty(ref _canvasVideoRectX, value);
    }

    /// <summary>画布上「视频画面」矩形左上角的 Y（预览像素），与 <see cref="CanvasVideoRectX"/> 同源。</summary>
    public double CanvasVideoRectY
    {
        get => _canvasVideoRectY;
        private set => SetProperty(ref _canvasVideoRectY, value);
    }

    /// <summary>
    /// 画布上「视频画面」矩形的宽（预览像素）。按视频真实宽高比 × 填充方式算出来，
    /// 由 XAML 绑到包住 preview 图的那层 Grid 上；读不到视频尺寸时 = 画布宽（退回按画布比例铺满）。
    /// </summary>
    public double CanvasVideoRectWidth
    {
        get => _canvasVideoRectWidth;
        private set => SetProperty(ref _canvasVideoRectWidth, value);
    }

    /// <summary>画布上「视频画面」矩形的高（预览像素），与 <see cref="CanvasVideoRectWidth"/> 同源。</summary>
    public double CanvasVideoRectHeight
    {
        get => _canvasVideoRectHeight;
        private set => SetProperty(ref _canvasVideoRectHeight, value);
    }

    public double CanvasBackgroundOpacity
    {
        get => _canvasBackgroundOpacity;
        private set => SetProperty(ref _canvasBackgroundOpacity, value);
    }

    public double CanvasBackgroundBlur
    {
        get => _canvasBackgroundBlur;
        private set => SetProperty(ref _canvasBackgroundBlur, value);
    }

    public bool CanvasShowColor
    {
        get => _canvasShowColor;
        private set => SetProperty(ref _canvasShowColor, value);
    }

    public bool CanvasShowImage
    {
        get => _canvasShowImage;
        private set => SetProperty(ref _canvasShowImage, value);
    }

    public bool CanvasShowWallpaper
    {
        get => _canvasShowWallpaper;
        private set => SetProperty(ref _canvasShowWallpaper, value);
    }

    public bool CanvasShowVideoPreview
    {
        get => _canvasShowVideoPreview;
        private set => SetProperty(ref _canvasShowVideoPreview, value);
    }

    /// <summary>transparent 模式：画布上画棋盘格表示「这里什么都不画，透出下层」。</summary>
    public bool CanvasShowTransparent
    {
        get => _canvasShowTransparent;
        private set => SetProperty(ref _canvasShowTransparent, value);
    }

    /// <summary>按当前背景组件重算画布背景层（属性面板一改就重算）。</summary>
    private void RefreshCanvasBackground()
    {
        var background = Components.FirstOrDefault(item => item.IsBackground)?.Model;
        var layout = new LockScreenLayout { Components = background is null ? [] : [background] };
        var active = LockScreenBackground.Find(layout);
        var mode = active?.BackgroundMode ?? BackgroundMode.None;

        // 非视频模式：清掉缓存的视频尺寸，属性面板的白框随之置灰
        if (mode != BackgroundMode.WallpaperEngineVideo)
            UpdateCanvasVideoSize(null);

        CanvasBackgroundOpacity = LockScreenBackground.ClampOpacity(active?.BackgroundOpacity ?? 1.0);
        CanvasBackgroundBlur = LockScreenBackground.ClampBlur(active?.BackgroundBlur ?? 0.0);
        CanvasVideoStretch = LockScreenBackground.NormalizeVideoStretch(active?.BackgroundVideoStretch);

        // 视图据此开 / 停 libvlc 播放会话：只有视频背景才有路径，其余模式一律 null（停播）
        CanvasVideoPath = mode == BackgroundMode.WallpaperEngineVideo
            ? LockScreenBackground.ResolveVideoPath(active)
            : null;

        // 老配置只有 align、没有 offset 时，模型 getter 已经换算好了（Left=0 / Center=0.5 / Right=1）；
        // 不按填充方式把 offset 压回 0.5 —— VideoPlacement 自己在非 UniformToFill 下忽略它，
        // 这样用户切到「完整显示」再切回来，拖好的位置还在。
        CanvasVideoOffsetX = VideoOffset.Clamp(active?.BackgroundVideoOffsetX ?? VideoOffset.Default);
        CanvasVideoOffsetY = VideoOffset.Clamp(active?.BackgroundVideoOffsetY ?? VideoOffset.Default);

        var color = BackgroundVisuals.SolidBrush(active?.BackgroundColor);
        CanvasBackgroundBrush = color;
        CanvasBackgroundImage = null;
        CanvasShowImage = false;
        CanvasShowWallpaper = false;
        CanvasShowVideoPreview = false;
        CanvasShowColor = false;
        CanvasShowTransparent = false;

        // 离开视频模式：把真实帧状态一起清掉，下次切回视频时重新走一次缓存查询（命中缓存很快）
        if (mode != BackgroundMode.WallpaperEngineVideo)
            ResetCanvasVideoFrame();

        switch (mode)
        {
            case BackgroundMode.Color:
                CanvasShowColor = true;
                break;

            case BackgroundMode.Image:
                var image = BackgroundVisuals.LoadImage(LockScreenBackground.ResolveImagePath(active));
                if (image is null)
                {
                    CanvasShowColor = true;
                }
                else
                {
                    CanvasBackgroundImage = image;
                    CanvasShowImage = true;
                }

                break;

            case BackgroundMode.WallpaperEngine:
                CanvasShowColor = true;   // 首帧到达前用纯色占位
                AttachCanvasWallpaper();
                UpdateCanvasWallpaperFrame();
                break;

            case BackgroundMode.WallpaperEngineVideo:
                // 视频真实宽高（mp4 的 tkhd）：属性面板的白框要靠它算可见比例。
                // 放在抓帧之前读 —— 没有 preview.jpg 的视频也要能拖白框。
                UpdateCanvasVideoSize(active);

                // 真实帧异步抓（ffmpeg → MediaPlayer 兜底 → 退回 WE 缩略图），期间显示占位文字
                RefreshCanvasVideoFrame(active);

                break;

            case BackgroundMode.Transparent:
                // 棋盘格 = 透明，等价于真实锁屏上「透出 LogonUI / Wallpaper Engine 壁纸」
                CanvasShowTransparent = true;
                break;
        }

        if (mode != BackgroundMode.WallpaperEngine)
            DetachCanvasWallpaper();

        OnPropertyChanged(nameof(CanvasBackgroundVisible));
    }

    /// <summary>
    /// 重算「视频画面」在画布上占的矩形（宽高都要，居中摆放）。
    /// <para>
    /// 关键点：真实帧是视频的原始比例（16:9），但填充方式会让它**超出画布**（UniformToFill）
    /// 或**留黑边**（Uniform）。这里先按视频真实宽高比 + 填充方式算出「真实视频会占的那块矩形」，
    /// XAML 再把真实帧 UniformToFill 铺进这块矩形 —— 于是画布上看到的裁切 / 留边与真实视频一致。
    /// </para>
    /// </summary>
    private void RefreshCanvasVideoBounds()
    {
        // 与锁屏遮罩共用同一个公式：宽度 / 高度按填充方式算，位置在 UniformToFill 下由 offset 决定
        var rect = VideoPlacement.Compute(
            PreviewCanvasWidth,
            PreviewCanvasHeight,
            _canvasVideoWidth,
            _canvasVideoHeight,
            _canvasVideoStretch,
            _canvasVideoOffsetX,
            _canvasVideoOffsetY,
            _previewScale);

        CanvasVideoRectX = Math.Round(rect.X, 2);
        CanvasVideoRectY = Math.Round(rect.Y, 2);
        CanvasVideoRectWidth = Math.Round(rect.Width, 2);
        CanvasVideoRectHeight = Math.Round(rect.Height, 2);
    }

    /// <summary>
    /// 读视频真实宽高（mp4 的 tkhd）并推给背景组件 —— 属性面板白框的尺寸 / 可移动范围全靠它。
    /// 用「路径 + 修改时间」做 key：拖白框会高频重算画布背景，同一文件不该反复读盘。
    /// </summary>
    private void UpdateCanvasVideoSize(LockScreenComponent? component)
    {
        var videoPath = LockScreenBackground.ResolveVideoPath(component);
        string? key = null;

        if (videoPath is not null)
        {
            try
            {
                key = videoPath + "|" + File.GetLastWriteTimeUtc(videoPath).Ticks;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                key = videoPath;
            }
        }

        if (string.Equals(key, _canvasVideoSizeKey, StringComparison.Ordinal))
            return;

        _canvasVideoSizeKey = key;

        if (videoPath is not null && Mp4VideoSize.TryRead(videoPath, out var width, out var height))
        {
            ApplyCanvasVideoSize(width, height);
            return;
        }

        ApplyCanvasVideoSize(0, 0);

        // mp4 的 tkhd 读不出来（webm / mkv / 少见封装）：交给 libvlc 在后台解析。
        // 这一步很关键 —— 尺寸未知时属性面板那枚白框会被判成「拖不动」，
        // 而 libvlc 对这些容器都能报出真实宽高。
        if (videoPath is not null)
            ProbeVideoSizeWithLibVlc(videoPath, key);
        else
            _canvasVideoSizeProbeKey = null;
    }

    /// <summary>写回视频真实宽高并刷新白框几何 / 画布矩形（同一组值不重复刷）。</summary>
    private void ApplyCanvasVideoSize(int width, int height)
    {
        if (_canvasVideoWidth == width && _canvasVideoHeight == height)
            return;

        _canvasVideoWidth = width;
        _canvasVideoHeight = height;

        Components.FirstOrDefault(item => item.IsBackground)?.SetVideoPixelSize(width, height);
        RefreshCanvasVideoBounds();
    }

    /// <summary>
    /// 用 libvlc 解析视频真实宽高（后台线程 + 回 UI 线程）。只在 mp4 头读不出来时兜底，
    /// 同一个文件（路径 + 修改时间）只问一次。
    /// </summary>
    private void ProbeVideoSizeWithLibVlc(string videoPath, string? key)
    {
        if (string.Equals(key, _canvasVideoSizeProbeKey, StringComparison.Ordinal))
            return;

        _canvasVideoSizeProbeKey = key;
        var request = ++_canvasVideoSizeProbe;

        Task.Run(() =>
        {
            var found = VideoPlaybackService.TryReadVideoSize(videoPath, out var width, out var height);
            try
            {
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (request != _canvasVideoSizeProbe)
                        return;

                    if (found)
                    {
                        Log.Info($"视频尺寸：libvlc 解析到 {width}×{height} - {videoPath}");
                        ApplyCanvasVideoSize(width, height);
                    }
                    else
                    {
                        Log.Warn("视频尺寸：mp4 头与 libvlc 都没读出来，属性面板白框会置灰 - " + videoPath);
                    }
                }));
            }
            catch (Exception ex) when (ex is InvalidOperationException or TaskCanceledException)
            {
                // 编辑器已经关掉 / Dispatcher 已关闭：结果没人要了
            }
        });
    }

    // ---------------- 视频真实帧（异步抓帧） ----------------

    /// <summary>
    /// 按当前背景组件准备画布上的视频画面：同一份视频（路径 + 大小 + 修改时间）只请求一次。
    /// <para>
    /// 提醒：本方法只发起请求并维持已有画面；真正抓帧在 <see cref="VideoFrameService"/> 的后台线程里，
    /// 完成后由回调换掉 <see cref="CanvasVideoImage"/>。拖白框会高频调用
    /// <see cref="RefreshCanvasBackground"/>，所以绝不能在这里同步抓帧或重复读盘。
    /// </para>
    /// </summary>
    private void RefreshCanvasVideoFrame(LockScreenComponent? active)
    {
        var videoPath = LockScreenBackground.ResolveVideoPath(active);
        if (videoPath is null)
        {
            ResetCanvasVideoFrame();
            CanvasShowColor = true;
            CanvasVideoFrameStatus = Loc.Get("editor.canvas.videoUnavailable");
            RefreshCanvasVideoBounds();
            return;
        }

        var key = BuildCanvasVideoKey(videoPath);
        if (!string.Equals(key, _canvasVideoFrameKey, StringComparison.Ordinal))
        {
            _canvasVideoFrameKey = key;
            StartCanvasVideoFrameRequest(videoPath);
        }

        // 已经有画面（真实帧 / 退路缩略图）就一直挂着；加载中则让占位文字所在的那层可见
        CanvasShowVideoPreview = true;
        CanvasShowColor = true;
        RefreshCanvasVideoBounds();
    }

    /// <summary>发起一次后台抓帧；只有最后一次请求的结果会被应用（旧视频的帧不会盖住新视频）。</summary>
    private void StartCanvasVideoFrameRequest(string videoPath)
    {
        var request = ++_canvasVideoFrameRequest;

        CanvasVideoImage = null;
        CanvasVideoImageIsFallback = false;
        CanvasVideoFrameLoading = true;
        CanvasVideoFrameStatus = Loc.Get("common.extractingVideoFrame");
        CanvasShowVideoPreview = true;
        CanvasShowColor = true;

        _videoFrameService.Request(videoPath, result =>
        {
            if (request != _canvasVideoFrameRequest)
                return;

            CanvasVideoFrameLoading = false;
            CanvasVideoImage = result.Image;
            CanvasVideoImageIsFallback = result.IsFallback;
            CanvasVideoFrameStatus = result.Status;
            CanvasShowVideoPreview = result.Image is not null;
            CanvasShowColor = true;
            RefreshCanvasVideoBounds();
            OnPropertyChanged(nameof(CanvasBackgroundVisible));
        });
    }

    /// <summary>把真实帧相关状态清空，并让在途请求作废（切到别的背景模式 / 视频不可用时）。</summary>
    private void ResetCanvasVideoFrame()
    {
        _canvasVideoFrameKey = null;
        _canvasVideoFrameRequest++;
        CanvasVideoImage = null;
        CanvasVideoImageIsFallback = false;
        CanvasVideoFrameLoading = false;
        CanvasVideoFrameStatus = string.Empty;
    }

    /// <summary>抓帧请求的去重键：路径 + 大小 + 修改时间（与 Core 的缓存新鲜度键同一套判据）。</summary>
    private static string BuildCanvasVideoKey(string videoPath)
    {
        try
        {
            var info = new FileInfo(videoPath);
            return videoPath + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return videoPath;
        }
    }

    private void AttachCanvasWallpaper()
    {
        if (_canvasWallpaperAttached)
            return;

        var service = WallpaperCaptureService.Shared;
        service.FrameChanged += OnCanvasWallpaperFrameChanged;
        service.StatusChanged += OnCanvasWallpaperStatusChanged;
        service.Acquire();
        _canvasWallpaperAttached = true;
        OnPropertyChanged(nameof(WallpaperCaptureStatus));
    }

    private void DetachCanvasWallpaper()
    {
        if (!_canvasWallpaperAttached)
            return;

        var service = WallpaperCaptureService.Shared;
        service.FrameChanged -= OnCanvasWallpaperFrameChanged;
        service.StatusChanged -= OnCanvasWallpaperStatusChanged;
        service.Release();
        _canvasWallpaperAttached = false;
        CanvasBackgroundFrame = null;
        CanvasShowWallpaper = false;
        OnPropertyChanged(nameof(CanvasBackgroundVisible));
    }

    private void OnCanvasWallpaperFrameChanged(object? sender, EventArgs e) => UpdateCanvasWallpaperFrame();

    private void OnCanvasWallpaperStatusChanged(object? sender, EventArgs e) =>
        OnPropertyChanged(nameof(WallpaperCaptureStatus));

    private void UpdateCanvasWallpaperFrame()
    {
        var frame = WallpaperCaptureService.Shared.Frame;
        CanvasBackgroundFrame = frame;
        CanvasShowWallpaper = frame is not null;

        if (CanvasShowWallpaper)
            CanvasShowColor = false;
        else if (Components.Any(item => item.IsBackground && item.SelectedMode == BackgroundMode.WallpaperEngine))
            CanvasShowColor = true;

        OnPropertyChanged(nameof(CanvasBackgroundVisible));
    }

    /// <summary>Wallpaper Engine 捕获的一句人话状态（编辑器工具条 / 属性面板可以显示）。</summary>
    public string WallpaperCaptureStatus => WallpaperCaptureService.Shared.Status;

    // ---------------- 内部：增删 / 保存 ----------------

    private void AddItem(ComponentItemViewModel item)
    {
        item.SetCanvasSize(CanvasWidth, CanvasHeight);
        item.SetScale(_previewScale);
        item.RefreshPreview(_now);
        item.ModelChanged += OnItemModelChanged;
        Components.Add(item);

        if (item.IsBackground)
            RefreshCanvasBackground();
    }

    private void RemoveItem(ComponentItemViewModel item)
    {
        item.ModelChanged -= OnItemModelChanged;
        Components.Remove(item);

        if (item.IsBackground)
            RefreshCanvasBackground();
    }

    private void OnItemModelChanged(object? sender, EventArgs e)
    {
        IsDirty = true;

        // 背景组件的任何字段变化都要重算画布背景层（换模式 / 换图片 / 拖透明度）
        if (sender is ComponentItemViewModel { IsBackground: true })
            RefreshCanvasBackground();

        RecordHistoryChange();
    }

    private void AddSelectedKind()
    {
        var component = LockScreenComponentFactory.CreateDefault(_selectedAddKind.Kind);
        ScaleNewComponentFromBase(component);

        // 放在画布中心；连续添加时错开一点，避免叠成一个看不清的堆
        var stagger = Components.Count % 6 * 18d;
        component.X = Math.Max(0, Math.Round((CanvasWidth - component.Width) / 2 + stagger));
        component.Y = Math.Max(0, Math.Round((CanvasHeight - component.Height) / 2 + stagger));

        var item = new ComponentItemViewModel(component, _previewScale);
        AddItem(item);
        SetSelection([item]);
        IsDirty = true;
        StatusText = Loc.Format("editor.status.addedFormat", item.KindLabel);
        StatusIsError = false;
        RecordHistoryChange();
    }

    /// <summary>工具条「背景」：没有就加一个，有就选中它，避免用户点两次。</summary>
    private void AddOrSelectBackground()
    {
        var existing = Components.FirstOrDefault(item => item.IsBackground);
        if (existing is not null)
        {
            SetSelection([existing]);
            StatusText = Loc.Get("editor.status.backgroundExists");
            StatusIsError = false;
            return;
        }

        var component = LockScreenComponentFactory.CreateDefault(ComponentKind.Background);
        ScaleNewComponentFromBase(component);
        var item = new ComponentItemViewModel(component, _previewScale);
        AddItem(item);
        SetSelection([item]);
        IsDirty = true;
        StatusText = Loc.Get("editor.status.backgroundAdded");
        StatusIsError = false;
        RecordHistoryChange();
    }

    /// <summary>
    /// 新建组件的默认尺寸是按 3413×1440 基准设计稿定的；画布已经跟随主屏（例如 5120×2160）时
    /// 按同一比例换算，避免新加的组件看起来比默认模板里的同类小一圈。
    /// </summary>
    private void ScaleNewComponentFromBase(LockScreenComponent component)
    {
        var sx = CanvasWidth / LockScreenLayout.BaseCanvasWidth;
        var sy = CanvasHeight / LockScreenLayout.BaseCanvasHeight;
        if (Math.Abs(sx - 1) < 0.001 && Math.Abs(sy - 1) < 0.001)
            return;

        component.X = Math.Round(component.X * sx, 2, MidpointRounding.AwayFromZero);
        component.Y = Math.Round(component.Y * sy, 2, MidpointRounding.AwayFromZero);
        component.Width = Math.Round(component.Width * sx, 2, MidpointRounding.AwayFromZero);
        component.Height = Math.Round(component.Height * sy, 2, MidpointRounding.AwayFromZero);
        component.FontSize = Math.Round(component.FontSize * sy, 2, MidpointRounding.AwayFromZero);
    }

    private void DeleteSelected()
    {
        if (_selection.Count == 0)
            return;

        var items = _selection.ToList();
        var summary = SelectionSummary;

        ClearSelection();
        foreach (var item in items)
            RemoveItem(item);

        IsDirty = true;
        StatusText = Loc.Format("editor.status.deletedFormat", summary);
        StatusIsError = false;
        RecordHistoryChange();
    }

    private void ResetToDefault()
    {
        var defaults = LockScreenLayout.Default();
        // 基准默认布局是 3413×1440；重置时保持当前画布（主屏物理分辨率），
        // 把默认组件按比例放大到这块画布上。
        defaults.FitCanvasTo(CanvasWidth, CanvasHeight);

        ClearSelection();
        foreach (var item in Components.ToList())
            RemoveItem(item);

        // 画布尺寸继续跟随当前主屏（defaults 已按当前画布等比放大），不要退回旧的 3413×1440。
        CanvasWidth = defaults.CanvasWidth;
        CanvasHeight = defaults.CanvasHeight;

        foreach (var component in defaults.Components)
            AddItem(new ComponentItemViewModel(LockScreenComponentFactory.Clone(component), _previewScale));

        IsDirty = true;
        StatusText = Loc.Get("editor.status.reset");
        StatusIsError = false;
        RecordHistoryChange();
    }

    private void PreviewCurrentLayout()
    {
        if (Owner is null)
        {
            StatusText = Loc.Get("editor.preview.unavailable");
            StatusIsError = true;
            return;
        }

        if (Owner.TryStartLockScreenPreview(out var error))
        {
            StatusText = Loc.Get("editor.status.previewStarted");
            StatusIsError = false;
        }
        else
        {
            StatusText = Loc.Get("editor.status.previewFailedPrefix") + error;
            StatusIsError = true;
        }
    }

    private void Save()
    {
        if (_saveLayout is null)
        {
            StatusText = Loc.Get("editor.status.noStorage");
            StatusIsError = true;
            return;
        }

        try
        {
            _saveLayout(ToLayout());
            IsDirty = false;
            StatusText = Loc.Get("editor.status.saved");
            StatusIsError = false;
        }
        catch (Exception ex)
        {
            StatusText = Loc.Get("editor.status.saveFailedPrefix") + ex.Message;
            StatusIsError = true;
        }
    }

    private void RefreshPreviews()
    {
        _now = DateTime.Now;
        foreach (var item in Components)
            item.RefreshPreview(_now);
    }

    // ---------------- 内部：选中集 / 面板定位 / 对齐 ----------------

    /// <summary>替换整个选中集，并只刷新真正变化的高亮态。</summary>
    private void SetSelection(IReadOnlyList<ComponentItemViewModel> items)
    {
        var next = items.Distinct().ToList();

        foreach (var previous in _selection)
        {
            if (!next.Contains(previous))
                previous.IsSelected = false;
        }

        foreach (var item in next)
            item.IsSelected = true;

        _selection.Clear();
        _selection.AddRange(next);
        _selectedItem = next.Count > 0 ? next[^1] : null;

        if (_selection.Count == 0)
            ClosePropertyPanel();

        RaiseSelectionChanged();
    }

    private void RaiseSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedItem));
        OnPropertyChanged(nameof(SelectedItems));
        OnPropertyChanged(nameof(SelectionCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasSingleSelection));
        OnPropertyChanged(nameof(HasMultipleSelection));
        OnPropertyChanged(nameof(NoSelection));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(PropertyPanelTitle));
        NotifyMultiSelectionProperties();
        UpdateResizeHandles();

        DeleteCommand.RaiseCanExecuteChanged();
        AlignCommand.RaiseCanExecuteChanged();
        DistributeCommand.RaiseCanExecuteChanged();
    }

    private void NotifyMultiSelectionProperties()
    {
        OnPropertyChanged(nameof(MultiFontSizeText));
        OnPropertyChanged(nameof(MultiColor));
        OnPropertyChanged(nameof(MultiSelectedAlign));
        OnPropertyChanged(nameof(MultiAlignValue));
        OnPropertyChanged(nameof(MultiVisible));
        OnPropertyChanged(nameof(MultiSelectionKindsText));
    }

    /// <summary>缩放手柄只给单选项（多选时手柄没有意义，见 <see cref="ComponentItemViewModel.ShowResizeHandle"/>）。</summary>
    private void UpdateResizeHandles()
    {
        var single = _selection.Count == 1;
        foreach (var item in Components)
            item.ShowResizeHandle = single && ReferenceEquals(item, _selectedItem);
    }

    private void SetPropertyPanelOpen(bool open)
    {
        if (_isPropertyPanelOpen == open)
            return;

        _isPropertyPanelOpen = open;
        OnPropertyChanged(nameof(IsPropertyPanelOpen));
    }

    /// <summary>
    /// 把面板摆在锚点旁边并避让窗口边缘：优先右下，放不下就翻到左上，
    /// 翻转也不够（面板比剩余空间高）时贴边，内容由面板内部的 ScrollViewer 消化。
    /// </summary>
    private void PlacePropertyPanel()
    {
        var hostWidth = _hostWidth > 0 ? _hostWidth : 1920;
        var hostHeight = _hostHeight > 0 ? _hostHeight : 1080;
        var availableHeight = Math.Min(_panelHeight > 0 ? _panelHeight : 320, PropertyPanelMaxHeight);

        // 垂直：优先放在鼠标下方；下方放不下就看上方；两边都放不下（面板比剩余空间高）时
        // 仍然贴着鼠标往下放，最后再钳进窗口 —— 这样面板总是「离鼠标最近且完整可见」。
        var below = _panelAnchor.Y + PanelGap;
        var above = _panelAnchor.Y - PanelGap - availableHeight;

        var y = below;
        if (below + availableHeight > hostHeight - PanelEdge)
            y = above >= PanelEdge ? above : below;

        y = Math.Clamp(y, PanelEdge, Math.Max(PanelEdge, hostHeight - PanelEdge - availableHeight));

        // 水平同理：优先右侧，右侧放不下就翻到左侧
        var x = _panelAnchor.X + PanelGap;
        if (x + PanelWidth > hostWidth - PanelEdge)
            x = _panelAnchor.X - PanelGap - PanelWidth;

        x = Math.Clamp(x, PanelEdge, Math.Max(PanelEdge, hostWidth - PanelEdge - PanelWidth));

        if (Math.Abs(x - _panelX) > 0.5)
        {
            _panelX = x;
            OnPropertyChanged(nameof(PropertyPanelX));
        }

        if (Math.Abs(y - _panelY) > 0.5)
        {
            _panelY = y;
            OnPropertyChanged(nameof(PropertyPanelY));
        }
    }

    /// <summary>多选：各组件共有的文本对齐值；不一致时为 null。</summary>
    public string? MultiAlignValue => _selection.Count == 0 ? null : CommonValue(item => item.Align);

    /// <summary>多选时点对齐图标：给选中的全部组件设置同一个文本对齐。</summary>
    public RelayCommand<string> SetMultiAlignCommand { get; private set; } = null!;

    private void SetMultiAlign(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || _selection.Count == 0)
            return;

        foreach (var item in _selection)
            item.Align = value;
        NotifyMultiSelectionProperties();
        RecordHistoryChange();
    }

    /// <summary>
    /// 方向键微调：所有选中组件按设计像素平移。dx/dy 为 1 是普通方向键，10 是 Shift+方向键。
    /// 返回 false 表示当前没有可移动的选中项（调用方不吞键）。
    /// </summary>
    public bool NudgeSelection(double dx, double dy)
    {
        if (_selection.Count == 0)
            return false;

        foreach (var item in _selection)
        {
            item.X += dx;
            item.Y += dy;
        }

        IsDirty = true;
        StatusText = Loc.Format("editor.status.nudgedFormat", FormatNumber(dx), FormatNumber(dy));
        StatusIsError = false;
        RecordHistoryChange();
        return true;
    }

    private static string FormatNumber(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    private void AlignSelection(string? mode)
    {
        if (_selection.Count == 0 || string.IsNullOrWhiteSpace(mode))
            return;

        if (_selection.Count == 1)
            AlignSingle(_selection[0], mode);
        else
            AlignGroup(mode);

        IsDirty = true;
        StatusText = Loc.Format("editor.status.alignedFormat", AlignLabel(mode), SelectionSummary);
        StatusIsError = false;
        RecordHistoryChange();
    }

    /// <summary>单选：相对于画布对齐。</summary>
    private void AlignSingle(ComponentItemViewModel item, string mode)
    {
        switch (mode)
        {
            case "Left":
                item.X = 0;
                break;
            case "Center":
                item.X = (CanvasWidth - item.Width) / 2;
                break;
            case "Right":
                item.X = CanvasWidth - item.Width;
                break;
            case "Top":
                item.Y = 0;
                break;
            case "Middle":
                item.Y = (CanvasHeight - item.Height) / 2;
                break;
            case "Bottom":
                item.Y = CanvasHeight - item.Height;
                break;
        }
    }

    /// <summary>多选：以选中组件的外接矩形为基准对齐。</summary>
    private void AlignGroup(string mode)
    {
        var items = _selection.ToList();
        var left = items.Min(item => item.X);
        var right = items.Max(item => item.X + item.Width);
        var top = items.Min(item => item.Y);
        var bottom = items.Max(item => item.Y + item.Height);

        foreach (var item in items)
        {
            switch (mode)
            {
                case "Left":
                    item.X = left;
                    break;
                case "Center":
                    item.X = left + ((right - left) - item.Width) / 2;
                    break;
                case "Right":
                    item.X = right - item.Width;
                    break;
                case "Top":
                    item.Y = top;
                    break;
                case "Middle":
                    item.Y = top + ((bottom - top) - item.Height) / 2;
                    break;
                case "Bottom":
                    item.Y = bottom - item.Height;
                    break;
            }
        }
    }

    /// <summary>等间距分布：两端不动，中间的组件按「空档均分」重排（至少 3 个选中才有意义）。</summary>
    private void DistributeSelection(string? axis)
    {
        if (_selection.Count < 3)
            return;

        var vertical = string.Equals(axis, "Vertical", StringComparison.OrdinalIgnoreCase);
        var items = vertical
            ? _selection.OrderBy(item => item.Y).ToList()
            : _selection.OrderBy(item => item.X).ToList();

        if (vertical)
        {
            var span = items[^1].Y + items[^1].Height - items[0].Y;
            var occupied = items.Sum(item => item.Height);
            var gap = (span - occupied) / (items.Count - 1);

            var cursor = items[0].Y;
            foreach (var item in items)
            {
                item.Y = Math.Round(cursor, 2);
                cursor += item.Height + gap;
            }
        }
        else
        {
            var span = items[^1].X + items[^1].Width - items[0].X;
            var occupied = items.Sum(item => item.Width);
            var gap = (span - occupied) / (items.Count - 1);

            var cursor = items[0].X;
            foreach (var item in items)
            {
                item.X = Math.Round(cursor, 2);
                cursor += item.Width + gap;
            }
        }

        IsDirty = true;
        StatusText = Loc.Format("editor.status.distributedFormat", vertical ? Loc.Get("editor.vertical") : Loc.Get("editor.horizontal"), SelectionSummary);
        StatusIsError = false;
        RecordHistoryChange();
    }

    private static string AlignLabel(string mode) => mode switch
    {
        "Left" => Loc.Get("align.left"),
        "Center" => Loc.Get("align.hcenter"),
        "Right" => Loc.Get("align.right"),
        "Top" => Loc.Get("align.top"),
        "Middle" => Loc.Get("align.vcenter"),
        "Bottom" => Loc.Get("align.bottom"),
        _ => Loc.Get("common.align"),
    };

    private string? CommonValue(Func<ComponentItemViewModel, string> selector)
    {
        if (_selection.Count == 0)
            return null;

        var first = selector(_selection[0]);
        return _selection.All(item => string.Equals(selector(item), first, StringComparison.Ordinal))
            ? first
            : null;
    }

    private static bool TryParseNumber(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
               && !double.IsNaN(value)
               && !double.IsInfinity(value);
    }

    /// <summary>成组拖动时记住的一个组件起点。</summary>
    private readonly record struct DragOrigin(ComponentItemViewModel Item, double X, double Y);
}
