using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Absentia.App.Mvvm;
using Absentia.App.Services;
using Absentia.Core;

namespace Absentia.App.ViewModels;

/// <summary>设置页里的锁屏形态下拉项。</summary>
public sealed record LockModeOption(LockScreenMode Value, string Label, string Description);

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
        set => SetProperty(ref _cameraUrl, value);
    }

    public string LeaveTimeoutText
    {
        get => _leaveTimeoutText;
        set => SetProperty(ref _leaveTimeoutText, value);
    }

    public bool IdentityEnabled
    {
        get => _identityEnabled;
        set => SetProperty(ref _identityEnabled, value);
    }

    public string ThresholdText
    {
        get => _thresholdText;
        set => SetProperty(ref _thresholdText, value);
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
            }
        }
    }

    public bool SwitchSecondsEnabled => _selectedLockMode == LockScreenMode.TopmostThenOverlay;

    /// <summary>当前选中锁屏形态的说明文字。</summary>
    public string SelectedLockModeDescription =>
        LockModeOptions.FirstOrDefault(o => o.Value == _selectedLockMode)?.Description ?? string.Empty;

    private string _overlaySwitchText = "8";

    /// <summary>TopmostThenOverlay 模式下等多少秒切换。</summary>
    public string OverlaySwitchText
    {
        get => _overlaySwitchText;
        set => SetProperty(ref _overlaySwitchText, value);
    }

    public string EscapeSequenceText
    {
        get => _escapeSequenceText;
        set => SetProperty(ref _escapeSequenceText, value);
    }

    public string FailTimesText
    {
        get => _failTimesText;
        set => SetProperty(ref _failTimesText, value);
    }

    public string UpgradeMinutesText
    {
        get => _upgradeMinutesText;
        set => SetProperty(ref _upgradeMinutesText, value);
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
