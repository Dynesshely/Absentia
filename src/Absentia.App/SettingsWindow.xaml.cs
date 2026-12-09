using System.Windows;
using Absentia.App.Chrome;
using Absentia.Core;

namespace Absentia.App;

public partial class SettingsWindow : ChromeWindow
{
    private readonly Settings _settings;
    private readonly SettingsStore _store;
    private readonly AppHost _host;

    public SettingsWindow(Settings settings, SettingsStore store, AppHost host)
    {
        _settings = settings;
        _store = store;
        _host = host;

        InitializeComponent();

        CameraIndexBox.Text = settings.Camera.Index.ToString();
        LeaveTimeoutBox.Text = settings.Detection.LeaveTimeoutSec.ToString();
        IdentityEnabledBox.IsChecked = settings.Identity.Enabled;
        ThresholdBox.Text = settings.Identity.Threshold.ToString("0.###");
        EscapeBox.Text = string.Join(", ", settings.Lock.EscapeSequence);
        FailTimesBox.Text = settings.Lock.OnFaceFailTimes.ToString();
        UpgradeBox.Text = settings.Lock.UpgradeToSystemLockAfterMin.ToString();
        TurnOffDisplayBox.IsChecked = settings.Lock.TurnOffDisplay;
        PauseBox.Text = settings.Pause.DefaultMinutes.ToString();
        SafeModeBox.IsChecked = settings.SafeMode;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(CameraIndexBox.Text, out var camera) || camera < 0)
        {
            StatusText.Text = "摄像头序号无效";
            return;
        }

        if (!int.TryParse(LeaveTimeoutBox.Text, out var leave) || leave < 3)
        {
            StatusText.Text = "离开判定至少 3 秒";
            return;
        }

        if (!double.TryParse(ThresholdBox.Text, out var threshold) || threshold is < 0.1 or > 0.95)
        {
            StatusText.Text = "阈值需在 0.10 ~ 0.95";
            return;
        }

        if (!int.TryParse(FailTimesBox.Text, out var failTimes) || failTimes < 0)
        {
            StatusText.Text = "失败次数需为 0 或正整数（0 = 关闭）";
            return;
        }

        if (!int.TryParse(UpgradeBox.Text, out var upgrade) || upgrade < 0)
        {
            StatusText.Text = "升级锁屏分钟数需为 0 或正整数";
            return;
        }

        if (!int.TryParse(PauseBox.Text, out var pause) || pause < 1)
        {
            StatusText.Text = "暂停时长至少 1 分钟";
            return;
        }

        var sequence = EscapeBox.Text
            .Split([',', ' ', '，'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToArray();

        var parsed = VkNames.ParseSequence(sequence, out var error);
        if (parsed.Count == 0)
        {
            StatusText.Text = "escape 序列无效：" + error;
            return;
        }

        _settings.Camera.Index = camera;
        _settings.Detection.LeaveTimeoutSec = leave;
        _settings.Identity.Enabled = IdentityEnabledBox.IsChecked == true;
        _settings.Identity.Threshold = threshold;
        _settings.Lock.EscapeSequence = sequence;
        _settings.Lock.OnFaceFailTimes = failTimes;
        _settings.Lock.UpgradeToSystemLockAfterMin = upgrade;
        _settings.Lock.TurnOffDisplay = TurnOffDisplayBox.IsChecked == true;
        _settings.Pause.DefaultMinutes = pause;
        _settings.SafeMode = SafeModeBox.IsChecked == true;

        _store.Save(_settings);
        _host.ApplySettings();
        StatusText.Text = "已保存";
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
