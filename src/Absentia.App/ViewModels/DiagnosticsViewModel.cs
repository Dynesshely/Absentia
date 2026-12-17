using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using Absentia.App.Localization;
using Absentia.App.Mvvm;
using Absentia.App.Services;
using Absentia.Core;
using Absentia.Core.Diagnostics;
using Absentia.Interop;
using Microsoft.Win32;

namespace Absentia.App.ViewModels;

/// <summary>诊断页里的一行自检结果：状态徽标 + 标题 + 一句人话。</summary>
public sealed class DiagnosticItemViewModel
{
    public DiagnosticItemViewModel(DiagnosticEntry entry)
    {
        Title = entry.Title;
        Detail = entry.Detail;
        Status = entry.Status;
        StatusText = entry.Status switch
        {
            DiagnosticStatus.Ok => Loc.Get("settings.diagnostics.status.ok"),
            DiagnosticStatus.Warn => Loc.Get("settings.diagnostics.status.warn"),
            DiagnosticStatus.Fail => Loc.Get("settings.diagnostics.status.fail"),
            _ => Loc.Get("settings.diagnostics.status.info"),
        };
    }

    public string Title { get; }

    public string Detail { get; }

    public DiagnosticStatus Status { get; }

    public string StatusText { get; }
}

/// <summary>
/// 设置页「诊断」分组：跑一遍只读自检、把结果摊开，并把诊断包（zip）导出给作者。
/// <para>
/// 这一页刻意只做三件事：<b>看</b>（哪一项不对）、<b>讲</b>（把结论复制走）、<b>带</b>（导出脱敏后的包）。
/// 所有检查都只读：不写设置、不重新打开摄像头、不碰 TPM、不导出任何人脸特征。
/// 自检在线程池里跑（<c>sc.exe query</c>、注册表、目录枚举都不该压 UI 线程），结果回 UI 线程再刷新列表。
/// </para>
/// </summary>
public sealed class DiagnosticsViewModel : ObservableObject
{
    private const string SupervisorServiceName = "AbsentiaSupervisor";

    private const string CredentialProviderKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\{8E4B2A1F-3C5D-4E6A-9B7F-1D2C3A4B5E6F}";

    private const string CredentialProviderClsid = "{8E4B2A1F-3C5D-4E6A-9B7F-1D2C3A4B5E6F}";

    private readonly SettingsStore _store;
    private readonly ObservableCollection<DiagnosticItemViewModel> _items = [];
    private readonly ReadOnlyObservableCollection<DiagnosticItemViewModel> _readOnlyItems;

    private IntPtr _windowHandle;
    private string _reportText = string.Empty;
    private string _checkedAtText = string.Empty;
    private string _summaryText = string.Empty;
    private string _statusText = string.Empty;
    private bool _statusIsError;
    private bool _isBusy;
    private bool _refreshRunning;
    private bool _hasReport;

    // 最近一次自检的原始结果：导出诊断包时要在同一份数据上补「本次包含哪些条目」。
    private IReadOnlyList<DiagnosticEntry> _entries = [];
    private IReadOnlyList<KeyValuePair<string, string>> _folders = [];

    public DiagnosticsViewModel(SettingsStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _readOnlyItems = new ReadOnlyObservableCollection<DiagnosticItemViewModel>(_items);

        RefreshCommand = new RelayCommand(Refresh, () => !IsBusy);
        CopyCommand = new RelayCommand(Copy, () => !IsBusy && _hasReport);
        ExportCommand = new RelayCommand(Export, () => !IsBusy);
        OpenLogsDirectoryCommand = new RelayCommand(() => OpenDirectory(LogsDirectory, create: true));
        OpenSystemLogsDirectoryCommand = new RelayCommand(() => OpenDirectory(SystemLogsDirectory, create: false));
        OpenDataDirectoryCommand = new RelayCommand(() => OpenDirectory(DataDirectory, create: true));
        OpenInstallDirectoryCommand = new RelayCommand(() => OpenDirectory(InstallDirectory, create: false));
    }

