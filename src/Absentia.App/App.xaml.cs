using System.Windows;

namespace Absentia.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 骨架阶段：先只拉起设置窗口，验证 WindowShell 集成可编译可运行。
        // M0 起由 TrayHost 接管生命周期，ShutdownMode 保持 OnExplicitShutdown。
        new SettingsWindow().Show();
    }
}
