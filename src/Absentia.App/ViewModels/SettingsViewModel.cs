using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Absentia.App.Localization;
using Absentia.App.Mvvm;
using Absentia.App.Services;
using Absentia.Core;

namespace Absentia.App.ViewModels;

/// <summary>设置页里的锁屏形态下拉项。</summary>
public sealed record LockModeOption(LockScreenMode Value, string Label, string Description);

/// <summary>设置页「界面语言」下拉项。Code 为空表示跟随系统 UI 语言。</summary>
public sealed record UiLanguageOption(string Code, string Label);

/// <summary>设置窗口左侧导航的七个分组。默认停在「概览」（状态先于设置）。</summary>
public enum SettingsSection
{
    Overview,
    Detection,
    Lock,
    Layout,
    General,

    /// <summary>诊断：只读自检 + 复制诊断信息 / 导出诊断包。</summary>
    Diagnostics,
    About,
}

/// <summary>宿主里能接收配置变更的接口（由 AppHost 实现）。</summary>
public interface ISettingsApplier
{
    void ApplySettings();
}

/// <summary>编辑器「预览」按钮的宿主能力（AppHost 实现）：用编辑器当前布局直接启动一次预览。</summary>
public interface ILockScreenPreviewHost
{
    bool TryStartLockScreenPreview(LockScreenLayout layout, out string error);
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
    private string _uiLanguage = string.Empty;
    private string _uiLanguageAtLoad = string.Empty;
    private string _statusText = string.Empty;
    private bool _statusIsError;
    private HidProfileInfo? _selectedHidProfile;
    private string _hidProfilesNote = string.Empty;
    private LockScreenProfile? _selectedLockScreenProfile;
    // ---------------- 导航 / 概览状态 ----------------

    private SettingsSection _selectedSection = SettingsSection.Overview;
    private PresenceState? _liveState;
    private DispatcherTimer? _liveTimer;
    private bool _viewIsActive;

