using System.ComponentModel;
using System.Windows;
using Absentia.App.Chrome;
using Absentia.App.ViewModels;

namespace Absentia.App;

/// <summary>
/// 设置窗口：只有 DataContext 装配、宿主状态轮询的生命周期、锁屏布局编辑器窗口的开合与关闭生命周期，
/// 业务都在 <see cref="SettingsViewModel"/>。
/// </summary>
public partial class SettingsWindow : ChromeWindow
{
    private readonly SettingsViewModel _viewModel;
    private LockScreenEditorWindow? _editorWindow;
    private bool _liveStatusStarted;

    public SettingsWindow(SettingsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        viewModel.CloseRequested += (_, _) => Close();
        viewModel.OpenLockScreenEditorRequested += (_, _) => OpenLockScreenEditor();

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    /// <summary>
    /// 窗口真正可见之后才开始轮询（构造期读 <c>AppHost.Current</c> 没有意义，也避免未显示的窗口空转定时器）。
    /// 概览页的状态卡、摄像头徽标都靠它。
    /// </summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_liveStatusStarted)
            return;

        _liveStatusStarted = true;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.StartLiveStatus();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_liveStatusStarted)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.StopLiveStatus();
            _liveStatusStarted = false;
        }

        Loaded -= OnLoaded;
        Closed -= OnClosed;
    }

    /// <summary>切换左侧分组时把内容滚回顶部：从长页切到短页不该停在中段。</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedSection))
            PaneScroll.ScrollToTop();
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
