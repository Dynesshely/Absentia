using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Absentia.App.Mvvm;
using Absentia.App.Services;
using Absentia.Core;

namespace Absentia.App.ViewModels;

/// <summary>设置页里的锁屏形态下拉项。</summary>
public sealed record LockModeOption(LockScreenMode Value, string Label, string Description);

/// <summary>设置窗口左侧导航的六个分组。默认停在「概览」（状态先于设置）。</summary>
public enum SettingsSection
{
    Overview,
    Detection,
    Lock,
    Layout,
    General,
    About,
}

/// <summary>宿主里能接收配置变更的接口（由 AppHost 实现）。</summary>
public interface ISettingsApplier
{
    void ApplySettings();
}

/// <summary>
/// 设置窗口的 ViewModel：绑定 Settings 的全部可编辑字段，
/// 校验规则 / 错误文案 / 保存语义与重构前逐条一致，新增的只有：摄像头下拉、启动项、日志、关于页。
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private static readonly string[] Levels = ["info", "warn", "error"];

    private readonly Settings _settings;
    private readonly SettingsStore _store;
    private readonly ISettingsApplier _applier;
    private readonly Action? _openSetup;
    private readonly ICameraDeviceProvider _cameraDevices;

    private string _cameraIndexText = string.Empty;
    private string _cameraUrl = string.Empty;
    private CameraDevice? _selectedCameraDevice;
    private bool _cameraEnumerationSucceeded;
    private string? _cameraEnumerationError;
    private string _leaveTimeoutText = string.Empty;
    private bool _identityEnabled;
    private string _thresholdText = string.Empty;
    private string _escapeSequenceText = string.Empty;
    private string _failTimesText = string.Empty;
    private string _upgradeMinutesText = string.Empty;
    private bool _turnOffDisplay;
    private string _pauseMinutesText = string.Empty;
    private bool _safeMode;
    private bool _runAtLogin;
    private string _logLevel = "info";
    private string _logKeepDaysText = string.Empty;
    private string _statusText = string.Empty;
    private bool _statusIsError;
    private HidProfileInfo? _selectedHidProfile;
    private string _hidProfilesNote = string.Empty;
    // ---------------- 导航 / 概览状态 ----------------

    private SettingsSection _selectedSection = SettingsSection.Overview;
    private PresenceState? _liveState;
    private DispatcherTimer? _liveTimer;
    private bool _viewIsActive;

    // ---------------- 在场判定：摄像头实时预览（共享主程序抓帧） ----------------
    private readonly Dispatcher _uiDispatcher;
    private CameraPreviewService? _previewCamera;
    private ImageSource? _previewImage;
    private string _previewStatusText = "正在等待共享画面…";

    /// <summary>左侧导航当前分组（默认「概览」）。</summary>
    public SettingsSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (!SetProperty(ref _selectedSection, value))
                return;

            OnPropertyChanged(nameof(IsOverview));
            OnPropertyChanged(nameof(IsDetection));
            OnPropertyChanged(nameof(IsLock));
            OnPropertyChanged(nameof(IsLayout));
            OnPropertyChanged(nameof(IsGeneral));
            OnPropertyChanged(nameof(IsAbout));
            OnPropertyChanged(nameof(SectionTitle));
            OnPropertyChanged(nameof(SectionSubtitle));
            SyncPreviewLifecycle();
        }
    }

    // 六个分组的显隐：视图上六页各绑一个，只有当前分组可见。
    public bool IsOverview => _selectedSection == SettingsSection.Overview;
    public bool IsDetection => _selectedSection == SettingsSection.Detection;
    public bool IsLock => _selectedSection == SettingsSection.Lock;
    public bool IsLayout => _selectedSection == SettingsSection.Layout;
    public bool IsGeneral => _selectedSection == SettingsSection.General;
    public bool IsAbout => _selectedSection == SettingsSection.About;

    /// <summary>页头标题（跟着左侧导航走）。</summary>
    public string SectionTitle => _selectedSection switch
    {
        SettingsSection.Detection => "在场判定",
        SettingsSection.Lock => "锁屏与遮罩",
        SettingsSection.Layout => "锁屏布局",
        SettingsSection.General => "通用",
        SettingsSection.About => "关于",
        _ => "概览",
    };

    /// <summary>页头标题下面那句人话。</summary>
    public string SectionSubtitle => _selectedSection switch
    {
        SettingsSection.Detection => "决定「什么时候算离开」，以及「谁被认作主人」。",
        SettingsSection.Lock => "缺席时锁到什么程度，以及给自己留的那道门。",
        SettingsSection.Layout => "遮罩上放什么、放在哪，按 3413 × 1440 设计稿坐标排布。",
        SettingsSection.General => "暂停、安全模式、启动项与日志。",
        SettingsSection.About => "版本、数据目录与许可。",
        _ => "现在在不在保护，以及离开时会锁到什么程度。",
    };

    /// <summary>
    /// 宿主当前状态。只读 <see cref="AppHost.Current"/> 的公开成员，不碰任何检测逻辑。
    /// null = 主程序没在运行（设置窗口拿不到宿主），界面会如实说明，而不是假装「保护中」。
    /// </summary>
    public PresenceState? LiveState
    {
        get => _liveState;
        private set
        {
            if (!SetProperty(ref _liveState, value))
                return;

            OnPropertyChanged(nameof(LiveStateTitle));
            OnPropertyChanged(nameof(LiveStateDetail));
            OnPropertyChanged(nameof(CameraStateText));
        }
    }

    public string LiveStateTitle => _liveState switch
    {
        PresenceState.Present => "保护中",
        PresenceState.Suspect => "疑似离开",
        PresenceState.Absent => "已离开 · 遮罩生效",
        PresenceState.SafeLocked => "已交给系统锁屏",
        PresenceState.Paused => "已暂停",
        PresenceState.Degraded => "摄像头不可用",
        _ => "未在运行",
    };

    public string LiveStateDetail => _liveState switch
    {
        PresenceState.Present => "检测到主人在场，离开判定不累加。",
        PresenceState.Suspect => "刚刚看不到人脸，还没到离开判定的秒数。",
        PresenceState.Absent => "连续无人在场已达阈值，遮罩已覆盖桌面。",
        PresenceState.SafeLocked => "已进入系统锁屏，界面由 Winlogon overlay 接管。",
        PresenceState.Paused => "暂停期间不会锁屏，到点自动恢复。",
        PresenceState.Degraded => "抓帧失败，本次已暂停保护（不会自动锁屏）。",
        _ => "Absentia 主程序不在运行，当前显示的是已保存的设置。",
    };

    /// <summary>摄像头小卡上的状态徽标。</summary>
    public string CameraStateText => _liveState switch
    {
        PresenceState.Present or PresenceState.Suspect => "识别中",
        PresenceState.Absent => "无人在场",
        PresenceState.Degraded => "抓取失败",
        PresenceState.SafeLocked => "已锁屏",
        PresenceState.Paused => "已暂停",
        _ => "未连接",
    };

    /// <summary>
    /// 打开设置窗口时开始轮询宿主状态（概览页状态卡 / 摄像头徽标）。
    /// 只读 <see cref="AppHost.Current"/>，每秒一次，不写任何状态。
    /// </summary>
    public void StartLiveStatus()
    {
        _viewIsActive = true;
        RefreshLiveStatus();

        _liveTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _liveTimer.Tick -= OnLiveStatusTick;
        _liveTimer.Tick += OnLiveStatusTick;
        _liveTimer.Start();
        SyncPreviewLifecycle();
    }

    /// <summary>关窗时必须调用：停掉轮询，避免窗口关掉后定时器还举着这个 ViewModel。</summary>
    public void StopLiveStatus()
    {
        _viewIsActive = false;
        StopPreview();

        if (_liveTimer is null)
            return;

        _liveTimer.Stop();
        _liveTimer.Tick -= OnLiveStatusTick;
    }

    private void OnLiveStatusTick(object? sender, EventArgs e) => RefreshLiveStatus();

    private void RefreshLiveStatus() => LiveState = AppHost.Current?.State;

    // ---------------- 在场判定：摄像头实时预览（共享主程序抓帧） ----------------

    /// <summary>预览帧。CameraPreviewService.FrameReady 在 UI 线程触发且 ImageSource 已 Freeze，这里只做绑定。</summary>
    public ImageSource? PreviewImage
    {
        get => _previewImage;
        private set
        {
            if (!SetProperty(ref _previewImage, value))
                return;

            OnPropertyChanged(nameof(PreviewFrameVisible));
            OnPropertyChanged(nameof(PreviewPlaceholderVisible));
        }
    }

    public bool PreviewFrameVisible => _previewImage is not null;
    public bool PreviewPlaceholderVisible => _previewImage is null;

    /// <summary>预览状态 / 无画面时的占位提示（同一个文案两处绑定）。</summary>
    public string PreviewStatusText
    {
        get => _previewStatusText;
        private set => SetProperty(ref _previewStatusText, value);
    }

    /// <summary>当前分组切到「在场判定」且窗口可见时启动预览；其它分组停掉并释放。</summary>
    private void SyncPreviewLifecycle()
    {
        if (!_viewIsActive)
            return;

        if (_selectedSection == SettingsSection.Detection)
            StartPreview();
        else
            StopPreview();
    }

    /// <summary>
    /// 启动共享画面预览：显式把 AppHost.Current 正在用的 CaptureInference 传进
    /// CameraPreviewService（第二参 hostCapture），只附着到常驻抓帧，不另开摄像头。
    /// 主程序没在抓帧 / 没运行时直接显示不可用，不调用会回退「自开摄像头」的 Start。
    /// </summary>
    private void StartPreview()
    {
        StopPreview();

        var hostCapture = AppHost.Current?.Capture;
        if (hostCapture is not { IsRunning: true })
        {
            PreviewStatusText = "主程序未在抓取画面，实时预览暂不可用。";
            return;
        }

        CameraPreviewService? preview = null;
        try
        {
            preview = new CameraPreviewService(_settings, hostCapture);
            _previewCamera = preview;
            preview.FrameReady += OnPreviewFrameReady;

            if (!preview.Start())
            {
                var error = preview.LastError ?? "摄像头不可用";
                StopPreview();
                PreviewStatusText = "预览不可用：" + error;
                return;
            }

            if (!preview.IsAttachedToHost)
            {
                // 防御：Start 若没附着上而退回自开摄像头，立刻释放，绝不在设置页里独占设备。
                StopPreview();
                PreviewStatusText = "未能附着到主程序抓帧，已停止预览。";
                return;
            }

            PreviewStatusText = "正在等待共享画面…";
        }
        catch (Exception ex)
        {
            Log.Warn("设置页实时预览启动失败：" + ex.Message);
            if (preview is not null && !ReferenceEquals(_previewCamera, preview))
            {
                preview.FrameReady -= OnPreviewFrameReady;
                try { preview.Dispose(); } catch { }
            }
            StopPreview();
            PreviewStatusText = "预览不可用：" + ex.Message;
        }
    }

    /// <summary>停掉预览并取消订阅；切换分组 / 关闭设置窗口时必须调用，避免持有共享帧回调。</summary>
    public void StopPreview()
    {
        var preview = _previewCamera;
        _previewCamera = null;
        if (preview is not null)
        {
            preview.FrameReady -= OnPreviewFrameReady;
            try
            {
                preview.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn("设置页实时预览释放失败：" + ex.Message);
            }
        }

        PreviewImage = null;
    }

    private void OnPreviewFrameReady(ImageSource frame)
    {
        if (!_uiDispatcher.CheckAccess())
        {
            _uiDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => OnPreviewFrameReady(frame)));
            return;
        }

        // 已经停掉（切走 / 关窗）之后排队过来的旧帧丢掉。
        if (_previewCamera is null)
            return;

        var hadFrame = _previewImage is not null;
        PreviewImage = frame;
        if (!hadFrame)
            PreviewStatusText = "实时 · 共享主程序抓帧";
    }

    // ---------------- 概览卡上的关键数值（读当前编辑值，不读已保存值） ----------------

    /// <summary>锁屏形态摘要。</summary>
    public string LockModeSummary => _selectedLockMode switch
    {
        LockScreenMode.Topmost => "轻量遮罩",
        LockScreenMode.WinlogonOverlay => "系统锁屏",
        _ => "先遮罩后锁定",
    };

    /// <summary>锁屏形态下面那行小字。</summary>
    public string LockModeDetail
    {
        get
        {
            switch (_selectedLockMode)
            {
                case LockScreenMode.Topmost:
                    return "只盖遮罩，不进入系统锁屏";
                case LockScreenMode.WinlogonOverlay:
                    return "直接调 LockWorkStation";
                default:
                    return TryParseInt(_overlaySwitchText, out var sec) && sec > 0
                        ? $"{sec} 秒后转系统锁屏"
                        : "切换秒数待修正";
            }
        }
    }

    public string LeaveTimeoutSummary
        => TryParseInt(_leaveTimeoutText, out var leaveSec) ? $"{leaveSec} 秒" : "待修正";

    public string LeaveTimeoutDetail => "连续无人在场多久算离开";

    public string IdentitySummary => _identityEnabled ? "开启" : "关闭";

    public string IdentityDetail
    {
        get
        {
            if (!_identityEnabled)
                return "任何面孔都算在场";

            return double.TryParse(_thresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                ? $"匹配阈值 {_thresholdText}"
                : "匹配阈值待修正";
        }
    }

    public string UpgradeLockSummary
        => TryParseInt(_upgradeMinutesText, out var upgradeMin) && upgradeMin > 0 ? $"{upgradeMin} 分钟" : "关闭";

    public string UpgradeLockDetail
    {
        get
        {
            return TryParseInt(_upgradeMinutesText, out var upgradeMin) && upgradeMin > 0
                ? "离开超过该时长强制系统锁屏"
                : "不会自动升级系统锁屏";
        }
    }

    private static bool TryParseInt(string text, out int value)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    // ---------------- 判定 ----------------

    public SettingsViewModel(
        Settings settings,
        SettingsStore store,
        ISettingsApplier applier,
        Action? openSetup = null,
        ICameraDeviceProvider? cameraDevices = null)
    {
        _settings = settings;
        _store = store;
        _applier = applier;
        _openSetup = openSetup;
        _cameraDevices = cameraDevices ?? new CameraDeviceProvider();
        _uiDispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        SaveCommand = new RelayCommand(Save);
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke(this, EventArgs.Empty));
        OpenSetupCommand = new RelayCommand(() => _openSetup?.Invoke(), () => _openSetup is not null);
        OpenProjectLinkCommand = new RelayCommand(OpenProjectLink, () => ProjectLinkTarget is not null);
        OpenDataDirectoryCommand = new RelayCommand(OpenDataDirectory);
        OpenHidProfilesDirectoryCommand = new RelayCommand(OpenHidProfilesDirectory);
        OpenLockScreenEditorCommand = new RelayCommand(
            () => OpenLockScreenEditorRequested?.Invoke(this, EventArgs.Empty));

        AppVersion = FormatVersion();
        LoadFromSettings();
        LockScreenEditor = new LockScreenEditorViewModel(_settings.LockScreen, SaveLockScreenLayout);
        LoadCameraDevices();
        LoadHidProfiles();
    }

    /// <summary>请求宿主窗口关闭（保存不关窗，保持原有行为）。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>
    /// 请求宿主打开「锁屏布局编辑器」独立全屏窗口（见 <c>LockScreenEditorWindow</c>）。
    /// 开窗是视图层的事，ViewModel 只发意图，与 <see cref="CloseRequested"/> 同一套做法。
    /// </summary>
    public event EventHandler? OpenLockScreenEditorRequested;

    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }

    /// <summary>
    /// 锁屏布局编辑器的 ViewModel（组件集合 / 选中态 / 画布命令）。
    /// 编辑器现在是独立全屏窗口，本对象由设置页持有，关窗再开不丢未保存的改动。
    /// </summary>
    public LockScreenEditorViewModel LockScreenEditor { get; }
    public RelayCommand OpenSetupCommand { get; }
    public RelayCommand OpenProjectLinkCommand { get; }
    public RelayCommand OpenDataDirectoryCommand { get; }
    public RelayCommand OpenHidProfilesDirectoryCommand { get; }

    /// <summary>「打开锁屏布局编辑器」按钮的命令。</summary>
    public RelayCommand OpenLockScreenEditorCommand { get; }

    // ---------------- 判定 ----------------

    public ObservableCollection<CameraDevice> CameraDevices { get; } = [];

