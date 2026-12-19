using System.Windows;
using Absentia.App.ViewModels;
using Absentia.Core;

namespace Absentia.App.Services;

/// <summary>
/// AppHost 与界面之间的唯一通道。AppHost 只负责状态机/计时/检测，
/// 所有"开窗、弹气泡、铺遮罩"都从这里出去 —— UI 层因此可以单独替换。
/// </summary>
public interface IAppUi
{
    void ShowToast(string title, string body, int seconds = 6);

    void ShowOverlay(string escapeHint, string modeLabel = "", LockScreenLayout? layout = null);

    void HideOverlay();

    void ShowSettings();

    /// <param name="onTemplateSaved">模板保存回调（宿主用来刷新识别模板）。</param>
    /// <param name="onEnrollClosed">录入窗口关闭回调（宿主用来重启常驻抓帧）。</param>
    void ShowEnroll(Action onTemplateSaved, Action onEnrollClosed);

    /// <param name="onCompleted">引导完成回调，可为 null（从设置里重入时不需要额外动作）。</param>
    void ShowSetupWizard(Action? onCompleted = null);
}

public sealed class AppUiService : IAppUi
{
    private readonly Settings _settings;
    private readonly SettingsStore _settingsStore;
    private readonly TemplateStore _templateStore;
    private readonly ISettingsApplier _applier;
    private readonly OverlayManager _overlay = new();
    private readonly ToastHost _toast = new();
    // 设置窗口只允许一个实例：再次打开时不新建，只把已开着的那个恢复并置前。
    // （应用级单实例由 App.xaml.cs 的 Local\Absentia.SingleInstance 互斥量负责，这里只管窗口。）
    private SettingsWindow? _settingsWindow;

    public AppUiService(
        Settings settings,
        SettingsStore settingsStore,
        TemplateStore templateStore,
        ISettingsApplier applier)
    {
        _settings = settings;
        _settingsStore = settingsStore;
        _templateStore = templateStore;
        _applier = applier;
    }

    public void ShowToast(string title, string body, int seconds = 6) => _toast.Show(title, body, seconds);

    public void ShowOverlay(string escapeHint, string modeLabel = "", LockScreenLayout? layout = null) =>
        _overlay.ShowAll(escapeHint, modeLabel, layout ?? _settings.LockScreen);

    public void HideOverlay() => _overlay.HideAll();

    public void ShowSettings()
    {
        if (_settingsWindow is { } existing)
        {
            if (!existing.IsVisible) existing.Show();
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var viewModel = new SettingsViewModel(_settings, _settingsStore, _applier, () => ShowSetupWizard());
        var window = new SettingsWindow(viewModel);
        _settingsWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_settingsWindow, window)) _settingsWindow = null;
        };
        Show(window);
    }

    public void ShowEnroll(Action onTemplateSaved, Action onEnrollClosed)
    {
        var viewModel = new ViewModels.EnrollViewModel(_settings, _templateStore, onTemplateSaved);
        var window = new EnrollWizard(viewModel);
        window.Closed += (_, _) => onEnrollClosed();
        Show(window);
    }

    public void ShowSetupWizard(Action? onCompleted = null)
    {
        var window = SetupWizard.Create(_settings, _templateStore, new FirstRunService(), onCompleted);
        Show(window);
    }

    private static void Show(Window window)
    {
        window.Show();
        window.Activate();
    }
}
