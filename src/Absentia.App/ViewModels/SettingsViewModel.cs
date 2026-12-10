using System.Globalization;
using Absentia.App.Mvvm;
using Absentia.Core;

namespace Absentia.App.ViewModels;

/// <summary>宿主里能接收配置变更的接口（由 AppHost 实现）。</summary>
public interface ISettingsApplier
{
    void ApplySettings();
}

/// <summary>
/// 设置窗口的 ViewModel：绑定 Settings 的全部可编辑字段，
/// 校验规则与保存语义和重构前逐条一致（错误文案保持原样）。
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly Settings _settings;
    private readonly SettingsStore _store;
    private readonly ISettingsApplier _applier;
    private readonly Action? _openSetup;

    private string _cameraIndexText = string.Empty;
    private string _cameraUrl = string.Empty;
    private string _leaveTimeoutText = string.Empty;
    private bool _identityEnabled;
    private string _thresholdText = string.Empty;
    private string _escapeSequenceText = string.Empty;
    private string _failTimesText = string.Empty;
    private string _upgradeMinutesText = string.Empty;
    private bool _turnOffDisplay;
    private string _pauseMinutesText = string.Empty;
    private bool _safeMode;
    private string _statusText = string.Empty;
    private bool _statusIsError;

    public SettingsViewModel(Settings settings, SettingsStore store, ISettingsApplier applier, Action? openSetup = null)
    {
        _settings = settings;
        _store = store;
        _applier = applier;
        _openSetup = openSetup;

        SaveCommand = new RelayCommand(Save);
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke(this, EventArgs.Empty));
        OpenSetupCommand = new RelayCommand(
            () => _openSetup?.Invoke(),
            () => _openSetup is not null);

        LoadFromSettings();
    }

    /// <summary>请求宿主窗口关闭（Cancel / 保存后自动关闭都不做，保持原有「保存不关窗」行为）。</summary>
    public event EventHandler? CloseRequested;

    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand OpenSetupCommand { get; }

    public string CameraIndexText
    {
        get => _cameraIndexText;
        set => SetProperty(ref _cameraIndexText, value);
    }

    /// <summary>摄像头网络流地址（settings 里原本就有 camera.url，界面此前没有暴露）。</summary>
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

    private void LoadFromSettings()
    {
        CameraIndexText = _settings.Camera.Index.ToString(CultureInfo.InvariantCulture);
        CameraUrl = _settings.Camera.Url ?? string.Empty;
        LeaveTimeoutText = _settings.Detection.LeaveTimeoutSec.ToString(CultureInfo.InvariantCulture);
        IdentityEnabled = _settings.Identity.Enabled;
        ThresholdText = _settings.Identity.Threshold.ToString("0.###", CultureInfo.InvariantCulture);
        EscapeSequenceText = string.Join(", ", _settings.Lock.EscapeSequence);
        FailTimesText = _settings.Lock.OnFaceFailTimes.ToString(CultureInfo.InvariantCulture);
        UpgradeMinutesText = _settings.Lock.UpgradeToSystemLockAfterMin.ToString(CultureInfo.InvariantCulture);
        TurnOffDisplay = _settings.Lock.TurnOffDisplay;
        PauseMinutesText = _settings.Pause.DefaultMinutes.ToString(CultureInfo.InvariantCulture);
        SafeMode = _settings.SafeMode;
        StatusText = string.Empty;
        StatusIsError = false;
    }

    private void Fail(string message)
    {
        StatusText = message;
        StatusIsError = true;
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
        _settings.Lock.OnFaceFailTimes = failTimes;
        _settings.Lock.UpgradeToSystemLockAfterMin = upgrade;
        _settings.Lock.TurnOffDisplay = TurnOffDisplay;
        _settings.Pause.DefaultMinutes = pause;
        _settings.SafeMode = SafeMode;

        _store.Save(_settings);
        _applier.ApplySettings();

        StatusText = "已保存";
        StatusIsError = false;
    }
}
