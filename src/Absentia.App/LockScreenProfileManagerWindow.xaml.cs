using System.Windows;
using System.Windows.Input;
using Absentia.App.Chrome;
using Absentia.App.Localization;
using Absentia.App.ViewModels;

namespace Absentia.App;

/// <summary>编辑器里的「管理锁屏配置」小对话框：切换 / 重命名 / 新建副本 / 删除。</summary>
public partial class LockScreenProfileManagerWindow : ChromeWindow
{
    private readonly SettingsViewModel _viewModel;

    public LockScreenProfileManagerWindow(SettingsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.TryRenameSelectedLockScreenProfile(NameBox.Text, out var error))
        {
            FeedbackText.Text = Loc.Format("editor.profiles.renameSuccess", _viewModel.SelectedLockScreenProfile?.Name ?? string.Empty);
            FeedbackText.Foreground = (System.Windows.Media.Brush)FindResource("Accent");
        }
        else
        {
            FeedbackText.Text = error;
            FeedbackText.Foreground = (System.Windows.Media.Brush)FindResource("Danger");
        }
    }

    private void NameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        Rename_Click(sender, e);
    }

    private void ProfilesList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (FeedbackText is not null)
            FeedbackText.Text = string.Empty;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
