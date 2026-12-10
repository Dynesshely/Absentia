using System.Windows;
using Absentia.App.Chrome;
using Absentia.App.Services;
using Absentia.App.ViewModels;
using Absentia.Core;

namespace Absentia.App;

/// <summary>
/// 首次运行引导窗口：多步（欢迎 / 账户密码 / 摄像头 / 完成），状态全在 <see cref="SetupViewModel"/>。
/// 这里只做 DataContext 装配、关闭与 Dispose 生命周期。
/// </summary>
public partial class SetupWizard : ChromeWindow
{
    public SetupWizard(SetupViewModel viewModel)
    {
        InitializeComponent();

        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) => Close();
        Closed += (_, _) => viewModel.Dispose();
    }

    /// <summary>构造引导窗口。<paramref name="onCompleted"/> 只应在首次运行场景传（完成后启动 AppHost）。</summary>
    public static SetupWizard Create(
        Settings settings,
        TemplateStore templateStore,
        IFirstRunService firstRun,
        Action? onCompleted)
    {
        var viewModel = new SetupViewModel(settings, templateStore, firstRun);
        var window = new SetupWizard(viewModel);

        if (onCompleted is not null)
            viewModel.Completed += (_, _) => onCompleted();

        return window;
    }

    private void OnPasswordChanged(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is ViewModels.SetupViewModel vm && sender is System.Windows.Controls.PasswordBox box)
            vm.Password = box.Password;
    }
}
