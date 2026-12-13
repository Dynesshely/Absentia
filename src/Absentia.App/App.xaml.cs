using System.Threading;
using System.Windows;
using Absentia.App.Services;
using Absentia.Core;

namespace Absentia.App;

public partial class App : Application
{
    private Mutex? _mutex;
    private bool _ownsMutex;
    private AppHost? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 离屏自检：Absentia.exe --probe-preview <秒> [fps] [out.txt]
        // 走的是与生产完全相同的「常驻抓帧 → 附着 → 共享帧 → UI 投递」路径，只是不开窗口。
        // 放在单实例检查之前：主程序正在跑的时候也要能测（两路 DSHOW 本来就允许并存）。
        if (PreviewProbe.WantsProbe(e.Args))
        {
            var exitCode = PreviewProbe.Run(e.Args);
            Shutdown(exitCode);
            return;
        }

        _mutex = new Mutex(true, @"Local\Absentia.SingleInstance", out var created);
        // 只有创建者才持有这个 mutex；已存在的实例不能 ReleaseMutex（会抛 ApplicationException）。
        _ownsMutex = created;
        if (!created)
        {
            // 已经有实例在跑：直接退出，不弹任何对话框。
            // 安装器会在装完后自动启动一次，弹框会让第二个进程挂在这里等用户点确定，
            // 结果就是任务栏两个图标、摄像头被抢两次。
            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 首次运行判定：%LOCALAPPDATA%\Absentia\.configured 不存在 → 先给图形化引导
        var firstRun = new FirstRunService();
        if (firstRun.IsConfigured)
        {
            StartHost();
            return;
        }

        ShowFirstRunWizard(firstRun);
    }

    private void ShowFirstRunWizard(IFirstRunService firstRun)
    {
        try
        {
            var dataDir = FirstRunService.DataDirectory;
            var settingsStore = new SettingsStore(dataDir);
            var wizard = SetupWizard.Create(
                settingsStore.Load(),
                new TemplateStore(dataDir),
                firstRun,
                onCompleted: null);

            // 无论用户是点「启动 Absentia」还是直接关掉窗口，保护都要起来；
            // 只有点了启动才会写 .configured，所以没走完的引导下次还会出现。
            wizard.Closed += (_, _) => StartHost();
            wizard.Show();
            wizard.Activate();
        }
        catch (Exception ex)
        {
            Log.Error("首次运行引导创建失败：" + ex);
            StartHost();
        }
    }

    private void StartHost()
    {
        if (_host is not null)
            return;

        _host = new AppHost();
        _host.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _host?.Dispose();
        if (_ownsMutex)
            _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
