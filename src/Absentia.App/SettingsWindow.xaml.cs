using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Absentia.App.Chrome;
using Absentia.App.Services;
using Absentia.App.ViewModels;
using Absentia.Core;
using Absentia.Interop;

namespace Absentia.App;

/// <summary>
/// 设置窗口：只有 DataContext 装配、宿主状态轮询的生命周期、锁屏布局编辑器窗口的开合与关闭生命周期，
/// 业务都在 <see cref="SettingsViewModel"/>。
/// </summary>
public partial class SettingsWindow : ChromeWindow
{
    private readonly SettingsViewModel _viewModel;
    private readonly UiStateStore _uiStateStore;
    private LockScreenEditorWindow? _editorWindow;
    private bool _liveStatusStarted;

    public SettingsWindow(SettingsViewModel viewModel, UiStateStore? uiStateStore = null)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _uiStateStore = uiStateStore ?? new UiStateStore(FirstRunService.DataDirectory);
        DataContext = viewModel;

        RestoreUiState();

        viewModel.CloseRequested += (_, _) => Close();
        viewModel.OpenLockScreenEditorRequested += (_, _) => OpenLockScreenEditor();

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    // ---------------- 窗口位置 / 尺寸 / 最后分组 的恢复与保存 ----------------

    /// <summary>
    /// 构造期（Show 之前）恢复：此时 ActualWidth 还是 0，所以只用保存的 px 值或 XAML 的默认宽高，
    /// 并按当前显示器工作区夹一遍；首次没有记录时保持 XAML 的 CenterScreen。
    /// </summary>
    private void RestoreUiState()
    {
        var state = _uiStateStore.Load();

        if (state.Left is not null || state.Top is not null
            || state.Width is not null || state.Height is not null)
        {
            var geometry = WindowPlacement.Resolve(
                state.Left, state.Top, state.Width, state.Height,
                Width, Height, MinWidth, MinHeight, ReadWorkAreas());

            WindowStartupLocation = WindowStartupLocation.Manual;
            Width = geometry.Width;
            Height = geometry.Height;
            Left = geometry.Left;
            Top = geometry.Top;
        }

        if (!string.IsNullOrWhiteSpace(state.Section)
            && Enum.TryParse<SettingsSection>(state.Section, ignoreCase: true, out var section)
            && Enum.IsDefined(section))
        {
            _viewModel.SelectedSection = section;
        }
    }

    private void SaveUiState()
    {
        try
        {
            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top,
                    ActualWidth > 0 ? ActualWidth : Width,
                    ActualHeight > 0 ? ActualHeight : Height)
                : RestoreBounds;

            if (bounds.IsEmpty || !double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Top)
                || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height)
                || bounds.Width <= 0 || bounds.Height <= 0)
                return;

            _uiStateStore.Save(new UiState
            {
                Left = bounds.Left,
                Top = bounds.Top,
                Width = bounds.Width,
                Height = bounds.Height,
                Section = _viewModel.SelectedSection.ToString(),
            });
        }
        catch (Exception ex)
        {
            // 窗口记忆写失败不影响关窗；下次最多损失一次位置记忆。
            Log.Warn("保存设置窗口界面记忆失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 取当前所有显示器的工作区（rcWork，已排除任务栏）。app.manifest 是 PerMonitorV2，
    /// Win32 拿到的是物理像素；WPF Window 的 Left/Top 用 96 DPI 设备无关单位，
    /// 所以按系统 DPI 换算（主屏 DPI 基准）。混合 DPI 多屏下只为让窗口落进正确显示器，
    /// 用户误拖了仍可手动移回。
    /// </summary>
    private static IReadOnlyList<WorkArea> ReadWorkAreas()
    {
        var areas = new List<WorkArea>();
        try
        {
            var dpi = GetDpiForSystem();
            var scale = dpi > 0 ? 96.0 / dpi : 1.0;

            NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (NativeMethods.GetMonitorInfo(monitor, ref info))
                {
                    var work = info.rcWork;
                    areas.Add(new WorkArea(
                        work.Left * scale, work.Top * scale,
                        (work.Right - work.Left) * scale,
                        (work.Bottom - work.Top) * scale));
                }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log.Warn("枚举显示器工作区失败，本次不做位置恢复约束：" + ex.Message);
        }

        return areas;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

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
        // 诊断页问「现在是几倍缩放」时要的是这个窗口所在屏的真实 DPI（GetDpiForWindow），
        // 不是 WPF 的 DIP：窗口已经 Show 过，这里句柄一定有效。
        _viewModel.Diagnostics.SetWindowHandle(new WindowInteropHelper(this).Handle);
        _viewModel.StartLiveStatus();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        SaveUiState();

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
        if (e.PropertyName != nameof(SettingsViewModel.SelectedSection))
            return;

        // 概览只有下半区（OverviewScroll）滚动，其它六页仍是整页滚动（PaneScroll）。
        // 两个都归零，切到哪一页都从顶部开始。
        PaneScroll.ScrollToTop();
        OverviewScroll.ScrollToTop();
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

        // 设置窗口是单例，可能开了很久；这期间用户改了显示分辨率的话，先把画布按新主屏等比缩放。
        _viewModel.LockScreenEditor.SyncCanvasToCurrentDisplay();

        var window = new LockScreenEditorWindow(_viewModel.LockScreenEditor) { Owner = this };
        window.Closed += (_, _) => _editorWindow = null;
        _editorWindow = window;
        window.Show();
    }
}