    public ReadOnlyObservableCollection<DiagnosticItemViewModel> Items => _readOnlyItems;

    public RelayCommand RefreshCommand { get; }

    public RelayCommand CopyCommand { get; }

    public RelayCommand ExportCommand { get; }

    public RelayCommand OpenLogsDirectoryCommand { get; }

    public RelayCommand OpenSystemLogsDirectoryCommand { get; }

    public RelayCommand OpenDataDirectoryCommand { get; }

    public RelayCommand OpenInstallDirectoryCommand { get; }

    /// <summary>与 AppHost 一致的数据目录：<c>%LOCALAPPDATA%\Absentia</c>。</summary>
    public static string DataDirectory => FirstRunService.DataDirectory;

    /// <summary>主程序自己的运行日志目录（<see cref="Log"/> 按天写在这里）。</summary>
    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>CP / Overlay / Supervisor 这些原生进程的日志目录：<c>%ProgramData%\Absentia</c>。</summary>
    public static string SystemLogsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Absentia");

    /// <summary>当前程序所在目录（没有安装时就是构建输出目录）。</summary>
    public static string InstallDirectory => AppContext.BaseDirectory.TrimEnd('\\');

    /// <summary>检查时间（界面上那一行小字）。</summary>
    public string CheckedAtText
    {
        get => _checkedAtText;
        private set => SetProperty(ref _checkedAtText, value);
    }

    /// <summary>
    /// 当前这份诊断报告的纯文本：「复制诊断信息」进剪贴板的、以及写进诊断包 <c>diagnostic.txt</c> 的
    /// 都是它（导出时才会多一段「本次包含哪些条目」的清单）。
    /// </summary>
    public string ReportText => _reportText;