    // ---------------- 在场判定：摄像头实时预览（共享主程序抓帧） ----------------
    private readonly Dispatcher _uiDispatcher;
    private CameraPreviewService? _previewCamera;
    private ImageSource? _previewImage;
    private string _previewStatusText = Loc.Get("settings.preview.waiting");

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
            OnPropertyChanged(nameof(IsDiagnostics));
            OnPropertyChanged(nameof(IsAbout));
            OnPropertyChanged(nameof(SectionTitle));
            OnPropertyChanged(nameof(SectionSubtitle));
            SyncPreviewLifecycle();
            SyncDiagnosticsLifecycle();
        }
    }

    // 七个分组的显隐：视图上七页各绑一个，只有当前分组可见。
    public bool IsOverview => _selectedSection == SettingsSection.Overview;
    public bool IsDetection => _selectedSection == SettingsSection.Detection;
    public bool IsLock => _selectedSection == SettingsSection.Lock;
    public bool IsLayout => _selectedSection == SettingsSection.Layout;
    public bool IsGeneral => _selectedSection == SettingsSection.General;
    public bool IsDiagnostics => _selectedSection == SettingsSection.Diagnostics;
    public bool IsAbout => _selectedSection == SettingsSection.About;

    /// <summary>页头标题（跟着左侧导航走）。</summary>
    public string SectionTitle => _selectedSection switch
    {
        SettingsSection.Detection => Loc.Get("settings.nav.detection"),
        SettingsSection.Lock => Loc.Get("settings.nav.lock"),
        SettingsSection.Layout => Loc.Get("common.lockScreenLayout"),
        SettingsSection.General => Loc.Get("settings.nav.general"),
        SettingsSection.Diagnostics => Loc.Get("settings.nav.diagnostics"),
        SettingsSection.About => Loc.Get("settings.nav.about"),
        _ => Loc.Get("settings.nav.overview"),
    };

    /// <summary>页头标题下面那句人话。</summary>
    public string SectionSubtitle => _selectedSection switch
    {
        SettingsSection.Detection => Loc.Get("settings.section.detection.subtitle"),
        SettingsSection.Lock => Loc.Get("settings.section.lock.subtitle"),
        SettingsSection.Layout => Loc.Get("settings.section.layout.subtitle"),
        SettingsSection.General => Loc.Get("settings.section.general.subtitle"),
        SettingsSection.Diagnostics => Loc.Get("settings.section.diagnostics.subtitle"),
        SettingsSection.About => Loc.Get("settings.section.about.subtitle"),
        _ => Loc.Get("settings.section.overview.subtitle"),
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
        PresenceState.Present => Loc.Get("state.present.title"),
        PresenceState.Suspect => Loc.Get("state.suspect.title"),
        PresenceState.Absent => Loc.Get("state.absent.title"),
        PresenceState.SafeLocked => Loc.Get("state.safelocked.title"),
        PresenceState.Paused => Loc.Get("common.paused"),
        PresenceState.Degraded => Loc.Get("camera.unavailable"),
        _ => Loc.Get("state.notrunning.title"),
    };

    public string LiveStateDetail => _liveState switch
    {
        PresenceState.Present => Loc.Get("state.present.detail"),
        PresenceState.Suspect => Loc.Get("state.suspect.detail"),
        PresenceState.Absent => Loc.Get("state.absent.detail"),
        PresenceState.SafeLocked => Loc.Get("state.safelocked.detail"),
        PresenceState.Paused => Loc.Get("state.paused.detail"),
        PresenceState.Degraded => Loc.Get("state.degraded.detail"),
        _ => Loc.Get("state.notrunning.detail"),
    };

    /// <summary>摄像头小卡上的状态徽标。</summary>
    public string CameraStateText => _liveState switch
    {
        PresenceState.Present or PresenceState.Suspect => Loc.Get("camera.state.recognizing"),
        PresenceState.Absent => Loc.Get("camera.state.absent"),
        PresenceState.Degraded => Loc.Get("camera.state.captureFailed"),
        PresenceState.SafeLocked => Loc.Get("camera.state.locked"),
        PresenceState.Paused => Loc.Get("common.paused"),
        _ => Loc.Get("camera.state.disconnected"),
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
        SyncDiagnosticsLifecycle();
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
    /// 切到「诊断」且窗口已显示时自动跑一遍自检（每次进来都重跑：用户点「重新检查」之前看到的
    /// 永远是他刚切过来那一刻的事实）。检查本身在线程池里跑，且自带防重入。
    /// </summary>
    private void SyncDiagnosticsLifecycle()
    {
        if (!_viewIsActive)
            return;

        if (_selectedSection == SettingsSection.Diagnostics)
            Diagnostics.Refresh();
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
            PreviewStatusText = Loc.Get("settings.preview.hostNotCapturing");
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
                var error = preview.LastError ?? Loc.Get("camera.unavailable");
                StopPreview();
                PreviewStatusText = Loc.Get("settings.preview.unavailablePrefix") + error;
                return;
            }

            if (!preview.IsAttachedToHost)
            {
                // 防御：Start 若没附着上而退回自开摄像头，立刻释放，绝不在设置页里独占设备。
                StopPreview();
                PreviewStatusText = Loc.Get("settings.preview.attachFailed");
                return;
            }

            PreviewStatusText = Loc.Get("settings.preview.waiting");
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
            PreviewStatusText = Loc.Get("settings.preview.unavailablePrefix") + ex.Message;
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
            PreviewStatusText = Loc.Get("settings.preview.live");
    }

    // ---------------- 概览卡上的关键数值（读当前编辑值，不读已保存值） ----------------

    /// <summary>锁屏形态摘要。</summary>
    public string LockModeSummary => _selectedLockMode switch
    {
        LockScreenMode.Topmost => Loc.Get("lockmode.topmost.short"),
        LockScreenMode.WinlogonOverlay => Loc.Get("lockmode.winlogon.short"),
        _ => Loc.Get("lockmode.hybrid.summary"),
    };

    /// <summary>锁屏形态下面那行小字。</summary>
    public string LockModeDetail
    {
        get
        {
            switch (_selectedLockMode)
            {
                case LockScreenMode.Topmost:
                    return Loc.Get("lockmode.topmost.detail");
                case LockScreenMode.WinlogonOverlay:
                    return Loc.Get("lockmode.winlogon.detail");
                default:
                    return TryParseInt(_overlaySwitchText, out var sec) && sec > 0
                        ? Loc.Format("lockmode.hybrid.detailFormat", sec)
                        : Loc.Get("lockmode.hybrid.invalid");
            }
        }
    }

    public string LeaveTimeoutSummary
        => TryParseInt(_leaveTimeoutText, out var leaveSec) ? Loc.Format("summary.seconds", leaveSec) : Loc.Get("summary.invalid");

    /// <summary>滑块上限标签（原 XAML StringFormat 里的「N 秒 上限」）。</summary>
    public string LeaveTimeoutSliderLabel => Loc.Format("settings.detection.leave.maxLabel", (int)_leaveTimeoutSliderMaximum);

    public string OverlaySwitchSliderLabel => Loc.Format("settings.detection.leave.maxLabel", (int)_overlaySwitchSliderMaximum);

    public string LeaveTimeoutDetail => Loc.Get("settings.overview.leave.detail");

    public string IdentitySummary => _identityEnabled ? Loc.Get("common.enabled") : Loc.Get("common.disabled");

    public string IdentityDetail
    {
        get
        {
            if (!_identityEnabled)
                return Loc.Get("settings.overview.identity.anyone");

            return double.TryParse(_thresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                ? Loc.Format("settings.overview.identity.thresholdFormat", _thresholdText)
                : Loc.Get("settings.overview.identity.thresholdInvalid");
        }
    }

    public string UpgradeLockSummary
        => TryParseInt(_upgradeMinutesText, out var upgradeMin) && upgradeMin > 0 ? Loc.Format("summary.minutes", upgradeMin) : Loc.Get("common.disabled");

    public string UpgradeLockDetail
    {
        get
        {
            return TryParseInt(_upgradeMinutesText, out var upgradeMin) && upgradeMin > 0
                ? Loc.Get("settings.overview.upgrade.detail")
                : Loc.Get("settings.overview.upgrade.off");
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

        LockScreenProfileManager.Ensure(_settings);
        // 显示器分辨率可能在主程序运行期间被改过：每次打开设置时按当前主屏重新对齐布局画布（等比缩放）。
        LockScreenCanvas.SyncToPrimaryScreen(_settings.LockScreen);

        SaveCommand = new RelayCommand(Save);
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke(this, EventArgs.Empty));
        OpenSetupCommand = new RelayCommand(() => _openSetup?.Invoke(), () => _openSetup is not null);
        OpenProjectLinkCommand = new RelayCommand(OpenProjectLink, () => ProjectLinkTarget is not null);
        OpenDataDirectoryCommand = new RelayCommand(OpenDataDirectory);
        OpenHidProfilesDirectoryCommand = new RelayCommand(OpenHidProfilesDirectory);
        OpenLockScreenEditorCommand = new RelayCommand(
            () => OpenLockScreenEditorRequested?.Invoke(this, EventArgs.Empty));
        NewLockScreenProfileCommand = new RelayCommand(
            CreateLockScreenProfileCopy,
            () => LockScreenProfiles.Count < LockScreenProfileManager.MaxProfiles);
        DeleteLockScreenProfileCommand = new RelayCommand(
            DeleteLockScreenProfile,
            () => LockScreenProfiles.Count > 1);
        Diagnostics = new DiagnosticsViewModel(_store);

        AppVersion = FormatVersion();
        LoadFromSettings();
        foreach (var profile in _settings.LockScreenProfiles)
            LockScreenProfiles.Add(profile);
        _selectedLockScreenProfile = LockScreenProfiles.FirstOrDefault(p => p.Id == _settings.ActiveLockScreenProfileId)
            ?? LockScreenProfiles.FirstOrDefault();
        LockScreenEditor = new LockScreenEditorViewModel(_settings.LockScreen, SaveLockScreenLayout) { Owner = this };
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

    /// <summary>所有已保存的锁屏配置（与 <see cref="Settings.LockScreenProfiles"/> 同一批对象）。</summary>
    public ObservableCollection<LockScreenProfile> LockScreenProfiles { get; } = [];

    /// <summary>
    /// 当前使用的锁屏配置（设置页 ComboBox 与编辑器顶部下拉共享）。
    /// 选择新配置时会先把编辑器里的改动写回旧配置，再切换 / 落盘 / 重新加载编辑器。
    /// </summary>
    public LockScreenProfile? SelectedLockScreenProfile
    {
        get => _selectedLockScreenProfile;
        set
        {
            if (value is null || ReferenceEquals(_selectedLockScreenProfile, value))
                return;
            SwitchLockScreenProfile(value);
        }
    }

    public RelayCommand NewLockScreenProfileCommand { get; }
    public RelayCommand DeleteLockScreenProfileCommand { get; }

    /// <summary>诊断分组：只读自检项、复制诊断信息、导出诊断包。</summary>
    public DiagnosticsViewModel Diagnostics { get; }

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
                return Loc.Format("settings.camera.enumFailedFormat", _cameraEnumerationError ?? Loc.Get("settings.camera.enumEmpty"));

            if (_selectedCameraDevice is null)
                return Loc.Format("settings.camera.indexNotListedFormat", _cameraIndexText);

            return Loc.Get("settings.camera.indexOrderNote");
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
                return Loc.Get("settings.camera.networkStream");

            return _selectedCameraDevice is { } device
                ? device.DisplayName
                : Loc.Format("settings.camera.deviceIndexFormat", _cameraIndexText);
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
                : Loc.Get("settings.camera.localDeviceDetail");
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
                OnPropertyChanged(nameof(LeaveTimeoutSliderLabel));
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
        new(LockScreenMode.Topmost, Loc.Get("settings.lock.mode.topmost.title"), Loc.Get("settings.lock.mode.topmost.desc")),
        new(LockScreenMode.WinlogonOverlay, Loc.Get("settings.lock.mode.winlogon.title"), Loc.Get("settings.lock.mode.winlogon.desc")),
        new(LockScreenMode.TopmostThenOverlay, Loc.Get("settings.lock.mode.hybrid.title"), Loc.Get("settings.lock.mode.hybrid.desc")),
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
                OnPropertyChanged(nameof(OverlaySwitchSliderLabel));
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

    // ---------------- 界面语言 ----------------

    /// <summary>可选语言：自动（跟随系统）+ 8 种语言（zh-Hans 与 zh-CN 共用简体中文，不重复列出）。</summary>
    public IReadOnlyList<UiLanguageOption> UiLanguageOptions { get; } =
    [
        new(string.Empty, Loc.Get("settings.language.auto")),
        new("zh-CN", Loc.Get("language.zhCN")),
        new("zh-TW", Loc.Get("language.zhTW")),
        new("en-US", Loc.Get("language.enUS")),
        new("ja-JP", Loc.Get("language.jaJP")),
        new("ko-KR", Loc.Get("language.koKR")),
        new("fr-FR", Loc.Get("language.frFR")),
        new("de-DE", Loc.Get("language.deDE")),
        new("es-ES", Loc.Get("language.esES")),
    ];

    /// <summary>空字符串 = 跟随 Windows 系统 UI 语言；其余为 Loc 支持的语言代码。重启后生效。</summary>
    public string UiLanguage
    {
        get => _uiLanguage;
        set => SetProperty(ref _uiLanguage, value ?? string.Empty);
    }

    // ---------------- 关于 ----------------

    public string AppVersion { get; }

    public string RuntimeDescription => RuntimeInformation.FrameworkDescription;

    public static string DataDirectory => FirstRunService.DataDirectory;

    public string ProjectLinkText => ProjectLinkTarget is { } target
        ? target
        : Loc.Get("settings.about.projectLink.unconfigured");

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
        UiLanguage = _uiLanguageAtLoad = Loc.NormalizeUiLanguage(_settings.UiLanguage);

        // 滑块范围不再固定：已保存的值比默认范围大时跟着放大，避免 WPF 把超出 Maximum 的值悄悄截断。
        _leaveTimeoutSliderMaximum = Math.Max(120, _settings.Detection.LeaveTimeoutSec);
        _overlaySwitchSliderMaximum = Math.Max(30, _settings.Lock.OverlaySwitchSec);
        OnPropertyChanged(nameof(LeaveTimeoutSliderMaximum));
        OnPropertyChanged(nameof(OverlaySwitchSliderMaximum));
        OnPropertyChanged(nameof(LeaveTimeoutSliderLabel));
        OnPropertyChanged(nameof(OverlaySwitchSliderLabel));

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
                    Loc.Format("settings.hid.libraryMissingFormat", HidProfileCatalog.LibraryFileName, _settings.Lock.HidMouseProfile);
                OnPropertyChanged(nameof(HidProfilesAvailable));
                return;
            }

            foreach (var profile in HidProfileCatalog.ListMice(library))
                HidMouseProfiles.Add(profile);

            OnPropertyChanged(nameof(HidProfilesAvailable));

            if (HidMouseProfiles.Count == 0)
            {
                HidProfilesNote = Loc.Format("settings.hid.noProfilesFormat", HidProfileCatalog.LibraryFileName);
                return;
            }

            SelectedHidProfile =
                HidMouseProfiles.FirstOrDefault(p => p.Id == _settings.Lock.HidMouseProfile)
                ?? HidMouseProfiles.FirstOrDefault(p => p.Id == HidProfileCatalog.DefaultMouseProfileId)
                ?? HidMouseProfiles[0];

            HidProfilesNote =
                Loc.Format("settings.hid.profilesNoteFormat", HidMouseProfiles.Count, library, HidProfilesDirectory);
        }
        catch (Exception ex)
        {
            Log.Warn("读取 HIDMaestro profile 目录失败：" + ex.Message);
            HidProfilesNote = Loc.Get("settings.hid.readProfilesFailedPrefix") + ex.Message;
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
            Fail(Loc.Get("settings.hid.openDirFailedPrefix") + ex.Message);
        }
    }

    /// <summary>把选中的 profile 原始 JSON 写到导出目录。</summary>
    private static bool TryExportHidProfile(string profileId, out string message)
    {
        var library = HidProfileCatalog.FindLibrary();
        if (library is null)
        {
            message = Loc.Format("settings.hid.exportLibraryMissingFormat", HidProfileCatalog.LibraryFileName);
            return false;
        }

        if (!HidProfileCatalog.TryExport(library, profileId, null, out var written, out var error))
        {
            message = Loc.Get("settings.hid.exportFailedPrefix") + error;
            return false;
        }

        message = Loc.Format("settings.hid.exportedFormat", profileId, written);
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
            Fail(Loc.Get("settings.data.openFailedPrefix") + ex.Message);
        }
    }

    private void OpenProjectLink()
    {
        if (ProjectLinkTarget is not { } target)
        {
            Fail(Loc.Get("settings.projectLink.none"));
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Fail(Loc.Get("settings.projectLink.openFailedPrefix") + ex.Message);
        }
    }

    /// <summary>
    /// 全屏编辑器工具条上的「保存」：布局直接落盘并应用，不走本页其它字段的校验
    /// （那些字段没改动，内存里的设置对象仍是上次保存的值）。
    /// </summary>
    private void SaveLockScreenLayout(LockScreenLayout layout)
    {
        LockScreenProfileManager.SetActiveLayout(_settings, layout);
        _store.Save(_settings);
        _applier.ApplySettings();
        StatusText = Loc.Get("common.saved");
        StatusIsError = false;
    }

    /// <summary>
    /// 切到另一套锁屏配置：先把编辑器里尚未保存的布局写回旧配置（避免切换丢改动），
    /// 再激活新配置、对齐画布、落盘并让编辑器加载新布局。
    /// </summary>
    private void SwitchLockScreenProfile(LockScreenProfile target)
    {
        if (!LockScreenProfiles.Contains(target))
            return;

        var previous = LockScreenProfiles.FirstOrDefault(p => p.Id == _settings.ActiveLockScreenProfileId);
        if (previous is not null && !ReferenceEquals(previous, target))
        {
            previous.Layout = LockScreenEditor.ToLayout();
            if (previous.Id == _settings.ActiveLockScreenProfileId)
                _settings.LockScreen = previous.Layout;
        }

        if (!LockScreenProfileManager.Activate(_settings, target.Id))
            return;

        LockScreenCanvas.SyncToPrimaryScreen(target.Layout);
        _selectedLockScreenProfile = target;
        OnPropertyChanged(nameof(SelectedLockScreenProfile));
        LockScreenEditor.LoadLayout(target.Layout);

        try
        {
            _store.Save(_settings);
            _applier.ApplySettings();
        }
        catch (Exception ex)
        {
            Fail(Loc.Get("settings.layout.profiles.saveFailedPrefix") + ex.Message);
            return;
        }

        StatusText = Loc.Format("settings.layout.profiles.switchedFormat", target.Name);
        StatusIsError = false;
        RaiseLockScreenProfileCommands();
    }

    /// <summary>
    /// 重命名当前选中的锁屏配置（供编辑器里的「管理锁屏配置」对话框使用）。
    /// 成功时落盘并返回 true；失败时 error 是已本地化的原因。
    /// </summary>
    public bool TryRenameSelectedLockScreenProfile(string newName, out string error)
    {
        error = string.Empty;
        var profile = _selectedLockScreenProfile;
        if (profile is null)
        {
            error = Loc.Get("settings.layout.profiles.nameEmpty");
            return false;
        }

        var name = (newName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            error = Loc.Get("settings.layout.profiles.nameEmpty");
            return false;
        }
        if (name.Length > LockScreenProfileManager.MaxNameLength)
        {
            error = Loc.Format("settings.layout.profiles.nameTooLongFormat", LockScreenProfileManager.MaxNameLength);
            return false;
        }
        if (LockScreenProfiles.Any(p => !ReferenceEquals(p, profile)
                && string.Equals((p.Name ?? string.Empty).Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            error = Loc.Get("settings.layout.profiles.nameDuplicate");
            return false;
        }

        if (string.Equals(profile.Name, name, StringComparison.Ordinal))
            return true;

        var previous = profile.Name;
        profile.Name = name;
        try
        {
            _store.Save(_settings);
            _applier.ApplySettings();
        }
        catch (Exception ex)
        {
            profile.Name = previous;
            error = Loc.Get("settings.layout.profiles.saveFailedPrefix") + ex.Message;
            return false;
        }

        StatusText = Loc.Format("settings.layout.profiles.renamedFormat", name);
        StatusIsError = false;
        return true;
    }

    /// <summary>编辑器「预览」：把当前编辑结果（含未保存改动）交给宿主显示，不改 settings。</summary>
    public bool TryStartLockScreenPreview(out string error)
    {
        error = string.Empty;
        if (_applier is not ILockScreenPreviewHost host)
        {
            error = Loc.Get("editor.preview.unavailable");
            return false;
        }
        return host.TryStartLockScreenPreview(LockScreenEditor.ToLayout(), out error);
    }

    private void CreateLockScreenProfileCopy()
    {
        if (LockScreenProfiles.Count >= LockScreenProfileManager.MaxProfiles)
        {
            Fail(Loc.Format("settings.layout.profiles.maxFormat", LockScreenProfileManager.MaxProfiles));
            return;
        }

        if (_selectedLockScreenProfile is not null)
        {
            _selectedLockScreenProfile.Layout = LockScreenEditor.ToLayout();
            _settings.LockScreen = _selectedLockScreenProfile.Layout;
        }

        var name = NextLockScreenProfileName();
        var copy = LockScreenProfileManager.CreateCopy(_settings, name);
        if (copy is null)
        {
            Fail(Loc.Format("settings.layout.profiles.maxFormat", LockScreenProfileManager.MaxProfiles));
            return;
        }

        LockScreenProfiles.Add(copy);
        SwitchLockScreenProfile(copy);
        StatusText = Loc.Format("settings.layout.profiles.createdFormat", copy.Name);
        StatusIsError = false;
        RaiseLockScreenProfileCommands();
    }

    private string NextLockScreenProfileName()
    {
        for (var n = 1; n < 10000; n++)
        {
            var candidate = Loc.Format("settings.layout.profiles.copyNameFormat", n);
            if (!LockScreenProfiles.Any(p => string.Equals(p.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }
        return Loc.Get("settings.layout.profiles.unnamed");
    }

    private void DeleteLockScreenProfile()
    {
        var target = _selectedLockScreenProfile;
        if (target is null)
            return;
        if (LockScreenProfiles.Count <= 1)
        {
            Fail(Loc.Get("settings.layout.profiles.deleteLast"));
            return;
        }

        var confirm = MessageBox.Show(
            Loc.Format("settings.layout.profiles.deleteConfirmFormat", target.Name),
            Loc.Get("settings.layout.profiles.deleteConfirmTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        var wasActive = _settings.ActiveLockScreenProfileId == target.Id;
        if (!LockScreenProfileManager.Delete(_settings, target.Id))
        {
            Fail(Loc.Get("settings.layout.profiles.deleteLast"));
            return;
        }
        LockScreenProfiles.Remove(target);

        if (wasActive || ReferenceEquals(_selectedLockScreenProfile, target))
        {
            var next = LockScreenProfiles.FirstOrDefault(p => p.Id == _settings.ActiveLockScreenProfileId)
                ?? LockScreenProfiles.FirstOrDefault();
            if (next is not null)
            {
                _selectedLockScreenProfile = next;
                OnPropertyChanged(nameof(SelectedLockScreenProfile));
                LockScreenCanvas.SyncToPrimaryScreen(next.Layout);
                LockScreenEditor.LoadLayout(next.Layout);
            }
        }

        _store.Save(_settings);
        _applier.ApplySettings();
        StatusText = Loc.Format("settings.layout.profiles.deletedFormat", target.Name);
        StatusIsError = false;
        RaiseLockScreenProfileCommands();
    }

    private void RaiseLockScreenProfileCommands()
    {
        NewLockScreenProfileCommand.RaiseCanExecuteChanged();
        DeleteLockScreenProfileCommand.RaiseCanExecuteChanged();
    }

    private void Save()
    {
        if (!int.TryParse(CameraIndexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var camera) || camera < 0)
        {
            Fail(Loc.Get("settings.validation.cameraIndex"));
            return;
        }

        if (!int.TryParse(LeaveTimeoutText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var leave) || leave < 3)
        {
            Fail(Loc.Get("settings.validation.leaveTimeout"));
            return;
        }

        if (!double.TryParse(ThresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold)
            || threshold is < 0.1 or > 0.95)
        {
            Fail(Loc.Get("settings.validation.threshold"));
            return;
        }

        if (!int.TryParse(FailTimesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var failTimes) || failTimes < 0)
        {
            Fail(Loc.Get("settings.validation.failTimes"));
            return;
        }

        if (!int.TryParse(UpgradeMinutesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var upgrade) || upgrade < 0)
        {
            Fail(Loc.Get("settings.validation.upgradeMinutes"));
            return;
        }

        if (!int.TryParse(PauseMinutesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pause) || pause < 1)
        {
            Fail(Loc.Get("settings.validation.pauseMinutes"));
            return;
        }

        if (!int.TryParse(LogKeepDaysText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var keepDays) || keepDays < 1)
        {
            Fail(Loc.Get("settings.validation.logKeepDays"));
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
            Fail(Loc.Get("settings.validation.escapePrefix") + error);
            return;
        }

        var url = string.IsNullOrWhiteSpace(CameraUrl) ? null : CameraUrl.Trim();

        if (_selectedLockScreenProfile is { } selectedProfile)
        {
            var profileName = (selectedProfile.Name ?? string.Empty).Trim();
            if (profileName.Length == 0)
            {
                Fail(Loc.Get("settings.layout.profiles.nameEmpty"));
                return;
            }
            if (profileName.Length > LockScreenProfileManager.MaxNameLength)
            {
                Fail(Loc.Format("settings.layout.profiles.nameTooLongFormat", LockScreenProfileManager.MaxNameLength));
                return;
            }
            if (LockScreenProfiles.Any(p => !ReferenceEquals(p, selectedProfile)
                    && string.Equals((p.Name ?? string.Empty).Trim(), profileName, StringComparison.OrdinalIgnoreCase)))
            {
                Fail(Loc.Get("settings.layout.profiles.nameDuplicate"));
                return;
            }
            if (!string.Equals(selectedProfile.Name, profileName, StringComparison.Ordinal))
                selectedProfile.Name = profileName;
        }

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
                Fail(Loc.Get("settings.validation.switchSec"));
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
        _settings.UiLanguage = Loc.NormalizeUiLanguage(UiLanguage);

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
        LockScreenProfileManager.SetActiveLayout(_settings, LockScreenEditor.ToLayout());
        LockScreenEditor.MarkSaved();

        _store.Save(_settings);
        _applier.ApplySettings();

        // 语言只在启动时选定：改了语言时明确提示重启后生效，不假装已经切换。
        var languageChanged = !string.Equals(_settings.UiLanguage, _uiLanguageAtLoad, StringComparison.Ordinal);
        StatusText = Loc.Get(languageChanged ? "settings.language.savedRestart" : "common.saved");
        StatusIsError = false;
        if (languageChanged)
            _uiLanguageAtLoad = _settings.UiLanguage;
    }
}
