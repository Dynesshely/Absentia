using System.Windows;
using System.Windows.Input;
using Absentia.App.Chrome;
using Absentia.App.Localization;
using Absentia.App.ViewModels;
using Absentia.Core;

namespace Absentia.App;

/// <summary>
/// 「选择 Wallpaper Engine 视频壁纸」对话框。
/// <para>
/// 业务（扫描、过滤、选中态）全在 <see cref="WallpaperEngineVideoPickerViewModel"/>；
/// 这里只有三件事：模态打开、确认时把 <see cref="Window.DialogResult"/> 置 true、
/// 把 Esc / 双击 / 取消翻译成关闭。选中结果从 <see cref="SelectedVideo"/> 取。
/// </para>
/// </summary>
public partial class WallpaperEngineVideoPickerWindow : ChromeWindow
{
    private readonly WallpaperEngineVideoPickerViewModel _viewModel;

    public WallpaperEngineVideoPickerWindow(WallpaperEngineVideoPickerViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;

        // 扫描放到 Loaded 之后：窗口先画出来，再在后台线程读 500 个目录
        Loaded += async (_, _) => await _viewModel.LoadAsync();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    /// <summary>用户确认选中的视频；取消 / 直接关窗时为 null。</summary>
    public WallpaperEngineVideo? SelectedVideo => _viewModel.SelectedVideo;

    /// <summary>模态打开选择器：确认返回选中的视频，取消返回 null。</summary>
    /// <param name="currentVideoPath">背景当前用着的视频路径，用来预选并打「当前」标记。</param>
    public static WallpaperEngineVideo? Pick(string? currentVideoPath) =>
        Pick(owner: null, currentVideoPath);

    /// <inheritdoc cref="Pick(string?)"/>
    public static WallpaperEngineVideo? Pick(Window? owner, string? currentVideoPath)
    {
        var viewModel = new WallpaperEngineVideoPickerViewModel(currentVideoPath);
        var window = new WallpaperEngineVideoPickerWindow(viewModel)
        {
            Owner = ResolveOwner(owner),
        };

        return window.ShowDialog() == true ? window.SelectedVideo : null;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        DialogResult = false;
    }

    private void UseSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.HasSelection)
            return;

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>
    /// 「从 .mpkg 导入…」：选文件 → 交给 ViewModel 在后台解包（进度 / 失败原因都显示在对话框顶部）。
    /// 文件对话框放 code-behind，ViewModel 只负责「给一个路径 → 解包 → 加进列表并选中」，
    /// 这样导入逻辑以后要单测 / 复用都不必拉起 WPF 对话框。
    /// </summary>
    private async void ImportMpkg_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.Get("wePicker.dialog.title"),
            Filter = Loc.Get("wePicker.dialog.filter"),
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog(this) != true)
            return;

        await _viewModel.ImportAsync(dialog.FileName);
    }

    private void ItemsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_viewModel.HasSelection)
            return;

        e.Handled = true;
        DialogResult = true;
    }

    /// <summary>
    /// 对话框的 Owner：优先用调用方给的窗口；否则取当前激活的窗口（编辑器是全屏无边框窗口，
    /// 不设 Owner 的话对话框会跑到它后面）。
    /// </summary>
    private static Window? ResolveOwner(Window? owner)
    {
        if (owner is { IsVisible: true })
            return owner;

        var windows = Application.Current?.Windows;
        if (windows is null)
            return null;

        return windows.OfType<Window>().FirstOrDefault(window => window.IsVisible && window.IsActive)
            ?? windows.OfType<Window>().FirstOrDefault(window => window.IsVisible);
    }
}