    /// <summary>「N 项正常 · N 项注意 · N 项失败」。</summary>
    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    /// <summary>复制 / 导出 / 打开目录的结果提示（页面内，不占页脚）。</summary>
    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (SetProperty(ref _statusText, value))
                OnPropertyChanged(nameof(HasStatusText));
        }
    }

    public bool HasStatusText => _statusText.Length > 0;

    /// <summary>true = 上面那句是报错（视图用触发器换成危险色）。</summary>
    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    /// <summary>正在跑检查：按钮全禁用，避免连点叠出一堆 <c>sc.exe</c>。</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value))
                return;

            RefreshCommand.RaiseCanExecuteChanged();
            CopyCommand.RaiseCanExecuteChanged();
            ExportCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 设置窗口把自己的 HWND 交进来：<c>GetDpiForWindow</c> 才是这台机器上「真实的缩放比例」，
    /// <c>SystemParameters</c> 给的是 DIP，不是物理像素。没交（离屏渲染 / 窗口还没显示）时退回系统 DPI。
    /// </summary>
    public void SetWindowHandle(IntPtr handle) => _windowHandle = handle;

    /// <summary>异步跑一遍自检（界面用）。已经在跑时直接忽略，连点不会叠任务。</summary>
    public void Refresh() => _ = RefreshAsync();

    /// <summary>异步跑一遍自检：检查在线程池，结果回调用方线程刷新列表。</summary>
    public async Task RefreshAsync()
    {
        if (_refreshRunning)
            return;

        _refreshRunning = true;
        IsBusy = true;
        try
        {
            var probe = await Task.Run(Probe);
            Apply(probe);
        }
        catch (Exception ex)
        {
            Log.Warn("诊断自检失败：" + ex.Message);
            SetStatus(Loc.Get("settings.diagnostics.refreshFailedPrefix") + ex.Message, isError: true);
        }
        finally
        {
            IsBusy = false;
            _refreshRunning = false;
        }
    }

    /// <summary>
    /// 同步跑一遍自检。只给离屏渲染 harness / 单测用：正常界面走 <see cref="RefreshAsync"/>，
    /// 不要在没有消息泵的线程上用异步版本（await 之后的续体永远不会回来）。
    /// </summary>
    public void RefreshBlocking() => Apply(Probe());

    // ---------------- 自检 ----------------

    private DiagnosticsProbe Probe()
    {
        var entries = new List<DiagnosticEntry>
        {
            ProbeVersion(),
            ProbeScreens(),
            ProbeCamera(),
            ProbeTpm(),
            ProbeSupervisorService(),
            ProbeCredentialProvider(),
            ProbeOverlay(),
            ProbeLogs(),
        };

        var folders = new List<KeyValuePair<string, string>>
        {
            new(Loc.Get("settings.diagnostics.folders.logs"), LogsDirectory),
            new(Loc.Get("settings.diagnostics.folders.systemLogs"), SystemLogsDirectory),
            new(Loc.Get("settings.diagnostics.folders.data"), DataDirectory),
            new(Loc.Get("settings.diagnostics.folders.install"), InstallDirectory),
        };

        return new DiagnosticsProbe(entries, folders);
    }

    private static string VersionText =>
        typeof(DiagnosticsViewModel).Assembly.GetName().Version is { } version
            ? "v" + version.ToString(3)
            : "v0.0.0";

    private static DiagnosticEntry ProbeVersion()
    {
        var title = Loc.Get("settings.diagnostics.item.version");
        try
        {
            var architecture = RuntimeInformation.OSArchitecture + " / " + RuntimeInformation.ProcessArchitecture;
            var detail = Loc.Format(
                "settings.diagnostics.version.detailFormat",
                VersionText,
                RuntimeInformation.OSDescription,
                architecture,
                RuntimeInformation.FrameworkDescription);

            return new DiagnosticEntry(title, DiagnosticStatus.Ok, detail);
        }
        catch (Exception ex)
        {
            return new DiagnosticEntry(title, DiagnosticStatus.Warn, ex.Message);
        }
    }

    private DiagnosticEntry ProbeScreens()
    {
        var title = Loc.Get("settings.diagnostics.item.screen");
        try
        {
            var monitors = DisplayService.Enumerate();
            if (monitors.Count == 0)
                return new DiagnosticEntry(title, DiagnosticStatus.Warn, Loc.Get("settings.diagnostics.screen.none"));

            var primary = monitors.FirstOrDefault(m => m.IsPrimary);
            if (!primary.IsPrimary)
                primary = monitors[0];

            var width = primary.Bounds.Right - primary.Bounds.Left;
            var height = primary.Bounds.Bottom - primary.Bounds.Top;
            var percent = DpiPercent();

            // 这里必须是 Win32 枚举出来的**物理像素**：WPF 的 DIP 在 150% 缩放下会少报一半。
            var detail = Loc.Format(
                "settings.diagnostics.screen.detailFormat", width, height, monitors.Count, percent);

            var status = width > 0 && height > 0 ? DiagnosticStatus.Ok : DiagnosticStatus.Warn;
            return new DiagnosticEntry(title, status, detail);
        }
        catch (Exception ex)
        {
            return new DiagnosticEntry(title, DiagnosticStatus.Warn, Loc.Get("settings.diagnostics.screen.failedPrefix") + ex.Message);
        }
    }

    private static DiagnosticEntry ProbeCamera()
    {
        var title = Loc.Get("settings.diagnostics.item.camera");
        var status = DiagnosticStatus.Ok;

        // 只报「有没有模板」，不读特征、不打印任何向量：诊断包要能公开贴出去。
        var templateState = Loc.Get("settings.diagnostics.camera.templateMissing");
        try
        {
            var templateStore = new TemplateStore(DataDirectory);
            if (File.Exists(templateStore.Path))
            {
                if (templateStore.Load() is null)
                {
                    templateState = Loc.Get("settings.diagnostics.camera.templateUnreadable");
                    status = DiagnosticStatus.Warn;
                }
                else
                {
                    templateState = Loc.Get("settings.diagnostics.camera.templateEnrolled");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("诊断：读取人脸模板状态失败：" + ex.Message);
            status = DiagnosticStatus.Warn;
        }

        var capture = AppHost.Current?.Capture;
        if (capture is null)
        {
            return new DiagnosticEntry(
                title,
                status == DiagnosticStatus.Warn ? status : DiagnosticStatus.Info,
                Loc.Format("settings.diagnostics.camera.noHostFormat", templateState));
        }

        var running = capture.IsRunning
            ? Loc.Get("settings.diagnostics.camera.running")
            : Loc.Get("settings.diagnostics.camera.stopped");
        var available = capture.IsAvailable
            ? Loc.Get("settings.diagnostics.camera.available")
            : Loc.Get("settings.diagnostics.camera.unavailable");

        var detail = Loc.Format(
            "settings.diagnostics.camera.detailFormat", running, available, templateState);

        if (!string.IsNullOrWhiteSpace(capture.LastError))
        {
            detail += " · " + capture.LastError;
            status = capture.IsRunning ? DiagnosticStatus.Warn : DiagnosticStatus.Fail;
        }
        else if (!capture.IsRunning)
        {
            // 睡眠 / 暂停期间抓帧线程本来就停着，这不是故障。
            status = capture.IsPowerSuspended ? DiagnosticStatus.Info : DiagnosticStatus.Warn;
        }

        return new DiagnosticEntry(title, status, detail);
    }

    private static DiagnosticEntry ProbeTpm()
    {
        var title = Loc.Get("settings.diagnostics.item.tpm");
        try
        {
            var service = new TpmSealService();
            var status = service.CheckAvailability() switch
            {
                TpmSealAvailability.Available => DiagnosticStatus.Ok,
                // 没提权是设计内状态：封装那一刻才弹 UAC，不是故障。
                TpmSealAvailability.NeedsElevation => DiagnosticStatus.Info,
                _ => DiagnosticStatus.Warn,
            };

            return new DiagnosticEntry(title, status, service.DescribeAvailability());
        }
        catch (Exception ex)
        {
            return new DiagnosticEntry(title, DiagnosticStatus.Warn, ex.Message);
        }
    }

    private static DiagnosticEntry ProbeSupervisorService()
    {
        var title = Loc.Get("settings.diagnostics.item.service");

        var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
        if (!File.Exists(sc))
            return new DiagnosticEntry(title, DiagnosticStatus.Warn, Loc.Get("settings.diagnostics.service.notInstalled"));

        try
        {
            var psi = new ProcessStartInfo(sc)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // sc.exe 按控制台代码页输出；这里只认 ASCII 标记（STATE / RUNNING / 1060），
                // 用 Latin-1 按字节直通，避免中文系统上解码直接抛异常。
                StandardOutputEncoding = Encoding.Latin1,
                StandardErrorEncoding = Encoding.Latin1,
            };
            psi.ArgumentList.Add("query");
            psi.ArgumentList.Add(SupervisorServiceName);

            using var process = Process.Start(psi);
            if (process is null)
                return new DiagnosticEntry(title, DiagnosticStatus.Warn, Loc.Get("settings.diagnostics.service.notInstalled"));

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(3000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 结束失败不阻塞诊断页
                }

                return new DiagnosticEntry(
                    title,
                    DiagnosticStatus.Warn,
                    Loc.Get("settings.diagnostics.service.queryFailedPrefix") + "timeout");
            }

            var output = outputTask.GetAwaiter().GetResult();
            _ = errorTask.GetAwaiter().GetResult();
            var exitCode = process.ExitCode;

            if (exitCode == 1060 || output.Contains("1060", StringComparison.Ordinal))
                return new DiagnosticEntry(title, DiagnosticStatus.Warn, Loc.Get("settings.diagnostics.service.notInstalled"));

            if (output.Contains("RUNNING", StringComparison.Ordinal))
            {
                return new DiagnosticEntry(
                    title,
                    DiagnosticStatus.Ok,
                    Loc.Format("settings.diagnostics.service.detailFormat", Loc.Get("settings.diagnostics.service.running")));
            }

            if (output.Contains("PENDING", StringComparison.Ordinal))
            {
                return new DiagnosticEntry(
                    title,
                    DiagnosticStatus.Info,
                    Loc.Format("settings.diagnostics.service.detailFormat", Loc.Get("settings.diagnostics.service.pending")));
            }

            if (output.Contains("STOPPED", StringComparison.Ordinal))
            {
                return new DiagnosticEntry(
                    title,
                    DiagnosticStatus.Warn,
                    Loc.Format("settings.diagnostics.service.detailFormat", Loc.Get("settings.diagnostics.service.stopped")));
            }

            return new DiagnosticEntry(
                title,
                DiagnosticStatus.Warn,
                Loc.Get("settings.diagnostics.service.queryFailedPrefix") + "exit " + exitCode.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            return new DiagnosticEntry(
                title,
                DiagnosticStatus.Warn,
                Loc.Get("settings.diagnostics.service.queryFailedPrefix") + ex.Message);
        }
    }

    private static DiagnosticEntry ProbeCredentialProvider()
    {
        var title = Loc.Get("settings.diagnostics.item.credentialProvider");
        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = localMachine.OpenSubKey(CredentialProviderKey);
            if (key is null)
                return new DiagnosticEntry(title, DiagnosticStatus.Warn, Loc.Get("settings.diagnostics.credentialProvider.missing"));

            using var inproc = localMachine.OpenSubKey(
                @"SOFTWARE\Classes\CLSID\" + CredentialProviderClsid + @"\InprocServer32");
            var dll = inproc?.GetValue(null) as string;

            var status = DiagnosticStatus.Ok;
            var detail = string.IsNullOrWhiteSpace(dll)
                ? Loc.Get("settings.diagnostics.credentialProvider.present")
                : Loc.Format("settings.diagnostics.credentialProvider.presentFormat", dll);

            if (!string.IsNullOrWhiteSpace(dll) && !File.Exists(dll))
            {
                // 注册表指着一个不存在的 DLL：登录界面会悄悄少一块，用户只会觉得「Absentia 不见了」。
                status = DiagnosticStatus.Warn;
                detail += Loc.Get("settings.diagnostics.credentialProvider.dllMissingSuffix");
            }

            return new DiagnosticEntry(title, status, detail);
        }
        catch (Exception ex)
        {
            // 注册表读不到（权限 / 策略）只算「查不了」，不算「没注册」。
            return new DiagnosticEntry(
                title,
                DiagnosticStatus.Warn,
                Loc.Get("settings.diagnostics.credentialProvider.deniedPrefix") + ex.Message);
        }
    }

    private static DiagnosticEntry ProbeOverlay()
    {
        var title = Loc.Get("settings.diagnostics.item.overlay");
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "cp", "Overlay.exe"),
            Path.Combine(InstallationRoot, "cp", "Overlay.exe"),
            Path.Combine(AppContext.BaseDirectory, "Overlay.exe"),
        };

        try
        {
            // 从源码目录直接跑时，Overlay 在 artifacts\cp-test 下（与 TpmSealService 同一套回退思路）。
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 6 && directory is not null; i++)
            {
                candidates.Add(Path.Combine(directory.FullName, "artifacts", "cp-test", "Overlay.exe"));
                directory = directory.Parent;
            }
        }
        catch
        {
            // 路径枚举失败就只用前三个候选
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                    return new DiagnosticEntry(title, DiagnosticStatus.Ok, Loc.Format("settings.diagnostics.overlay.foundFormat", candidate));
            }
            catch
            {
                // 单个候选无效不影响后续
            }
        }

        return new DiagnosticEntry(
            title,
            DiagnosticStatus.Warn,
            Loc.Format("settings.diagnostics.overlay.missingFormat", string.Join("；", candidates.Take(3))));
    }

    private static DiagnosticEntry ProbeLogs()
    {
        var title = Loc.Get("settings.diagnostics.item.logs");
        try
        {
            var files = Directory.Exists(LogsDirectory)
                ? new DirectoryInfo(LogsDirectory).GetFiles("*.log")
                : [];

            if (files.Length == 0)
                return new DiagnosticEntry(title, DiagnosticStatus.Warn, Loc.Format("settings.diagnostics.logs.missingFormat", LogsDirectory));

            var newest = files.OrderByDescending(f => f.LastWriteTimeUtc).First();
            var detail = Loc.Format(
                "settings.diagnostics.logs.detailFormat",
                files.Length,
                newest.Name,
                FormatSize(newest.Length),
                newest.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));

            var systemLogs = SystemLogFileCount();
            if (systemLogs > 0)
                detail += Loc.Format("settings.diagnostics.logs.systemSuffixFormat", systemLogs);

            return new DiagnosticEntry(title, DiagnosticStatus.Ok, detail);
        }
        catch (Exception ex)
        {
            return new DiagnosticEntry(title, DiagnosticStatus.Warn, Loc.Get("settings.diagnostics.logs.failedPrefix") + ex.Message);
        }
    }

    private static int SystemLogFileCount()
    {
        try
        {
            return Directory.Exists(SystemLogsDirectory)
                ? new DirectoryInfo(SystemLogsDirectory).GetFiles("*.log").Length
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string FormatSize(long bytes)
        => bytes < 1024
            ? bytes.ToString(CultureInfo.InvariantCulture) + " B"
            : (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";

    private static string InstallationRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Absentia");

    // ---------------- 应用结果 ----------------

    private void Apply(DiagnosticsProbe probe)
    {
        _entries = probe.Entries;
        _folders = probe.Folders;

        _items.Clear();
        foreach (var entry in probe.Entries)
            _items.Add(new DiagnosticItemViewModel(entry));

        var ok = probe.Entries.Count(e => e.Status == DiagnosticStatus.Ok);
        var warn = probe.Entries.Count(e => e.Status == DiagnosticStatus.Warn);
        var fail = probe.Entries.Count(e => e.Status == DiagnosticStatus.Fail);

        SummaryText = Loc.Format("settings.diagnostics.summaryFormat", ok, warn, fail);
        CheckedAtText = Loc.Format(
            "settings.diagnostics.checkedAtFormat",
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

        _reportText = BuildReport(bundleEntries: null);
        _hasReport = true;
        CopyCommand.RaiseCanExecuteChanged();

        SetStatus(string.Empty, isError: false);
    }

    private string BuildReport(IReadOnlyList<string>? bundleEntries)
    {
        var header = new DiagnosticReportHeader(
            "Absentia",
            VersionText,
            RuntimeInformation.OSDescription,
            RuntimeInformation.FrameworkDescription,
            Loc.CultureName);

        return DiagnosticReport.Build(header, DateTimeOffset.Now, _entries, _folders, bundleEntries);
    }

    /// <summary>DPI 缩放百分比：优先用窗口句柄问 Win32，拿不到才退回系统 DPI。</summary>
    private int DpiPercent()
    {
        try
        {
            if (_windowHandle != IntPtr.Zero)
            {
                var dpi = GetDpiForWindow(_windowHandle);
                if (dpi > 0)
                    return (int)Math.Round(dpi * 100.0 / 96.0);
            }
        }
        catch
        {
            // 句柄失效就走系统 DPI
        }

        try
        {
            var systemDpi = GetDpiForSystem();
            if (systemDpi > 0)
                return (int)Math.Round(systemDpi * 100.0 / 96.0);
        }
        catch
        {
            // 老系统没有这个导出，按 100% 处理
        }

        return 100;
    }

    // ---------------- 复制 / 导出 / 打开目录 ----------------

    private void Copy()
    {
        if (_reportText.Length == 0)
        {
            SetStatus(Loc.Get("settings.diagnostics.copyFailedPrefix") + "report is empty", isError: true);
            return;
        }

        // 剪贴板可能被别的程序短暂占着（打开剪贴板历史 / 密码管理器时很常见），重试几次再放弃。
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(_reportText);
                SetStatus(Loc.Get("settings.diagnostics.copied"), isError: false);
                return;
            }
            catch (Exception ex)
            {
                if (attempt == 2)
                {
                    Log.Warn("复制诊断信息失败：" + ex.Message);
                    SetStatus(Loc.Get("settings.diagnostics.copyFailedPrefix") + ex.Message, isError: true);
                    return;
                }

                Thread.Sleep(80);
            }
        }
    }

    private void Export() => _ = ExportAsync();

    private async Task ExportAsync()
    {
        if (_reportText.Length == 0)
            return;

        var dialog = new SaveFileDialog
        {
            Title = Loc.Get("settings.diagnostics.exportDialogTitle"),
            FileName = DiagnosticPackWriter.SuggestFileName(DateTimeOffset.Now),
            DefaultExt = ".zip",
            Filter = Loc.Get("settings.diagnostics.zipFilter") + " (*.zip)|*.zip",
            OverwritePrompt = true,
        };

        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop))
                dialog.InitialDirectory = desktop;
        }
        catch
        {
            // 拿不到桌面就用对话框自己的默认目录
        }

        if (dialog.ShowDialog() != true)
            return;

        var path = dialog.FileName;
        IsBusy = true;
        try
        {
            var logs = CollectLogs();
            var bundleEntries = new List<string>
            {
                DiagnosticReport.ReportFileName,
                DiagnosticReport.SettingsFileName,
            };
            bundleEntries.AddRange(logs.Select(log => log.EntryName));

            var report = BuildReport(bundleEntries);
            var settingsPath = _store.Path;

            var result = await Task.Run(() =>
            {
                var settingsJson = DiagnosticRedactor.RedactSettingsJson(TryReadText(settingsPath));
                return DiagnosticPackWriter.Write(path, report, settingsJson, logs);
            });

            Log.Info($"诊断包已导出：{path}（{result.Entries.Count} 个条目，跳过 {result.Skipped.Count} 个）");
            SetStatus(Loc.Format("settings.diagnostics.exportedFormat", path), isError: false);
        }
        catch (Exception ex)
        {
            Log.Warn("导出诊断包失败：" + ex.Message);
            SetStatus(Loc.Get("settings.diagnostics.exportFailedPrefix") + ex.Message, isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>要进包的日志：自己最近 3 天的运行日志 + ProgramData 下 CP/Overlay/Supervisor 的日志。</summary>
    private static IReadOnlyList<DiagnosticPackLog> CollectLogs()
    {
        var logs = new List<DiagnosticPackLog>();

        try
        {
            if (Directory.Exists(LogsDirectory))
            {
                var newest = new DirectoryInfo(LogsDirectory)
                    .GetFiles("*.log")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(3);

                foreach (var file in newest)
                    logs.Add(new DiagnosticPackLog("logs/" + file.Name, file.FullName));
            }
        }
        catch (Exception ex)
        {
            Log.Warn("诊断包：枚举运行日志失败：" + ex.Message);
        }

        foreach (var name in new[] { "cp.log", "overlay.log", "supervisor.log", "tpm.log" })
        {
            try
            {
                var path = Path.Combine(SystemLogsDirectory, name);
                if (File.Exists(path))
                    logs.Add(new DiagnosticPackLog("system-logs/" + name, path));
            }
            catch
            {
                // 单个系统日志读不了不影响其它条目
            }
        }

        return logs;
    }

    private static string? TryReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex)
        {
            Log.Warn("诊断包：读取 settings.json 失败：" + ex.Message);
            return null;
        }
    }

    private void OpenDirectory(string path, bool create)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                if (!create)
                {
                    SetStatus(Loc.Get("settings.diagnostics.folders.missing") + ": " + path, isError: true);
                    return;
                }

                Directory.CreateDirectory(path);
            }

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            SetStatus(string.Empty, isError: false);
        }
        catch (Exception ex)
        {
            SetStatus(Loc.Get("settings.diagnostics.openFailedPrefix") + ex.Message, isError: true);
        }
    }

    private void SetStatus(string text, bool isError)
    {
        StatusText = text;
        StatusIsError = isError;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private sealed record DiagnosticsProbe(
        IReadOnlyList<DiagnosticEntry> Entries,
        IReadOnlyList<KeyValuePair<string, string>> Folders);
}