public string CameraIndexText
{
    get => _cameraIndexText;
    set
    {
        if (!SetProperty(ref _cameraIndexText, value))
            return;

        if (_cameraEnumerationSucceeded)
            SyncSelectionFromIndexText();

        OnPropertyChanged(nameof(CameraSelectionNote));
        OnPropertyChanged(nameof(CameraSummaryTitle));
        OnPropertyChanged(nameof(CameraSummaryDetail));
    }
}

public CameraDevice? SelectedCameraDevice
{
    get => _selectedCameraDevice;
    set
    {
        if (!SetProperty(ref _selectedCameraDevice, value))
            return;

        if (value is not null)
            CameraIndexText = value.Index.ToString(CultureInfo.InvariantCulture);

        OnPropertyChanged(nameof(CameraSelectionNote));
        OnPropertyChanged(nameof(CameraSummaryTitle));
        OnPropertyChanged(nameof(CameraSummaryDetail));
    }
}

    /// <summary>枚举成功时用下拉列表，失败时退回「手填序号」输入框。</summary>
    public bool CameraEnumerationSucceeded
    {
        get => _cameraEnumerationSucceeded;
        private set
        {
            if (SetProperty(ref _cameraEnumerationSucceeded, value))
                OnPropertyChanged(nameof(CameraFallbackVisible));
        }
    }

    /// <summary>枚举失败时显示「手填序号」输入框。</summary>
    public bool CameraFallbackVisible => !_cameraEnumerationSucceeded;

    public string CameraSelectionNote
    {
        get
        {
            if (!_cameraEnumerationSucceeded)
                return $"未枚举到视频输入设备（{_cameraEnumerationError ?? "设备类为空"}），请直接填设备序号。";

            if (_selectedCameraDevice is null)
                return $"当前序号 {_cameraIndexText} 不在枚举结果里（可能是网络流或未接设备）。";

            return "索引对应 DirectShow 枚举顺序；OpenCV 的 MSMF 后端顺序可能不同。";
        }
    }

    public string CameraUrl
    {
        get => _cameraUrl;
        set
        {
            if (!SetProperty(ref _cameraUrl, value))
                return;

            OnPropertyChanged(nameof(CameraSummaryTitle));
            OnPropertyChanged(nameof(CameraSummaryDetail));
        }
    }

    /// <summary>侧栏底部设备卡的标题：选中的摄像头 / 手填序号 / 网络流。</summary>
    public string CameraSummaryTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_cameraUrl))
                return "网络流";

            return _selectedCameraDevice is { } device
                ? device.DisplayName
                : $"设备序号 {_cameraIndexText}";
        }
    }

    /// <summary>设备卡下面的小字（等长路径，长了就省略）。</summary>
    public string CameraSummaryDetail
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_cameraUrl))
                return _cameraUrl!.Trim();

            return _selectedCameraDevice?.DevicePath is { Length: > 0 } path
                ? path
                : "本地设备 · DirectShow 枚举顺序";
        }
    }

    private double _leaveTimeoutSliderMaximum = 120;

    /// <summary>离开判定滑块上限：至少 120 秒；手填更大的值时跟着放大，不截断已保存的值。</summary>
    public double LeaveTimeoutSliderMaximum => _leaveTimeoutSliderMaximum;

    public string LeaveTimeoutText
    {
        get => _leaveTimeoutText;
        set
        {
            if (!SetProperty(ref _leaveTimeoutText, value))
                return;

            if (TryParseInt(value, out var seconds) && seconds > _leaveTimeoutSliderMaximum)
            {
                _leaveTimeoutSliderMaximum = seconds;
                OnPropertyChanged(nameof(LeaveTimeoutSliderMaximum));
            }

            OnPropertyChanged(nameof(LeaveTimeoutValue));
            OnPropertyChanged(nameof(LeaveTimeoutSummary));
        }
    }

    /// <summary>滑块的数值代理：两个方向都落到 <see cref="LeaveTimeoutText"/>，校验仍只认文本。</summary>
    public double LeaveTimeoutValue
    {
        get => TryParseInt(_leaveTimeoutText, out var seconds) ? seconds : 20;
        set
        {
            var text = ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
            if (!string.Equals(text, _leaveTimeoutText, StringComparison.Ordinal))
                LeaveTimeoutText = text;
        }
    }

    public bool IdentityEnabled
    {
        get => _identityEnabled;
        set
        {
            if (!SetProperty(ref _identityEnabled, value))
                return;

            OnPropertyChanged(nameof(IdentitySummary));
            OnPropertyChanged(nameof(IdentityDetail));
        }
    }

    public string ThresholdText
    {
        get => _thresholdText;
        set
        {
            if (!SetProperty(ref _thresholdText, value))
                return;

            OnPropertyChanged(nameof(ThresholdValue));
            OnPropertyChanged(nameof(IdentityDetail));
        }
    }

    /// <summary>匹配阈值的滑块代理（0.10 ~ 0.95，与保存校验的范围一致）。</summary>
    public double ThresholdValue
    {
        get => double.TryParse(_thresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold)
            ? threshold
            : 0.363;
        set
        {
            var text = value.ToString("0.###", CultureInfo.InvariantCulture);
            if (!string.Equals(text, _thresholdText, StringComparison.Ordinal))
                ThresholdText = text;
        }
    }

    // ---------------- 锁屏 ----------------

    /// <summary>锁屏形态的可选项。</summary>
    public IReadOnlyList<LockModeOption> LockModeOptions { get; } =
    [
        new(LockScreenMode.Topmost, "轻量遮罩（不锁屏）", "在你自己的桌面上盖一层全屏界面，拦截键盘鼠标；系统不会真的锁屏"),
        new(LockScreenMode.WinlogonOverlay, "系统锁屏（全屏接管）", "立刻锁定电脑，用 Absentia 的界面替换系统锁屏画面"),
        new(LockScreenMode.TopmostThenOverlay, "先遮罩，稍后锁定（推荐）", "先显示遮罩让你察觉，若干秒后自动升级为系统锁屏"),
    ];

    private LockScreenMode _selectedLockMode = LockScreenMode.TopmostThenOverlay;

    public LockScreenMode SelectedLockMode
    {
        get => _selectedLockMode;
        set
        {
            if (SetProperty(ref _selectedLockMode, value))
            {
                OnPropertyChanged(nameof(SwitchSecondsEnabled));
                OnPropertyChanged(nameof(SelectedLockModeDescription));
                OnPropertyChanged(nameof(LockModeSummary));
                OnPropertyChanged(nameof(LockModeDetail));
            }
        }
    }

    public bool SwitchSecondsEnabled => _selectedLockMode == LockScreenMode.TopmostThenOverlay;

    /// <summary>当前选中锁屏形态的说明文字。</summary>
    public string SelectedLockModeDescription =>
        LockModeOptions.FirstOrDefault(o => o.Value == _selectedLockMode)?.Description ?? string.Empty;

    private string _overlaySwitchText = "8";
    private double _overlaySwitchSliderMaximum = 30;

    /// <summary>切换延时滑块的上限：至少 30 秒；手填更大的值就跟着放大。</summary>
    public double OverlaySwitchSliderMaximum => _overlaySwitchSliderMaximum;

    /// <summary>TopmostThenOverlay 模式下等多少秒切换。</summary>
    public string OverlaySwitchText
    {
        get => _overlaySwitchText;
        set
        {
            if (!SetProperty(ref _overlaySwitchText, value))
                return;

            if (TryParseInt(value, out var seconds) && seconds > _overlaySwitchSliderMaximum)
            {
                _overlaySwitchSliderMaximum = seconds;
                OnPropertyChanged(nameof(OverlaySwitchSliderMaximum));
            }

            OnPropertyChanged(nameof(OverlaySwitchValue));
            OnPropertyChanged(nameof(LockModeDetail));
        }
    }

    /// <summary>切换秒数的滑块代理（1 秒起，跟保存校验一致）。</summary>
    public double OverlaySwitchValue
    {
        get => TryParseInt(_overlaySwitchText, out var seconds) ? seconds : 8;
        set
        {
            var text = ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
            if (!string.Equals(text, _overlaySwitchText, StringComparison.Ordinal))
                OverlaySwitchText = text;
        }
    }

    public string EscapeSequenceText
    {
        get => _escapeSequenceText;
        set
        {
            if (!SetProperty(ref _escapeSequenceText, value))
                return;

            OnPropertyChanged(nameof(EscapeSequenceTokens));
        }
    }

    /// <summary>
    /// 把 escape 序列拆成键帽（视图用 KbdStyle 逐颗画出来）；只做展示切分，
    /// 真正合法与否仍由 <c>Save</c> 里的 <c>VkNames.ParseSequence</c> 判定。
    /// </summary>
    public IReadOnlyList<string> EscapeSequenceTokens => string.IsNullOrWhiteSpace(_escapeSequenceText)
        ? []
        : _escapeSequenceText
            .Split([',', ' ', '，'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToArray();

    public string FailTimesText
    {
        get => _failTimesText;
        set => SetProperty(ref _failTimesText, value);
    }

    public string UpgradeMinutesText
    {
        get => _upgradeMinutesText;
        set
        {
            if (!SetProperty(ref _upgradeMinutesText, value))
                return;

            OnPropertyChanged(nameof(UpgradeLockSummary));
            OnPropertyChanged(nameof(UpgradeLockDetail));
        }
    }

    public bool TurnOffDisplay
    {
        get => _turnOffDisplay;
        set => SetProperty(ref _turnOffDisplay, value);
    }

    // ---------------- 虚拟 HID 设备 ----------------

    /// <summary>
    /// 可选的鼠标类 profile（HIDMaestro 的 52 个 mouse profile，直接读 .dll 内嵌资源，
    /// 不解析 profile 本身）。默认选中 <see cref="HidProfileCatalog.DefaultMouseProfileId"/>。
    /// </summary>
    public ObservableCollection<HidProfileInfo> HidMouseProfiles { get; } = [];

    public HidProfileInfo? SelectedHidProfile
    {
        get => _selectedHidProfile;
        set => SetProperty(ref _selectedHidProfile, value);
    }

    /// <summary>没读到 profile 时下拉框置灰、只保留提示。</summary>
    public bool HidProfilesAvailable => HidMouseProfiles.Count > 0;

    /// <summary>导出目录：HidPoke 锁屏点击时只从这里加载。</summary>
    public string HidProfilesDirectory => HidProfileCatalog.ProfilesDirectory;

    /// <summary>profile 列表状态 / 上次导出结果。</summary>
    public string HidProfilesNote
    {
        get => _hidProfilesNote;
        private set => SetProperty(ref _hidProfilesNote, value);
    }

    // ---------------- 杂项 ----------------

    public string PauseMinutesText
    {
        get => _pauseMinutesText;
        set => SetProperty(ref _pauseMinutesText, value);
    }

    public bool SafeMode
    {
        get => _safeMode;
        set => SetProperty(ref _safeMode, value);
    }

    /// <summary>开机自启偏好。实际注册由安装包的注册表 Run 项完成，这里只落 settings.json。</summary>
    public bool RunAtLogin
    {
        get => _runAtLogin;
        set => SetProperty(ref _runAtLogin, value);
    }

    public IReadOnlyList<string> LogLevels => Levels;

    public string LogLevel
    {
        get => _logLevel;
        set => SetProperty(ref _logLevel, value);
    }

    public string LogKeepDaysText
    {
        get => _logKeepDaysText;
        set => SetProperty(ref _logKeepDaysText, value);
    }

    // ---------------- 关于 ----------------

    public string AppVersion { get; }

    public string RuntimeDescription => RuntimeInformation.FrameworkDescription;

    public static string DataDirectory => FirstRunService.DataDirectory;

    public string ProjectLinkText => ProjectLinkTarget is { } target
        ? target
        : "未配置（构建时可写入程序集元数据 RepositoryUrl）";

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>true = 状态文本是错误提示（视图用触发器换颜色）。</summary>
    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    // ---------------- 初始化 ----------------

    private static string FormatVersion()
    {
        var version = typeof(SettingsViewModel).Assembly.GetName().Version;
        return version is null ? "v0.0.0" : $"v{version.ToString(3)}";
    }

    private static string? ProjectLinkTarget
    {
        get
        {
            try
            {
                var url = typeof(SettingsViewModel).Assembly
                    .GetCustomAttributes<AssemblyMetadataAttribute>()
                    .FirstOrDefault(a => string.Equals(a.Key, "RepositoryUrl", StringComparison.OrdinalIgnoreCase))
                    ?.Value;

                if (!string.IsNullOrWhiteSpace(url))
                    return url;
            }
            catch
            {
                // 元数据读取失败就继续找本地文档
            }

            // 从源码目录运行时：向上找仓库里的 docs/UI-MVVM.md
            try
            {
                var dir = new DirectoryInfo(AppContext.BaseDirectory);
                for (var i = 0; i < 6 && dir is not null; i++)
                {
                    var candidate = Path.Combine(dir.FullName, "docs", "UI-MVVM.md");
                    if (File.Exists(candidate))
                        return candidate;
                    dir = dir.Parent;
                }
            }
            catch
            {
                // 找文档失败按未配置处理
            }

            return null;
        }
    }

    private void LoadFromSettings()
    {
        CameraIndexText = _settings.Camera.Index.ToString(CultureInfo.InvariantCulture);
        CameraUrl = _settings.Camera.Url ?? string.Empty;
        LeaveTimeoutText = _settings.Detection.LeaveTimeoutSec.ToString(CultureInfo.InvariantCulture);
        IdentityEnabled = _settings.Identity.Enabled;
        ThresholdText = _settings.Identity.Threshold.ToString("0.###", CultureInfo.InvariantCulture);
        EscapeSequenceText = string.Join(", ", _settings.Lock.EscapeSequence);
        SelectedLockMode = _settings.Lock.Mode;
        OverlaySwitchText = _settings.Lock.OverlaySwitchSec.ToString(CultureInfo.InvariantCulture);
        FailTimesText = _settings.Lock.OnFaceFailTimes.ToString(CultureInfo.InvariantCulture);
        UpgradeMinutesText = _settings.Lock.UpgradeToSystemLockAfterMin.ToString(CultureInfo.InvariantCulture);
        TurnOffDisplay = _settings.Lock.TurnOffDisplay;
        PauseMinutesText = _settings.Pause.DefaultMinutes.ToString(CultureInfo.InvariantCulture);
        SafeMode = _settings.SafeMode;
        RunAtLogin = _settings.Startup.RunAtLogin;
        LogLevel = Levels.Contains(_settings.Logging.Level) ? _settings.Logging.Level : "info";
        LogKeepDaysText = _settings.Logging.KeepDays.ToString(CultureInfo.InvariantCulture);

        // 滑块范围不再固定：已保存的值比默认范围大时跟着放大，避免 WPF 把超出 Maximum 的值悄悄截断。
        _leaveTimeoutSliderMaximum = Math.Max(120, _settings.Detection.LeaveTimeoutSec);
        _overlaySwitchSliderMaximum = Math.Max(30, _settings.Lock.OverlaySwitchSec);
        OnPropertyChanged(nameof(LeaveTimeoutSliderMaximum));
        OnPropertyChanged(nameof(OverlaySwitchSliderMaximum));

        StatusText = string.Empty;
        StatusIsError = false;
    }

    private void LoadCameraDevices()
    {
        try
        {
            var devices = _cameraDevices.Enumerate();
            foreach (var device in devices)
                CameraDevices.Add(device);

            CameraEnumerationSucceeded = CameraDevices.Count > 0;
        }
        catch (Exception ex)
        {
            Log.Warn("摄像头枚举异常，回退为手动输入序号：" + ex.Message);
            CameraEnumerationSucceeded = false;
            _cameraEnumerationError = ex.Message;
        }

        _cameraEnumerationError ??= _cameraDevices.LastError;

        if (CameraEnumerationSucceeded)
            SyncSelectionFromIndexText();

        OnPropertyChanged(nameof(CameraSelectionNote));
        OnPropertyChanged(nameof(ProjectLinkText));
    }

    /// <summary>
    /// 读 HIDMaestro.Core.dll 的内嵌 profile 元数据，填下拉框。
    /// 只解析每个 JSON 的 id/name/vendor/type，不构造 HMProfile，几十毫秒量级（设置页不是热路径）。
    /// </summary>
    private void LoadHidProfiles()
    {
        try
        {
            var library = HidProfileCatalog.FindLibrary();
            if (library is null)
            {
                HidProfilesNote =
                    $"未找到 {HidProfileCatalog.LibraryFileName}，无法列出虚拟设备；" +
                    $"将沿用设置里已保存的 profile id（{_settings.Lock.HidMouseProfile}）。";
                OnPropertyChanged(nameof(HidProfilesAvailable));
                return;
            }

            foreach (var profile in HidProfileCatalog.ListMice(library))
                HidMouseProfiles.Add(profile);

            OnPropertyChanged(nameof(HidProfilesAvailable));

            if (HidMouseProfiles.Count == 0)
            {
                HidProfilesNote = $"{HidProfileCatalog.LibraryFileName} 里没有鼠标类 profile。";
                return;
            }

            SelectedHidProfile =
                HidMouseProfiles.FirstOrDefault(p => p.Id == _settings.Lock.HidMouseProfile)
                ?? HidMouseProfiles.FirstOrDefault(p => p.Id == HidProfileCatalog.DefaultMouseProfileId)
                ?? HidMouseProfiles[0];

            HidProfilesNote =
                $"共 {HidMouseProfiles.Count} 个鼠标类 profile（来自 {library}）。" +
                $"保存后只把这一个导出到 {HidProfilesDirectory}，锁屏点击时从该目录加载。";
        }
        catch (Exception ex)
        {
            Log.Warn("读取 HIDMaestro profile 目录失败：" + ex.Message);
            HidProfilesNote = "读取 profile 目录失败：" + ex.Message;
            OnPropertyChanged(nameof(HidProfilesAvailable));
        }
    }

    private void OpenHidProfilesDirectory()
    {
        try
        {
            Directory.CreateDirectory(HidProfilesDirectory);
            Process.Start(new ProcessStartInfo(HidProfilesDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Fail("打开虚拟设备目录失败：" + ex.Message);
        }
    }

    /// <summary>把选中的 profile 原始 JSON 写到导出目录。</summary>
    private static bool TryExportHidProfile(string profileId, out string message)
    {
        var library = HidProfileCatalog.FindLibrary();
        if (library is null)
        {
            message = $"未找到 {HidProfileCatalog.LibraryFileName}，无法导出虚拟鼠标 profile";
            return false;
        }

        if (!HidProfileCatalog.TryExport(library, profileId, null, out var written, out var error))
        {
            message = "导出虚拟鼠标 profile 失败：" + error;
            return false;
        }

        message = $"已导出虚拟鼠标 {profileId} -> {written}";
        return true;
    }

    private void SyncSelectionFromIndexText()
    {
        if (!int.TryParse(_cameraIndexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
        {
            SelectedCameraDevice = null;
            return;
        }

        SelectedCameraDevice = CameraDevices.FirstOrDefault(d => d.Index == index);
    }

    // ---------------- 命令 ----------------

    private void Fail(string message)
    {
        StatusText = message;
        StatusIsError = true;
    }

    private void OpenDataDirectory()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            Process.Start(new ProcessStartInfo(DataDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Fail("打开数据目录失败：" + ex.Message);
        }
    }

    private void OpenProjectLink()
    {
        if (ProjectLinkTarget is not { } target)
        {
            Fail("没有可打开的项目链接");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Fail("打开项目链接失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 全屏编辑器工具条上的「保存」：布局直接落盘并应用，不走本页其它字段的校验
    /// （那些字段没改动，内存里的设置对象仍是上次保存的值）。
    /// </summary>
    private void SaveLockScreenLayout(LockScreenLayout layout)
    {
        _settings.LockScreen = layout;
        _store.Save(_settings);
        _applier.ApplySettings();
        StatusText = "已保存";
        StatusIsError = false;
    }

    private void Save()
    {
        if (!int.TryParse(CameraIndexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var camera) || camera < 0)
        {
            Fail("摄像头序号无效");
            return;
        }

        if (!int.TryParse(LeaveTimeoutText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var leave) || leave < 3)
        {
            Fail("离开判定至少 3 秒");
            return;
        }

        if (!double.TryParse(ThresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold)
            || threshold is < 0.1 or > 0.95)
        {
            Fail("阈值需在 0.10 ~ 0.95");
            return;
        }

        if (!int.TryParse(FailTimesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var failTimes) || failTimes < 0)
        {
            Fail("失败次数需为 0 或正整数（0 = 关闭）");
            return;
        }

        if (!int.TryParse(UpgradeMinutesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var upgrade) || upgrade < 0)
        {
            Fail("升级锁屏分钟数需为 0 或正整数");
            return;
        }

        if (!int.TryParse(PauseMinutesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pause) || pause < 1)
        {
            Fail("暂停时长至少 1 分钟");
            return;
        }

        if (!int.TryParse(LogKeepDaysText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var keepDays) || keepDays < 1)
        {
            Fail("日志保留天数至少 1 天");
            return;
        }

        var sequence = EscapeSequenceText
            .Split([',', ' ', '，'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToArray();

        var parsed = VkNames.ParseSequence(sequence, out var error);
        if (parsed.Count == 0)
        {
            Fail("escape 序列无效：" + error);
            return;
        }

        var url = string.IsNullOrWhiteSpace(CameraUrl) ? null : CameraUrl.Trim();

        _settings.Camera.Index = camera;
        _settings.Camera.Url = url;
        _settings.Detection.LeaveTimeoutSec = leave;
        _settings.Identity.Enabled = IdentityEnabled;
        _settings.Identity.Threshold = threshold;
        _settings.Lock.EscapeSequence = sequence;
        _settings.Lock.Mode = SelectedLockMode;

        if (SelectedLockMode == LockScreenMode.TopmostThenOverlay)
        {
            if (!int.TryParse(OverlaySwitchText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var switchSec) || switchSec < 1)
            {
                Fail("切换秒数至少为 1 秒");
                return;
            }
            _settings.Lock.OverlaySwitchSec = switchSec;
        }
        _settings.Lock.OnFaceFailTimes = failTimes;
        _settings.Lock.UpgradeToSystemLockAfterMin = upgrade;
        _settings.Lock.TurnOffDisplay = TurnOffDisplay;
        _settings.Pause.DefaultMinutes = pause;
        _settings.SafeMode = SafeMode;
        _settings.Startup.RunAtLogin = RunAtLogin;
        _settings.Logging.Level = Levels.Contains(LogLevel) ? LogLevel : "info";
        _settings.Logging.KeepDays = keepDays;

        if (SelectedHidProfile is { } hidProfile)
        {
            if (!TryExportHidProfile(hidProfile.Id, out var hidMessage))
            {
                Fail(hidMessage);
                return;
            }

            _settings.Lock.HidMouseProfile = hidProfile.Id;
            HidProfilesNote = hidMessage;
        }

        // 编辑器里拖过 / 改过但没点它自己的保存时，底部「保存」一并写入
        _settings.LockScreen = LockScreenEditor.ToLayout();
        LockScreenEditor.MarkSaved();

        _store.Save(_settings);
        _applier.ApplySettings();

        StatusText = "已保存";
        StatusIsError = false;
    }
}
