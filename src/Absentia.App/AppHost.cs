using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Absentia.App.Localization;
using Absentia.App.Services;
using Absentia.App.ViewModels;
using Absentia.Core;
using Absentia.Interop;
using Microsoft.Win32;

namespace Absentia.App;

/// <summary>
/// 把配置、抓帧、状态机、遮罩、输入拦截、托盘串起来的宿主。
/// 检测 / 状态机 / 计时逻辑保持原样；所有界面动作都经 <see cref="IAppUi"/> 出去。
/// </summary>
public sealed class AppHost : IDisposable, ISettingsApplier, ILockScreenPreviewHost
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly InputBlocker _blocker = new();

    /// <summary>锁屏前记录键盘布局 / 输入法状态，解锁后恢复。</summary>
    private readonly InputMethodKeeper _imeKeeper = new(FirstRunService.DataDirectory);
    private CancellationTokenSource? _imeRestoreCts;

    private IAppUi _ui = null!;
    private Settings _settings = new();
    private SettingsStore _settingsStore = null!;
    private TemplateStore _templateStore = null!;
    private PresenceStateMachine _state = null!;
    private double _lastSimilarity;
    private System.Threading.Timer? _reportTimer;
    private int _exiting;
    private CaptureInference? _capture;
    private TrayHost? _tray;
    private DispatcherTimer? _heartbeatTimer;
    private DispatcherTimer? _upgradeTimer;
    private DispatcherTimer? _overlaySwitchTimer;
    private System.Threading.Timer? _watchdog;

    /// <summary>锁屏期间把 WE 实时画面推给 SupervisorSvc，最终由 Winlogon overlay 显示。</summary>
    private WinlogonWeFramePump? _weFramePump;
    private DateTime _heartbeatUtc = DateTime.UtcNow;
    private bool _disposed;

    // ---- 电源 / 安全态 / 看门狗 ----
    private PowerNotificationMonitor? _powerMonitor;
    private SafeStateStore? _safeState;
    private bool _safeStateActive;
    private volatile bool _powerSuspended;
    private bool _upgradeTimerWasRunning;
    private bool _overlaySwitchTimerWasRunning;
    private DateTime _lastObservationUtc;
    private DateTime _lastPowerResumeUtc = DateTime.MinValue;
    private int _watchdogTripped;
    private DateTime _lastWatchdogTickUtc = DateTime.UtcNow;
    private int _emergency;
    private volatile bool _previewActive;

    /// <summary>任何形式的保护关闭：用户的 SafeMode、熔断安全态、或已执行过紧急撤销。</summary>
    private bool ProtectionDisabled =>
        _settings.SafeMode || _safeStateActive || Volatile.Read(ref _emergency) != 0;

    public static AppHost? Current { get; private set; }
    public Settings Settings => _settings;
    public PresenceState State => _state.State;

    /// <summary>
    /// 常驻抓帧器。录入 / 首次运行引导的预览靠它共享帧（<see cref="CaptureInference.AttachPreview"/>），
    /// 不再自己打开第二路摄像头。主程序没在抓帧时它是 null 或已停止，预览会退回自开摄像头。
    /// </summary>
    public CaptureInference? Capture => _capture;

    public void Start()
    {
        Current = this;

        var dataDir = FirstRunService.DataDirectory;
        Log.Init(Path.Combine(dataDir, "logs"));
        Log.Info("Absentia 启动");

        _settingsStore = new SettingsStore(dataDir);
        _templateStore = new TemplateStore(dataDir);
        // 直接构造 AppHost（例如测试 / 未来别的宿主）时先让系统语言兜底，再按设置覆盖。
        Loc.Initialize();
        _settings = _settingsStore.Load();
        // 读设置之后才清理：Log.Init 先于 Load 是为了让配置损坏的错误也能写进日志，
        // 不能在读到 KeepDays 之前就拿默认天数删文件。只在启动这一处按保留天数清理。
        Log.ApplyRetention(_settings.Logging.KeepDays);
        Loc.Initialize(_settings.UiLanguage);

        // 设计稿画布必须跟真实主屏的物理像素尺寸一致（旧版把 3413×1440——150% DPI 的 DIP——写死了）。
        // 同步时组件坐标按比例缩放，观感不变；结果落盘，下次就不用再按旧基准换算。
        if (LockScreenCanvas.SyncToPrimaryScreen(_settings.LockScreen))
            _settingsStore.Save(_settings);

        _safeState = new SafeStateStore(dataDir);
        var safety = _safeState.Load();
        if (safety.SafeUntilUtc is { } safeUntil && safeUntil > DateTime.UtcNow)
        {
            _safeStateActive = true;
            Log.Warn($"安全态生效中（至 {safeUntil:yyyy-MM-dd HH:mm:ss}，原因：{safety.Reason}，连续失败 {safety.ConsecutiveFailures} 次），"
                + "本次只记录状态，不启用遮罩 / 输入拦截 / 系统锁屏");
        }

        _ui = new AppUiService(_settings, _settingsStore, _templateStore, this);

        _state = new PresenceStateMachine(_settings);
        _state.StateChanged += OnStateChanged;
        _state.FaceFailLimitReached += OnFaceFailLimitReached;
        _state.Start(DateTime.UtcNow);
        _blocker.EscapeTriggered += OnBlockerEscapeTriggered;

        StartTray();

        // 托盘已经出现之后再预热 libvlc：它要加载 106MB 插件（本机实测冷启动 7.6~8.9 秒），
        // 放到这里，用户第一次打开编辑器 / 触发遮罩时它早就是热的了。全程后台，不阻塞启动。
        StartVideoWarmUp();

        StartCapture();
        StartWatchdog();

        // supervisor 可能先于 Absentia 启动，补报一次当前状态
        SupervisorClient.Report(_state.State, 0);

        // 心跳：状态没变化时也每秒刷新。Supervisor 5s 收不到 ABS 就认为主程序退出，
        // 会立即收掉锁屏 overlay 并让 CP 撤下凭据；30s 的旧周期不足以做这个判断。
        _reportTimer = new System.Threading.Timer(_ =>
        {
            if (Volatile.Read(ref _exiting) != 0)
                return;
            SupervisorClient.Report(SupervisorStateForHeartbeat(), _lastSimilarity);
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        SubscribeSessionEvents();
        SubscribePowerNotifications();

        if (ProtectionDisabled)
            _ui.ShowToast(Loc.Get("toast.safeMode.title"), Loc.Get("toast.safeMode.body"));

        // 首次运行：身份判定开启但没有模板
        if (_settings.Identity.Enabled && _templateStore.Load() is null)
        {
            _ui.ShowToast(Loc.Get("toast.noFace.title"), Loc.Get("toast.noFace.body"));
        }
    }

    /// <summary>
    /// 启动后台预热 libvlc（视频壁纸的解码器）。
    /// <para>
    /// 为什么必须预热：<c>new LibVLC(...)</c> 要扫描并加载 <c>libvlc/win-x64/plugins</c> 下
    /// 323 个插件（106MB）。本机实测这一段冷启动 **7.6~8.9 秒**，而它原来发生在
    /// 「第一次打开编辑器 / 第一次弹出遮罩」的 UI 线程上，用户看到的就是界面卡死好几秒。
    /// </para>
    /// <para>
    /// 预热失败不影响任何功能：<see cref="VideoPlaybackService.EnsureInitializedAsync"/>
    /// 自己吞掉异常并写日志，遮罩 / 编辑器会照旧退回静态帧或纯色。
    /// </para>
    /// </summary>
    private void StartVideoWarmUp()
    {
        try
        {
            var task = VideoPlaybackService.EnsureInitializedAsync();
            if (!task.IsCompleted)
                Log.Info("视频：已在后台启动 libvlc 预热（不占用界面线程，也不阻塞启动）");
        }
        catch (Exception ex)
        {
            // 预热是纯优化，任何问题都不能影响启动
            Log.Warn("视频：启动 libvlc 预热失败 - " + ex.Message);
        }
    }

    private void StartTray()
    {
        _tray = new TrayHost();
        _tray.OpenSettingsRequested += OpenSettings;
        _tray.PauseRequested += Pause;
        _tray.ResumeRequested += Resume;
        _tray.EnrollRequested += OpenEnroll;
        _tray.ExitRequested += Exit;
        _tray.LockScreenProfilesProvider = () => _settings.LockScreenProfiles;
        _tray.ActiveLockScreenProfileIdProvider = () => _settings.ActiveLockScreenProfileId;
        _tray.LockScreenProfileSelected += SwitchLockScreenProfileFromTray;
        _tray.Start();
    }

    private void StartCapture()
    {
        var baseDir = AppContext.BaseDirectory;
        var yunet = Path.Combine(baseDir, "models", "face_detection_yunet_2023mar.onnx");
        var sface = Path.Combine(baseDir, "models", "face_recognition_sface_2021dec.onnx");

        _capture = new CaptureInference
        {
            Threshold = _settings.Identity.Threshold,
            IdentityEnabled = _settings.Identity.Enabled,
            Template = _templateStore.Load(),
        };
        _capture.ObservationReady += OnObservation;

        if (!_capture.Start(_settings.Camera.Index, yunet, sface, _settings.Camera.CaptureIntervalMs, _settings.Camera.Url))
        {
            Log.Warn("抓帧启动失败：" + _capture.LastError);
            _state.MarkDegraded();
            _ui.ShowToast(Loc.Get("camera.unavailable"), Loc.Format("toast.cameraUnavailable.bodyFormat", _capture.LastError ?? Loc.Get("toast.cameraOpenFailed")), 10);
            return;
        }

        _state.MarkHealthy(DateTime.UtcNow);
    }

    private bool _lastHasFace;
    private DateTime _lastHeartbeatLogUtc = DateTime.UtcNow;
    private volatile bool _safeLockedOwnerReported;
    private int _safeLockedOwnerMisses;
    private long _lastSafeLockedOwnerTick;

    private void OnObservation(PresenceObservation obs)
    {
        var now = DateTime.UtcNow;

        if (_powerSuspended)
        {
            // 挂起后旧抓帧线程可能还会递来一帧（Join 超时）；此时不能上报 present，也不能更新状态机。
            return;
        }

        if (_previewActive)
        {
            // 预览期间冻结状态机：人脸 / 缺脸都不能触发 ApplyState（否则 Present 会隐藏遮罩 = 人脸解锁）。
            // 仍然推进观测时间，退出预览后的第一帧不会被当成“观测间隔过大”。
            _lastObservationUtc = now;
            return;
        }

        if (_lastObservationUtc != default && (now - _lastObservationUtc).TotalSeconds > 5)
        {
            // 睡眠会让墙钟时间猛跳。如果电源通知漏了（或 UI 线程卡顿），抓帧线程可能先于 resume 事件回来：
            // 先按 resume 归一化时间基准，绝不能让陈旧时间戳直接判缺席。
            Log.Warn($"观测间隔 {(now - _lastObservationUtc).TotalSeconds:F1}s 超过 5s（可能经历睡眠或卡顿），按 resume 兜底重置状态机");
            HandleObservationGap(now);
        }
        _lastObservationUtc = now;

        if (obs.HasFace != _lastHasFace)
        {
            _lastHasFace = obs.HasFace;
            Log.Info(obs.HasFace
                ? $"检测到人脸（{obs.FaceCount} 张，相似度 {obs.Similarity:F3}，主人={obs.IsOwner}）"
                : "画面中无人脸");
        }

        if ((now - _lastHeartbeatLogUtc).TotalSeconds >= 30)
        {
            _lastHeartbeatLogUtc = now;
            Log.Info($"心跳：状态={_state.State} 有脸={obs.HasFace} 主人={obs.IsOwner} 相似度={obs.Similarity:F3}");
        }

        var idle = InputIdleSeconds();
        _lastSimilarity = obs.Similarity;

        // 系统锁屏期间状态机停在 SafeLocked，不会自己回到 Present。
        // 但 CP 需要 present 才会自动解锁，所以这里在识别到主人时直接上报；
        // 主人离开时也必须撤销（否则旧的 present 在 90s 新鲜期内仍会被 CP 当成有效依据）。
        if (_state.State == PresenceState.SafeLocked)
        {
            if (obs.HasFace && obs.IsOwner)
            {
                _safeLockedOwnerMisses = 0;
                Interlocked.Exchange(ref _lastSafeLockedOwnerTick, Environment.TickCount64);
                _safeLockedOwnerReported = true;
                SupervisorClient.Report(PresenceState.Present, obs.Similarity);
            }
            else if (_safeLockedOwnerReported && ++_safeLockedOwnerMisses >= 3)
            {
                _safeLockedOwnerReported = false;
                _safeLockedOwnerMisses = 0;
                SupervisorClient.Report(PresenceState.SafeLocked, 0);
                Log.Info("系统锁屏期间主人离开，撤销 present 上报");
            }
        }
        else
        {
            _safeLockedOwnerReported = false;
            _safeLockedOwnerMisses = 0;
        }
        _state.Update(new FaceObservation(obs.HasFace, obs.IsOwner, obs.Similarity, obs.FaceCount), idle, now);
    }

    // 1s 心跳必须重发 Supervisor 真正持有的 wire 状态，不能直接重发 _state.State：
    // SafeLocked 期间 OnObservation 会把「已识别到主人」映射为 present（状态机仍停在
    // SafeLocked）。若心跳同时上报 SafeLocked→absent，两边会每秒交替覆盖，CP 的 present
    // 永远撑不过一次心跳（0.8.2 引入 1s 心跳后的回归）。主人观测超过 4s 没有更新时，
    // 心跳改回 SafeLocked→absent，避免抓帧线程停摆后把 present 无限续命。
    private PresenceState SupervisorStateForHeartbeat()
    {
        return SupervisorReportState.Resolve(
            _state.State,
            _safeLockedOwnerReported,
            Volatile.Read(ref _lastSafeLockedOwnerTick),
            Environment.TickCount64);
    }

    /// <summary>没收到电源 resume 通知时的兜底：只归一化状态机时间基准（抓帧线程还在跑，不需要重建）。</summary>
    private void HandleObservationGap(DateTime now)
    {
        try
        {
            _state.OnPowerResume(now);
            _heartbeatUtc = now;
            _lastHeartbeatLogUtc = now;
            _lastPowerResumeUtc = now;
        }
        catch (Exception ex)
        {
            Log.Error("观测间隔兜底失败：" + ex.Message);
        }
    }

    private static double InputIdleSeconds()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<LASTINPUTINFO>() };
        if (NativeMethods.GetLastInputInfo(ref info) == 0)
            return 999;

        var tick = Environment.TickCount64;
        return Math.Max(0, (tick - info.dwTime) / 1000.0);
    }

    private void OnStateChanged(object? sender, PresenceState next)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => ApplyState(next));
            return;
        }

        ApplyState(next);
    }

    private void ApplyState(PresenceState next)
    {
        _heartbeatUtc = DateTime.UtcNow;

        // 同步给 SupervisorSvc：锁屏后的 Credential Provider 靠这个状态决定是否提交凭据
        SupervisorClient.Report(next, _lastSimilarity);

        // 紧急撤销之后只允许心跳 / 上报，不再执行任何保护 UI 动作（窗口、遮罩、拦截、计时器）。
        if (Volatile.Read(ref _emergency) != 0)
            return;

        switch (next)
        {
            case PresenceState.Absent:
                if (ProtectionDisabled)
                {
                    _ui.ShowToast(Loc.Get("settings.general.safeMode.label"), Loc.Get("toast.safeModeAbsent.body"));
                    return;
                }

                ApplyLockMode();
                _tray?.SetState(Loc.Get("tray.state.absent"));
                if (_settings.Lock.TurnOffDisplay)
                    ScreenPower.TurnOff();
                StartUpgradeTimer();
                break;

            case PresenceState.Present:
                StopUpgradeTimer();
                StopOverlaySwitchTimer();
                _ui.HideOverlay();
                _blocker.Deactivate();
                _tray?.SetState(Loc.Get("tray.state.present"));
                if (_settings.Lock.TurnOffDisplay)
                    ScreenPower.TurnOn();
                break;

            case PresenceState.Paused:
                _ui.ShowToast(Loc.Get("common.paused"), Loc.Format("toast.paused.bodyFormat", _settings.Pause.DefaultMinutes));
                break;

            case PresenceState.Degraded:
                _tray?.SetState(Loc.Get("tray.state.cameraUnavailable"));
                break;

            case PresenceState.SafeLocked:
                StopUpgradeTimer();
                _ui.HideOverlay();
                _blocker.Deactivate();
                break;
        }
    }

    private IReadOnlyList<EscapeInput> ParseEscapeSequence()
    {
        var parsed = VkNames.ParseSequence(_settings.Lock.EscapeSequence, out var error);
        if (parsed.Count == 0)
        {
            Log.Error("escape 序列无效：" + error);
            return [EscapeInput.Key(0xA1), EscapeInput.Key(0xA1), EscapeInput.Key(0x1B), EscapeInput.Key(0x1B), EscapeInput.Key(0x1B)];
        }

        return parsed;
    }

    private string FormatEscapeHint()
    {
        var names = string.Join(" ", _settings.Lock.EscapeSequence);
        return Loc.Format("overlay.escape.hintFormat", names, Loc.Get("overlay.escape.toSystemLock"));
    }

    private string FormatPreviewEscapeHint()
    {
        var names = string.Join(" ", _settings.Lock.EscapeSequence);
        return Loc.Format("overlay.escape.previewHintFormat", names);
    }

    private void ApplyLockMode()
    {
        // 系统锁屏一旦发生，前台窗口就换成 LogonUI，再采输入法状态就没意义了。
        // 所有锁屏形态都先在遮罩出现之前采一次（Topmost 模式的 escape 序列会直接调 LockWorkStation）。
        SnapshotInputState("显示遮罩前");

        switch (_settings.Lock.Mode)
        {
            case LockScreenMode.Topmost:
                Log.Info("锁屏模式：Topmost 遮罩");
                _ui.ShowOverlay(FormatEscapeHint(), Loc.Get("mode.topmost.label"));
                _blocker.Activate(ParseEscapeSequence(), _settings.Lock.InputMode == InputMode.BlockInput);
                break;

            case LockScreenMode.WinlogonOverlay:
                Log.Info("锁屏模式：直接进入系统锁屏（Winlogon overlay）");
                _ui.HideOverlay();
                _blocker.Deactivate();
                NativeMethods.LockWorkStation();
                _state.MarkSystemLocked();
                break;

            case LockScreenMode.TopmostThenOverlay:
                {
                    var seconds = Math.Max(1, _settings.Lock.OverlaySwitchSec);
                    Log.Info($"锁屏模式：Topmost {seconds} 秒后切换 Winlogon overlay");
                    _ui.ShowOverlay(FormatEscapeHint());
                    _blocker.Activate(ParseEscapeSequence(), _settings.Lock.InputMode == InputMode.BlockInput);
                    StartOverlaySwitchTimer(seconds);
                    break;
                }
        }
    }

    private void StartOverlaySwitchTimer(int seconds)
    {
        StopOverlaySwitchTimer();
        _overlaySwitchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        _overlaySwitchTimer.Tick += (_, _) =>
        {
            StopOverlaySwitchTimer();
            if (_state.State != PresenceState.Absent)
                return;

            Log.Info($"Topmost 已显示 {seconds} 秒，升级为系统锁屏，交给 Winlogon overlay");
            _ui.HideOverlay();
            _blocker.Deactivate();
            SnapshotInputState("Topmost 升级系统锁屏前");
            NativeMethods.LockWorkStation();
            _state.MarkSystemLocked();
        };
        _overlaySwitchTimer.Start();
    }

    private void StopOverlaySwitchTimer()
    {
        _overlaySwitchTimer?.Stop();
        _overlaySwitchTimer = null;
    }

    private void StartUpgradeTimer()
    {
        StopUpgradeTimer();

        var minutes = _settings.Lock.UpgradeToSystemLockAfterMin;
        if (minutes <= 0)
            return;

        _upgradeTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(minutes) };
        _upgradeTimer.Tick += (_, _) =>
        {
            StopUpgradeTimer();
            if (_state.State != PresenceState.Absent)
                return;

            Log.Warn($"离开超过 {minutes} 分钟，升级为系统锁屏");
            _ui.HideOverlay();
            _blocker.Deactivate();
            SnapshotInputState("离开超时升级系统锁屏前");
            NativeMethods.LockWorkStation();
            _state.MarkSystemLocked();
        };
        _upgradeTimer.Start();
        Log.Info($"已启动升级锁屏计时（{minutes} 分钟）");
    }

    private void StopUpgradeTimer()
    {
        _upgradeTimer?.Stop();
        _upgradeTimer = null;
    }

    private void OnFaceFailLimitReached()
    {
        if (ProtectionDisabled)
        {
            Log.Warn("安全模式 / 已紧急撤销保护：忽略连续识别失败转系统锁屏");
            return;
        }

        Log.Warn("连续识别失败达到阈值，转系统锁屏");
        _dispatcher.BeginInvoke(() =>
        {
            _ui.HideOverlay();
            _blocker.Deactivate();
            SnapshotInputState("识别失败转系统锁屏前");
            NativeMethods.LockWorkStation();
            _state.MarkSystemLocked();
        });
    }

    private void StartWatchdog()
    {
        _heartbeatTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _heartbeatTimer.Tick += (_, _) => _heartbeatUtc = DateTime.UtcNow;
        _heartbeatTimer.Start();

        _lastWatchdogTickUtc = DateTime.UtcNow;
        _watchdog = new System.Threading.Timer(_ => WatchdogTick(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// UI 线程卡死看门狗：只撤输入拦截不够（Topmost 全屏窗口还在最前面），
    /// 正确逃生是让系统锁屏（原生凭据界面在安全桌面）→ 等约 1.5s → 直接 TerminateProcess 自己：
    /// 窗口、钩子、BlockInput 都随进程退出由系统统一清理，不经过坏掉的 UI 线程。
    /// </summary>
    private void WatchdogTick()
    {
        if (_disposed)
            return;

        var now = DateTime.UtcNow;
        var gap = (now - _lastWatchdogTickUtc).TotalSeconds;
        _lastWatchdogTickUtc = now;

        // 睡眠时线程池定时器也一起冻结，醒后第一次 tick 的间隔就是睡眠时长。
        // 不能拿睡眠前的心跳去判「UI 线程卡死」，否则会在用户刚醒时锁屏并杀掉自己。
        if (gap > 30)
        {
            _heartbeatUtc = now;
            Log.Warn($"看门狗：距上次检查 {gap:F0}s（疑似经历睡眠），重置心跳并跳过本次判死");
            if (_powerSuspended)
            {
                // suspend 收到了但 resume 丢了：请 UI 线程补一次恢复，别一直停在被暂停状态
                try { _dispatcher.BeginInvoke(() => HandlePowerResume(DateTime.UtcNow, "看门狗间隔兜底")); }
                catch (Exception ex) { Log.Warn("看门狗：投递 resume 兜底失败：" + ex.Message); }
            }
            return;
        }

        // 已按电源通知挂起：抓帧已停，UI 线程没有心跳是正常现象；恢复时 OnPowerResumed 会重置心跳。
        if (_powerSuspended)
            return;

        var age = (now - _heartbeatUtc).TotalSeconds;
        if (age <= 8)
            return;
        if (Interlocked.Exchange(ref _watchdogTripped, 1) != 0)
            return;

        Log.Error($"看门狗：UI 线程 {age:F0}s 无响应，强制系统锁屏并终止进程");
        try { _blocker.Deactivate(); } catch (Exception ex) { Log.Error("看门狗：撤销输入拦截失败：" + ex.Message); }
        try { NativeMethods.LockWorkStation(); } catch (Exception ex) { Log.Error("看门狗：锁屏失败：" + ex.Message); }
        Thread.Sleep(1500); // 等安全桌面切换完成；窗口 / 钩子 / BlockInput 由进程退出统一清理
        try
        {
            if (NativeMethods.TerminateProcess(NativeMethods.GetCurrentProcess(), 0xE0000001))
                return;
            Log.Error("看门狗：TerminateProcess 失败，Win32 " + Marshal.GetLastWin32Error());
        }
        catch (Exception ex)
        {
            Log.Error("看门狗：TerminateProcess 异常：" + ex.Message);
        }

        // 最后保险：TerminateProcess 没成功也不要把卡死的进程留在前台
        Environment.FailFast("Absentia 看门狗：UI 线程无响应");
    }

    private void SubscribePowerNotifications()
    {
        try
        {
            _powerMonitor = new PowerNotificationMonitor();
            _powerMonitor.Suspending += OnPowerSuspending;
            _powerMonitor.Resumed += OnPowerResumed;
            _powerMonitor.DisplayChanged += OnDisplayChanged;
            _powerMonitor.PowerSourceChanged += OnPowerSourceChanged;
            _powerMonitor.LidChanged += OnLidChanged;
            Log.Info("电源通知已订阅（suspend / resume / 显示器 / 电源来源 / 笔记本盖子）");
        }
        catch (Exception ex)
        {
            Log.Warn("订阅电源通知失败（睡眠 / 唤醒适配不可用，仍有观测间隔兜底）：" + ex.Message);
            _powerMonitor = null;
        }
    }

    private void OnDisplayChanged(object? sender, bool on)
    {
        // 关显示器 ≠ 睡眠（也可能来自本应用自己的 ScreenPower.TurnOff），只记录，绝不动状态机。
        Log.Info($"电源事件：显示器 {(on ? "已打开" : "已关闭")}");
    }

    private void OnPowerSourceChanged(object? sender, bool onBattery)
        => Log.Info($"电源事件：{(onBattery ? "电池供电" : "交流供电")}");

    private void OnLidChanged(object? sender, bool closed)
        => Log.Info($"电源事件：笔记本盖子 {(closed ? "合上" : "打开")}（只记录，不据此判断睡眠）");

    private void OnPowerSuspending(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        // 新的一轮睡眠周期：允许下一次 resume 通知被处理
        _lastPowerResumeUtc = DateTime.MinValue;
        EnterSuspendedProtection("系统电源即将睡眠");
    }

    private void OnPowerResumed(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        var now = DateTime.UtcNow;

        // AUTOMATIC 之后紧跟 SUSPEND / CRITICAL 是常态（也有 gap 兜底刚处理过的情况）：
        // 短时间内的重复 resume 再归一化一次反而会清掉正在累计的恢复计时。
        if ((now - _lastPowerResumeUtc).TotalSeconds < 2)
        {
            Log.Info("重复的 resume 电源通知，已忽略（本次恢复已处理）");
            return;
        }

        HandlePowerResume(now, "系统电源恢复通知");
    }

    /// <summary>
    /// 挂起：先撤 present（Present→Suspect 会触发 ApplyState → SupervisorClient 报 unknown），
    /// 再停计时器、停抓帧并释放摄像头。必须在约 2 秒内返回。
    /// </summary>
    private void EnterSuspendedProtection(string reason)
    {
        if (_powerSuspended)
            return;

        _powerSuspended = true;
        var now = DateTime.UtcNow;
        if (_previewActive)
        {
            if (_dispatcher.CheckAccess())
                EndLockScreenPreview("会话/电源挂起");
            else
                _dispatcher.BeginInvoke(() => EndLockScreenPreview("会话/电源挂起"));
        }
        Log.Info($"{reason}：撤下 present、暂停判定并停止抓帧");

        try
        {
            _state.OnPowerSuspend(now);
        }
        catch (Exception ex)
        {
            Log.Error("电源挂起：状态机处理失败：" + ex.Message);
        }

        _upgradeTimerWasRunning = _upgradeTimer?.IsEnabled == true;
        _overlaySwitchTimerWasRunning = _overlaySwitchTimer?.IsEnabled == true;
        try { _upgradeTimer?.Stop(); } catch { }
        try { _overlaySwitchTimer?.Stop(); } catch { }

        try
        {
            _capture?.SuspendForPower();
        }
        catch (Exception ex)
        {
            Log.Warn("电源挂起：停止抓帧失败：" + ex.Message);
        }

        _lastObservationUtc = now;
    }

    /// <summary>
    /// 恢复：重置状态机时间基准（不直接回 Present，等新鲜主人脸持续 ReturnGraceSec）、
    /// 重置看门狗心跳、按需恢复计时器、重建摄像头线程。
    /// </summary>
    private void HandlePowerResume(DateTime now, string reason)
    {
        _lastPowerResumeUtc = now;
        _powerSuspended = false;
        Log.Info($"{reason}：重置状态机时间基准并重建抓帧");

        try
        {
            _state.OnPowerResume(now);
        }
        catch (Exception ex)
        {
            Log.Error("电源恢复：状态机处理失败：" + ex.Message);
        }

        _heartbeatUtc = now;
        _lastObservationUtc = now;
        _lastHeartbeatLogUtc = now;

        // 唤醒自动锁屏时 WTS_SESSION_LOCK 不一定送达 / 可能晚到：主动查一次当前会话的 SessionFlags。
        try
        {
            if (NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out var sessionId)
                && NativeMethods.QuerySessionLocked(sessionId) == true
                && _state.State != PresenceState.SafeLocked)
            {
                Log.Info("系统唤醒：当前会话处于锁屏状态，转入 SafeLocked");
                _state.MarkSystemLocked();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("系统唤醒：查询会话锁屏状态失败：" + ex.Message);
        }

        ResumeTimersAfterPower();

        try
        {
            if (_capture is not null && !_capture.ResumeAfterPower())
                Log.Warn("系统唤醒：抓帧未重建（抓帧器此前未成功启动）");
        }
        catch (Exception ex)
        {
            Log.Error("系统唤醒：重建抓帧失败：" + ex);
        }
    }

    /// <summary>挂起前正在跑的计时器才恢复；而且只有仍处于 Absent 才重起（从完整周期重新计）。</summary>
    private void ResumeTimersAfterPower()
    {
        var upgrade = _upgradeTimerWasRunning;
        var overlaySwitch = _overlaySwitchTimerWasRunning;
        _upgradeTimerWasRunning = false;
        _overlaySwitchTimerWasRunning = false;

        if (_state.State != PresenceState.Absent)
            return;

        if (upgrade)
            StartUpgradeTimer();
        if (overlaySwitch)
            StartOverlaySwitchTimer(Math.Max(1, _settings.Lock.OverlaySwitchSec));
    }

    /// <summary>
    /// 紧急撤销保护（全局异常 handler / 会话注销）。幂等、不抛异常、不等待。
    /// 会写安全态，之后的启动在有效期内只记录、不启用覆盖 / 拦截 / 锁屏。
    /// </summary>
    public void EmergencyRelease(string reason)
    {
        if (Interlocked.Exchange(ref _emergency, 1) != 0)
            return;

        Log.Error("紧急撤销保护：" + reason);
        if (_previewActive)
        {
            _previewActive = false;
            Log.Info("紧急撤销：结束锁屏预览");
        }

        try { _state?.Pause(DateTime.UtcNow); } catch (Exception ex) { Log.Error("紧急撤销：暂停状态机失败：" + ex.Message); }
        try { SupervisorClient.Report(_state?.State ?? PresenceState.Paused, 0); } catch { }
        try { _blocker.Deactivate(); } catch (Exception ex) { Log.Error("紧急撤销：解除输入拦截失败：" + ex.Message); }
        try { StopUpgradeTimer(); StopOverlaySwitchTimer(); } catch { }

        if (_dispatcher.CheckAccess())
        {
            try { _ui?.HideOverlay(); } catch (Exception ex) { Log.Error("紧急撤销：隐藏遮罩失败：" + ex.Message); }
        }
        else
        {
            // 不在 UI 线程时不能同步等 Dispatcher（可能已经卡死）；异步投递一次，失败也不等。
            try { _dispatcher.BeginInvoke(() => { try { _ui?.HideOverlay(); } catch { } }); } catch { }
        }

        try { _tray?.SetState(Loc.Get("tray.state.emergency")); } catch { }
        EnterSafeState(reason);
    }

    /// <summary>
    /// 系统要结束会话（WM_QUERYENDSESSION / SessionEnding）时的清理：停抓帧、撤遮罩与拦截、停计时器。
    /// 不走 EmergencyRelease：正常注销 / 关机不是故障，不能写安全态让下次登录被降级。
    /// </summary>
    public void ReleaseForSessionEnd(string reason)
    {
        if (_disposed)
            return;

        if (!_dispatcher.CheckAccess())
        {
            try { _dispatcher.BeginInvoke(() => ReleaseForSessionEnd(reason)); } catch { }
            return;
        }

        Log.Warn("系统会话结束（" + reason + "）：撤回保护");
        EnterSuspendedProtection("会话结束");
        StopWinlogonWeFramePump();
        try { _blocker.Deactivate(); } catch { }
        try { _ui.HideOverlay(); } catch { }
    }

    /// <summary>记录熔断安全态（启动时若仍在有效期内只记录状态、不启用保护）。</summary>
    public void EnterSafeState(string reason)
    {
        try
        {
            _safeState ??= new SafeStateStore(FirstRunService.DataDirectory);
            _safeState.Enter(reason, DateTime.UtcNow);
            _safeStateActive = true;
            Log.Error($"已写入安全态：{reason}");
        }
        catch (Exception ex)
        {
            Log.Error("写入安全态失败：" + ex.Message);
        }
    }

    private void SubscribeSessionEvents()
    {
        try
        {
            SystemEvents.SessionSwitch += OnSessionSwitch;
        }
        catch (Exception ex)
        {
            Log.Warn("订阅会话事件失败：" + ex.Message);
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
                _dispatcher.BeginInvoke(() =>
                {
                    if (_previewActive)
                        EndLockScreenPreview("系统锁屏事件");

                    // 自己调用 LockWorkStation 的几条路径已经在锁屏动作之前采过了；这里主要兜底
                    // 用户自己按 Win+L 的情况。事件到达时前台可能已经是 LogonUI，所以允许沿用
                    // 30 秒内的快照，别拿锁屏界面把真实状态盖掉。
                    SnapshotInputState("系统锁屏事件", TimeSpan.FromSeconds(30));

                    _ui.HideOverlay();
                    _blocker.Deactivate();
                    _state.MarkSystemLocked();

                    // 锁屏后 Winlogon 桌面上会出现 Overlay.exe，它读的是 SupervisorSvc 转存的
                    // Global 共享内存 —— 这里开始把 WPF 侧已经抓到的同一路 WE 画面推过去。
                    StartWinlogonWeFramePump();
                });
                break;

            case SessionSwitchReason.SessionUnlock:
                _dispatcher.BeginInvoke(() =>
                {
                    if (_previewActive)
                        EndLockScreenPreview("系统解锁事件");
                    StopWinlogonWeFramePump();
                    _state.MarkSystemUnlocked(DateTime.UtcNow);
                    StartInputStateRestore();
                });
                break;

            case SessionSwitchReason.SessionLogoff:
                _dispatcher.BeginInvoke(() =>
                {
                    // 注销后会话即将结束：撤下遮罩 / 拦截、停止抓帧并释放摄像头，别把东西留在登录界面上。
                    if (_previewActive)
                        EndLockScreenPreview("会话注销");
                    Log.Warn("会话注销：停止保护并清理界面");
                    EnterSuspendedProtection("会话注销");
                    StopWinlogonWeFramePump();
                    try { _ui.HideOverlay(); } catch { }
                    try { _blocker.Deactivate(); } catch { }
                });
                break;

            case SessionSwitchReason.ConsoleDisconnect:
                // 切换用户 / 控制台会话断开：物理摄像头会被另一个会话共享，本会话不再参与判定。
                _dispatcher.BeginInvoke(() => EnterSuspendedProtection("控制台会话断开"));
                break;

            case SessionSwitchReason.ConsoleConnect:
                _dispatcher.BeginInvoke(() =>
                {
                    if (_powerSuspended)
                        HandlePowerResume(DateTime.UtcNow, "控制台会话重新连接");
                });
                break;

            default:
                Log.Info($"会话事件：{e.Reason}");
                break;
        }
    }

    /// <summary>
    /// 锁屏开始推帧：只有「锁屏布局的背景 = Wallpaper Engine」才有必要（其它背景 Overlay 自己会画）。
    /// 捕获服务由 <see cref="WinlogonWeFramePump"/> 自己 Acquire/Release，锁屏期间遮罩已经收起，
    /// 不额外引用的话捕获会停掉、Winlogon 那边就只能看到纯色。
    /// </summary>
    private void StartWinlogonWeFramePump()
    {
        try
        {
            var background = LockScreenBackground.Find(_settings.LockScreen);

            // 视频壁纸只有 WPF 遮罩能播（MediaElement）；Winlogon overlay 的 C++ 侧本轮还不支持视频，
            // 锁屏阶段会退回纯色。这条日志就是「视频锁屏后停了不是 bug」的现场证据。
            if (background?.BackgroundMode == BackgroundMode.WallpaperEngineVideo)
            {
                Log.Info("锁屏：背景是 Wallpaper Engine 视频壁纸；Winlogon overlay 的 C++ 侧还不支持视频，"
                    + "锁屏阶段会退回纯色（WPF 遮罩里的视频播放不受影响）");
                return;
            }

            if (background?.BackgroundMode != BackgroundMode.WallpaperEngine)
            {
                Log.Info($"锁屏：背景不是 Wallpaper Engine（{(background is null ? "没有背景组件" : background.BackgroundMode.ToString())}），不向 Winlogon overlay 推帧");
                return;
            }

            // 这条日志是「本该推帧」的唯一证据：现场只看得到它、看不到下面的
            // "已连上" / "首帧已送出"，就说明卡在管道或捕获这一段。
            Log.Info($"锁屏：背景是 Wallpaper Engine，开始向 Winlogon overlay 推帧"
                + $"（管道 {WinlogonWeFrame.ResolvePipeName()}，服务侧共享内存 {WinlogonWeFrame.ResolveMappingName()}）");

            _weFramePump ??= new WinlogonWeFramePump();
            _weFramePump.Start();
        }
        catch (Exception ex)
        {
            Log.Warn("Winlogon 帧通道启动失败：" + ex);
        }
    }

    private void StopWinlogonWeFramePump()
    {
        try
        {
            _weFramePump?.Stop();
        }
        catch (Exception ex)
        {
            Log.Warn("Winlogon 帧通道停止失败：" + ex);
        }
    }

    /// <summary>主动锁屏前记录键盘布局 / 输入法状态（Winlogon 起来后前台就变了，必须提前采）。</summary>
    private void SnapshotInputState(string reason, TimeSpan? reuseIfNewerThan = null)
    {
        try
        {
            _imeKeeper.Snapshot(reason, reuseIfNewerThan);
        }
        catch (Exception ex)
        {
            Log.Warn("记录输入法状态失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 解锁后恢复输入法状态。全程只恢复一次：延迟 400ms 等前台窗口从锁屏界面回来，
    /// 若前台还是 LogonUI 就每 250ms 再确认（最多 5 次），然后一次性恢复。
    /// 刻意不做周期性重刷，否则用户解锁后手动切输入法又会被扳回去。
    /// </summary>
    private void StartInputStateRestore()
    {
        _imeRestoreCts?.Cancel();
        var cts = new CancellationTokenSource();
        _imeRestoreCts = cts;
        _ = RestoreInputStateAsync(cts.Token);
    }

    private async Task RestoreInputStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _imeKeeper.RestoreAsync(cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // 又锁了一次或正在退出，属正常路径
        }
        catch (Exception ex)
        {
            Log.Warn("恢复输入法状态失败：" + ex.Message);
        }
    }

    private void OpenSettings()
    {
        _dispatcher.BeginInvoke(() =>
        {
            _ui.ShowSettings();
        });
    }

    private void OpenEnroll()
    {
        _dispatcher.BeginInvoke(() =>
        {
            // 不再停掉常驻抓帧：录入窗口的预览会**附着**到这一路（共享帧），
            // 抓帧期间只是把节奏临时提到 camera.previewFps，关窗后自动回落。
            // 这样录入期间在场检测照常进行，也不会出现「停掉常驻抓帧但句柄没释放」
            // 那种两路 DSHOW 并存、Open 成功却拿不到画面的状态。
            _ui.ShowEnroll(ReloadTemplate, ReloadTemplate);
        });
    }

    private void ReloadTemplate()
    {
        if (_capture is not null)
            _capture.Template = _templateStore.Load();
    }

    private void Pause()
    {
        _dispatcher.BeginInvoke(() =>
        {
            _state.Pause(DateTime.UtcNow);
            _ui.ShowToast(Loc.Get("common.paused"), Loc.Format("toast.pauseShortFormat", _settings.Pause.DefaultMinutes));
        });
    }

    private void Resume()
    {
        _dispatcher.BeginInvoke(() =>
        {
            _state.Resume(DateTime.UtcNow);
            _ui.ShowToast(Loc.Get("toast.resumed.title"), Loc.Get("toast.resumed.body"));
        });
    }

    /// <summary>
    /// 托盘右键 →「锁屏配置」：切换到另一套锁屏布局。
    /// 若设置窗口正开着，交给它的 SettingsViewModel（它会先把编辑器里的未保存改动写回旧配置，
    /// 再切换、落盘并重新加载编辑器），避免两边选中状态错位。
    /// </summary>
    private void SwitchLockScreenProfileFromTray(string id)
    {
        if (string.IsNullOrEmpty(id))
            return;

        var settingsWindow = Application.Current?.Windows.OfType<SettingsWindow>().FirstOrDefault();
        if (settingsWindow?.DataContext is ViewModels.SettingsViewModel openViewModel)
        {
            var target = openViewModel.LockScreenProfiles.FirstOrDefault(p => p.Id == id);
            if (target is not null)
                openViewModel.SelectedLockScreenProfile = target;
            return;
        }

        if (string.Equals(_settings.ActiveLockScreenProfileId, id, StringComparison.Ordinal))
            return;
        if (!LockScreenProfileManager.Activate(_settings, id))
            return;

        LockScreenCanvas.SyncToPrimaryScreen(_settings.LockScreen);
        _settingsStore.Save(_settings);
        ApplySettings();

        var name = _settings.LockScreenProfiles.FirstOrDefault(p => p.Id == id)?.Name ?? id;
        Log.Info($"托盘：切换锁屏配置 → {name}");
        _ui.ShowToast(Loc.Get("toast.lockScreenSwitched.title"), Loc.Format("toast.lockScreenSwitched.bodyFormat", name));
    }

    /// <summary>
    /// 用当前编辑器里的布局（可含未保存改动）启动全屏锁屏预览。
    /// 预览不是真实锁定：不写 settings、不改 presence 状态、不走 Winlogon，且强制 hook 模式
    /// （即使 lock.inputMode=blockInput）以便 Escape 序列仍能退出。
    /// </summary>
    public bool TryStartLockScreenPreview(LockScreenLayout layout, out string error)
    {
        error = string.Empty;
        ArgumentNullException.ThrowIfNull(layout);

        if (!_dispatcher.CheckAccess())
        {
            error = Loc.Get("editor.preview.uiThread");
            return false;
        }

        if (_previewActive && _blocker.IsActive)
        {
            error = Loc.Get("editor.preview.already");
            return false;
        }
        if (_previewActive)
            EndLockScreenPreview("清理残留预览");
        if (_blocker.IsActive || _state.State == PresenceState.Absent)
        {
            error = Loc.Get("editor.preview.locked");
            return false;
        }

        try
        {
            _previewActive = true;
            _ui.ShowOverlay(FormatPreviewEscapeHint(), Loc.Get("mode.preview.label"), layout);
            _blocker.Activate(ParseEscapeSequence(), hardMode: false, lockOnEscape: false);
            Log.Info("锁屏预览已启动：使用当前编辑器布局，不参与真实状态机与系统锁定");
            return true;
        }
        catch (Exception ex)
        {
            _previewActive = false;
            try { _blocker.Deactivate(); } catch { }
            try { _ui.HideOverlay(); } catch { }
            Log.Error("启动锁屏预览失败：" + ex);
            error = ex.Message;
            return false;
        }
    }

    /// <summary>InputBlocker 在 hook 线程上触发；切回 UI 线程关闭预览遮罩。</summary>
    private void OnBlockerEscapeTriggered()
    {
        if (!_previewActive)
            return;
        _dispatcher.BeginInvoke(() => EndLockScreenPreview("escape 序列"));
    }

    /// <summary>结束预览：解除输入拦截、隐藏遮罩、恢复观测计时（不动 presence 状态与 settings）。</summary>
    public bool EndLockScreenPreview(string reason = "")
    {
        if (!_previewActive)
            return false;

        _previewActive = false;
        try { _blocker.Deactivate(); }
        catch (Exception ex) { Log.Warn("结束锁屏预览：解除输入拦截失败：" + ex.Message); }
        try { _ui.HideOverlay(); }
        catch (Exception ex) { Log.Warn("结束锁屏预览：隐藏遮罩失败：" + ex.Message); }
        _lastObservationUtc = DateTime.UtcNow;
        Log.Info("锁屏预览已结束" + (string.IsNullOrEmpty(reason) ? "" : "：" + reason));
        return true;
    }

    public void ApplySettings()
    {
        if (_capture is not null)
        {
            _capture.Threshold = _settings.Identity.Threshold;
            _capture.IdentityEnabled = _settings.Identity.Enabled;
        }
    }

    private void StopReportingAndNotifyExit()
    {
        Interlocked.Exchange(ref _exiting, 1);
        var timer = Interlocked.Exchange(ref _reportTimer, null);
        try { timer?.Dispose(); } catch { }
        try { SupervisorClient.ReportExit(); } catch { }
    }

    private void Exit()
    {
        StopReportingAndNotifyExit();
        _dispatcher.BeginInvoke(() =>
        {
            _ui.HideOverlay();
            _blocker.Deactivate();
            Application.Current.Shutdown();
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // 正常退出 / 系统关机路径都尽量立刻告诉 Supervisor；崩溃/强杀由 5s 心跳超时兜底。
        StopReportingAndNotifyExit();

        try
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
        }
        catch
        {
        }

        try
        {
            if (_powerMonitor is not null)
            {
                _powerMonitor.Suspending -= OnPowerSuspending;
                _powerMonitor.Resumed -= OnPowerResumed;
                _powerMonitor.DisplayChanged -= OnDisplayChanged;
                _powerMonitor.PowerSourceChanged -= OnPowerSourceChanged;
                _powerMonitor.LidChanged -= OnLidChanged;
                _powerMonitor.Dispose();
            }
            _powerMonitor = null;
        }
        catch
        {
        }

        try
        {
            _imeRestoreCts?.Cancel();
            _imeRestoreCts?.Dispose();
            _imeRestoreCts = null;
        }
        catch
        {
        }

        try
        {
            _weFramePump?.Dispose();
        }
        catch
        {
        }
        _weFramePump = null;

        _watchdog?.Dispose();
        _heartbeatTimer?.Stop();
        _blocker.Dispose();
        _capture?.Dispose();
        _tray?.Dispose();
        _ui?.HideOverlay();
        Log.Info("Absentia 退出");
    }
}
