using System.Collections.ObjectModel;
using System.Windows.Threading;
using Absentia.App.Mvvm;
using Absentia.Core;

namespace Absentia.App.ViewModels;

/// <summary>
/// 锁屏布局编辑器的 ViewModel（宿主是全屏窗口 <c>LockScreenEditorWindow</c>）：
/// 持有画布上的组件集合、当前选中项与工具条命令。
/// <para>
/// 设计要点：
/// </para>
/// <list type="bullet">
/// <item>编辑器打开时复制一份 <see cref="LockScreenLayout"/>（见 <see cref="LockScreenComponentFactory.Clone"/>），
/// 因此设置窗口「取消」不会把改动写回内存里的设置对象；</item>
/// <item>每个 <see cref="ComponentItemViewModel"/> 直接包着模型对象，属性面板的双向绑定改的就是模型，
/// 画布预览从模型派生，所以「改哪里、画布上立刻变」不需要额外的同步代码；</item>
/// <item>画布缩放只在视图层：<see cref="PreviewScale"/> 由视图按可用空间算好送进来，
/// 模型里始终是 3413×1440 的设计坐标。</item>
/// </list>
/// </summary>
public sealed class LockScreenEditorViewModel : ObservableObject
{
    private static readonly ComponentKindOption[] Kinds =
    [
        new(ComponentKind.Brand, "品牌字"),
        new(ComponentKind.Clock, "时钟"),
        new(ComponentKind.Date, "日期"),
        new(ComponentKind.Status, "状态标题"),
        new(ComponentKind.Subtitle, "状态说明"),
        new(ComponentKind.Hint, "提示卡片"),
        new(ComponentKind.ModeLabel, "锁屏形态小字"),
        new(ComponentKind.Text, "静态文本"),
    ];

    private readonly Action<LockScreenLayout>? _saveLayout;
    private readonly DispatcherTimer _previewClock;

    private ComponentItemViewModel? _selectedItem;
    private ComponentKindOption _selectedAddKind;
    private double _canvasWidth = 3413;
    private double _canvasHeight = 1440;
    private double _previewScale = 0.2;
    private string _statusText = string.Empty;
    private bool _statusIsError;
    private bool _isDirty;
    private DateTime _now = DateTime.Now;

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
        DeleteCommand = new RelayCommand(DeleteSelected, () => _selectedItem is not null);
        ResetCommand = new RelayCommand(ResetToDefault);
        SaveCommand = new RelayCommand(Save);

        foreach (var component in source.Components)
            AddItem(new ComponentItemViewModel(LockScreenComponentFactory.Clone(component), _previewScale));

        _previewClock = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _previewClock.Tick += (_, _) => RefreshPreviews();

        RefreshPreviews();
    }

    // ---------------- 画布 ----------------

    /// <summary>设计稿宽度（坐标单位，不是像素）。只有「重置为默认布局」会改它。</summary>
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

    /// <summary>当前选中的组件；属性面板绑定它，null 时面板显示提示。</summary>
    public ComponentItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (ReferenceEquals(_selectedItem, value))
                return;

            if (_selectedItem is not null)
                _selectedItem.IsSelected = false;

            _selectedItem = value;

            if (_selectedItem is not null)
                _selectedItem.IsSelected = true;

            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(NoSelection));
            DeleteCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasSelection => _selectedItem is not null;

    public bool NoSelection => _selectedItem is null;

    /// <summary>有未保存的修改（拖拽、属性面板、增删、重置都会置位）。</summary>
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

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    // ---------------- 命令 ----------------

    public RelayCommand AddCommand { get; }

    public RelayCommand DeleteCommand { get; }

    public RelayCommand ResetCommand { get; }

    public RelayCommand SaveCommand { get; }

    // ---------------- 供视图调用 ----------------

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

        foreach (var item in Components)
            item.SetScale(scale);
    }

    /// <summary>时钟预览节拍（视图 Loaded 时启动、Unloaded 时停止，避免窗口关掉后还在跑）。</summary>
    public void StartPreviewClock() => _previewClock.Start();

    public void StopPreviewClock() => _previewClock.Stop();

    /// <summary>外部（设置窗口底部的「保存」）已经提交了布局，清掉未保存标记。</summary>
    public void MarkSaved() => IsDirty = false;

    /// <summary>把当前编辑结果导出成布局模型。组件逐个复制，外部的设置对象拿到的是快照。</summary>
    public LockScreenLayout ToLayout() => new()
    {
        CanvasWidth = CanvasWidth,
        CanvasHeight = CanvasHeight,
        Components = Components.Select(item => LockScreenComponentFactory.Clone(item.Model)).ToList(),
    };

    // ---------------- 实现 ----------------

    private void AddItem(ComponentItemViewModel item)
    {
        item.SetCanvasSize(CanvasWidth, CanvasHeight);
        item.SetScale(_previewScale);
        item.RefreshPreview(_now);
        item.ModelChanged += OnItemModelChanged;
        Components.Add(item);
    }

    private void RemoveItem(ComponentItemViewModel item)
    {
        item.ModelChanged -= OnItemModelChanged;
        Components.Remove(item);
    }

    private void OnItemModelChanged(object? sender, EventArgs e) => IsDirty = true;

    private void AddSelectedKind()
    {
        var component = LockScreenComponentFactory.CreateDefault(_selectedAddKind.Kind);

        // 放在画布中心；连续添加时错开一点，避免叠成一个看不清的堆
        var stagger = Components.Count % 6 * 18d;
        component.X = Math.Max(0, Math.Round((CanvasWidth - component.Width) / 2 + stagger));
        component.Y = Math.Max(0, Math.Round((CanvasHeight - component.Height) / 2 + stagger));

        var item = new ComponentItemViewModel(component, _previewScale);
        AddItem(item);
        SelectedItem = item;
        IsDirty = true;
        StatusText = $"已添加「{item.KindLabel}」（尚未保存）";
        StatusIsError = false;
    }

    private void DeleteSelected()
    {
        if (_selectedItem is not { } item)
            return;

        var label = item.KindLabel;
        SelectedItem = null;
        RemoveItem(item);
        IsDirty = true;
        StatusText = $"已删除「{label}」（尚未保存）";
        StatusIsError = false;
    }

    private void ResetToDefault()
    {
        var defaults = LockScreenLayout.Default();

        SelectedItem = null;
        foreach (var item in Components.ToList())
            RemoveItem(item);

        // 画布尺寸也属于「默认布局」，换了分辨率的配置重置后要一并回去
        CanvasWidth = defaults.CanvasWidth;
        CanvasHeight = defaults.CanvasHeight;

        foreach (var component in defaults.Components)
            AddItem(new ComponentItemViewModel(LockScreenComponentFactory.Clone(component), _previewScale));

        IsDirty = true;
        StatusText = "已恢复默认布局（尚未保存）";
        StatusIsError = false;
    }

    private void Save()
    {
        if (_saveLayout is null)
        {
            StatusText = "当前环境没有可写入的设置存储";
            StatusIsError = true;
            return;
        }

        try
        {
            _saveLayout(ToLayout());
            IsDirty = false;
            StatusText = "已保存锁屏布局（settings.json 的 lockScreen 段）";
            StatusIsError = false;
        }
        catch (Exception ex)
        {
            StatusText = "保存锁屏布局失败：" + ex.Message;
            StatusIsError = true;
        }
    }

    private void RefreshPreviews()
    {
        _now = DateTime.Now;
        foreach (var item in Components)
            item.RefreshPreview(_now);
    }
}
