using System.Windows;
using Absentia.App.Chrome;
using Absentia.App.ViewModels;

namespace Absentia.App;

/// <summary>
/// 设置窗口：只有 DataContext 装配、锁屏布局编辑器窗口的开合与关闭生命周期，
/// 业务都在 <see cref="SettingsViewModel"/>。
/// </summary>
public partial class SettingsWindow : ChromeWindow
{
    private readonly SettingsViewModel _viewModel;
    private LockScreenEditorWindow? _editorWindow;

    public SettingsWindow(SettingsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        viewModel.CloseRequested += (_, _) => Close();
        viewModel.OpenLockScreenEditorRequested += (_, _) => OpenLockScreenEditor();
    }

    /// <summary>
    /// 打开全屏锁屏布局编辑器（设置页里只留一个按钮）。
    /// 同时只留一个实例：已经开着就拉到前台；Owner 设为设置窗口，
    /// 编辑器始终盖在设置页之上，并随设置窗口一起关闭。
    /// </summary>
    private void OpenLockScreenEditor()
    {
        if (_editorWindow is { IsLoaded: true })
        {
            _editorWindow.Activate();
            return;
        }

        var window = new LockScreenEditorWindow(_viewModel.LockScreenEditor) { Owner = this };
        window.Closed += (_, _) => _editorWindow = null;
        _editorWindow = window;
        window.Show();
    }
}
