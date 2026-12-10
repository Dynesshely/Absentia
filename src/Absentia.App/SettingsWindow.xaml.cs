using System.Windows;
using Absentia.App.Chrome;
using Absentia.App.ViewModels;

namespace Absentia.App;

/// <summary>设置窗口：只有 DataContext 装配与关闭生命周期，业务都在 <see cref="SettingsViewModel"/>。</summary>
public partial class SettingsWindow : ChromeWindow
{
    public SettingsWindow(SettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) => Close();
    }
}
