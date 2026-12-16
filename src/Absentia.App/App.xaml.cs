using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Absentia.App.Localization;
using Absentia.App.Services;
using Absentia.Core;
using Absentia.Interop;

namespace Absentia.App;

public partial class App : Application
{
    private Mutex? _mutex;
    private bool _ownsMutex;
    private AppHost? _host;

    // Dispatcher 未处理异常的 5 分钟窗口计数：前 2 次撤销保护后吞掉，第 3 次放行退出并进入安全态。
    private int _uiFaults;
    private DateTime _uiFaultWindowUtc;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 越早注册越好：首次运行引导阶段（AppHost 还没起来）的异常也要记日志、撤销保护。
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        SessionEnding += OnSessionEnding;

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

        // G5：只保护物理控制台会话。RDP / 非活动会话里再起一个实例会抢同一路摄像头、
        // 往同一个 supervisor 管道写状态，还会用别人的脸判「非主人」去锁别的会话。
        if (!IsConsoleSession())
        {
            Shutdown();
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

        // 界面语言：默认跟随 Windows 当前 UI 语言，settings.json 的 uiLanguage 可显式覆盖。
        // 必须在创建任何窗口（包括首次运行引导）之前初始化；失败时退回系统语言。
        // 这里只读 uiLanguage 一个字段：完整 Load() 会构造带语言默认值的布局，不能抢在 Loc 之前。
        var uiLanguage = string.Empty;
        try
        {
            var settingsPath = new SettingsStore(FirstRunService.DataDirectory).Path;
            if (File.Exists(settingsPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(settingsPath));
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("uiLanguage", out var language)
                    && language.ValueKind == JsonValueKind.String)
                    uiLanguage = language.GetString() ?? string.Empty;
            }
        }
        catch
        {
            uiLanguage = string.Empty;
        }
        Loc.Initialize(uiLanguage);

        // 首次运行判定：%LOCALAPPDATA%\Absentia\.configured 不存在 → 先给图形化引导
        var firstRun = new FirstRunService();
        if (firstRun.IsConfigured)
        {
            StartHost();
            return;
        }

        ShowFirstRunWizard(firstRun);
    }

    /// <summary>
    /// 当前进程是否运行在「活动控制台会话」里。WTSGetActiveConsoleSessionId 返回 0xFFFFFFFF 表示
    /// 当前没有控制台会话（例如无用户在本机登录）；这两种情况都不该启动保护。
    /// </summary>
    private static bool IsConsoleSession()
    {
        var consoleSessionId = NativeMethods.WTSGetActiveConsoleSessionId();
        var hasCurrent = NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out var currentSessionId);
        if (hasCurrent && consoleSessionId != uint.MaxValue && currentSessionId == consoleSessionId)
            return true;

        try
        {
            Log.Init(Path.Combine(FirstRunService.DataDirectory, "logs"));
            Log.Warn($"当前不是物理控制台会话（当前 {currentSessionId}，活动控制台 {(consoleSessionId == uint.MaxValue ? "无" : consoleSessionId.ToString())}），"
                + "不启动保护并直接退出，避免 RDP / 其它会话抢占摄像头");
        }
        catch
        {
        }
        return false;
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
        try
        {
            _host.Start();
        }
        catch (Exception ex)
        {
            // 启动期异常也走安全态，下一次启动只记录状态、不启用保护，而不是每次启动都崩。
            Log.Error("AppHost 启动失败：" + ex);
            try { _host.EmergencyRelease("启动失败：" + ex.GetType().Name); } catch { }
            Shutdown();
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("[FATAL-UI] Dispatcher 未处理异常：" + e.Exception);
        try { _host?.EmergencyRelease("DispatcherUnhandledException"); }
        catch (Exception ex) { Log.Error("EmergencyRelease 失败：" + ex); }

        var now = DateTime.UtcNow;
        if ((now - _uiFaultWindowUtc).TotalMinutes > 5)
        {
            _uiFaultWindowUtc = now;
            _uiFaults = 0;
        }

        _uiFaults++;
        if (_uiFaults <= 2)
        {
            // 保护已撤掉；e.Handled = true 不是「继续带病运行保护」，只是留一个恢复入口。
            e.Handled = true;
            return;
        }

        // 5 分钟内第 3 次：放行退出，下次启动因安全态降级为只记录。
        Log.Error("[FATAL-UI] 5 分钟内第 3 次未处理异常，放行退出并进入安全态");
        try { _host?.EnterSafeState("ui-exception-loop"); } catch { }
        e.Handled = false;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        // .NET Core 拦不住未处理异常导致进程终止；这里只做同步日志 + 尽力撤销，绝不碰 Dispatcher。
        Log.Error("[FATAL] AppDomain 未处理异常（进程将终止，IsTerminating=" + e.IsTerminating + "）：" + e.ExceptionObject);
        try { AppHost.Current?.EmergencyRelease("AppDomain.UnhandledException"); } catch { }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log.Error("[TASK] 未观测任务异常：" + e.Exception);
        e.SetObserved();
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        try
        {
            _host?.ReleaseForSessionEnd("SessionEnding:" + e.ReasonSessionEnding);
        }
        catch (Exception ex)
        {
            Log.Error("SessionEnding 清理失败：" + ex.Message);
        }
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
