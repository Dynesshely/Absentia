using System.IO;
using System.Windows;
using System.Windows.Threading;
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
public sealed class AppHost : IDisposable, ISettingsApplier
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
        _settings = _settingsStore.Load();

        _ui = new AppUiService(_settings, _settingsStore, _templateStore, this);

        _state = new PresenceStateMachine(_settings);
        _state.StateChanged += OnStateChanged;
        _state.FaceFailLimitReached += OnFaceFailLimitReached;
        _state.Start(DateTime.UtcNow);

        StartTray();

        // 托盘已经出现之后再预热 libvlc：它要加载 106MB 插件（本机实测冷启动 7.6~8.9 秒），
        // 放到这里，用户第一次打开编辑器 / 触发遮罩时它早就是热的了。全程后台，不阻塞启动。
        StartVideoWarmUp();

        StartCapture();
        StartWatchdog();

        // supervisor 可能先于 Absentia 启动，补报一次当前状态
        SupervisorClient.Report(_state.State, 0);

        // 心跳：状态没变化时也定期刷新，避免 supervisor 认为状态陈旧
        _reportTimer = new System.Threading.Timer(_ =>
        {
            SupervisorClient.Report(_state.State, _lastSimilarity);
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        SubscribeSessionEvents();

        if (_settings.SafeMode)
            _ui.ShowToast("Absentia 安全模式", "当前只记录状态，不启用遮罩与输入拦截。");

        // 首次运行：身份判定开启但没有模板
        if (_settings.Identity.Enabled && _templateStore.Load() is null)
        {
            _ui.ShowToast("尚未录入人脸", "打开托盘菜单 → 重新录入人脸，否则身份判定不会生效。");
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
            _ui.ShowToast("摄像头不可用", (_capture.LastError ?? "无法打开摄像头") + "，已暂停保护（不会自动锁屏）。", 10);
            return;
        }

        _state.MarkHealthy(DateTime.UtcNow);
    }

    private bool _lastHasFace;
    private DateTime _lastHeartbeatLogUtc = DateTime.UtcNow;

    private void OnObservation(PresenceObservation obs)
    {
        var now = DateTime.UtcNow;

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
        // 但 CP 需要 present 才会自动解锁，所以这里在识别到主人时直接上报。
        if (_state.State == PresenceState.SafeLocked && obs.HasFace && obs.IsOwner)
            SupervisorClient.Report(PresenceState.Present, obs.Similarity);
        _state.Update(new FaceObservation(obs.HasFace, obs.IsOwner, obs.Similarity, obs.FaceCount), idle, now);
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

        switch (next)
        {
            case PresenceState.Absent:
                if (_settings.SafeMode)
                {
                    _ui.ShowToast("安全模式", "检测到缺席，但安全模式下不显示遮罩。");
                    return;
                }

                ApplyLockMode();
                _tray?.SetState("Absentia · 主人不在");
                if (_settings.Lock.TurnOffDisplay)
                    ScreenPower.TurnOff();
                StartUpgradeTimer();
                break;

            case PresenceState.Present:
                StopUpgradeTimer();
                StopOverlaySwitchTimer();
                _ui.HideOverlay();
                _blocker.Deactivate();
                _tray?.SetState("Absentia · 在场");
                if (_settings.Lock.TurnOffDisplay)
                    ScreenPower.TurnOn();
                break;

            case PresenceState.Paused:
                _ui.ShowToast("已暂停", $"暂停期间不会锁屏，{_settings.Pause.DefaultMinutes} 分钟后自动恢复。");
                break;

            case PresenceState.Degraded:
                _tray?.SetState("Absentia · 摄像头不可用");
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
        return $"按 {names} 进入系统锁屏";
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
                _ui.ShowOverlay(FormatEscapeHint(), "Topmost 遮罩");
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

        _watchdog = new System.Threading.Timer(_ =>
        {
            if (_disposed)
                return;

            var age = (DateTime.UtcNow - _heartbeatUtc).TotalSeconds;
            if (age > 8 && _blocker.IsActive)
            {
                Log.Error($"看门狗：UI 线程 {age:F0}s 无响应，强制撤销输入拦截");
                _blocker.Deactivate();
            }
        }, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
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
                    StopWinlogonWeFramePump();
                    _state.MarkSystemUnlocked(DateTime.UtcNow);
                    StartInputStateRestore();
                });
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
            _ui.ShowToast("已暂停", $"{_settings.Pause.DefaultMinutes} 分钟内不会锁屏。");
        });
    }

    private void Resume()
    {
        _dispatcher.BeginInvoke(() =>
        {
            _state.Resume(DateTime.UtcNow);
            _ui.ShowToast("已恢复", "在场判定已重新启用。");
        });
    }

    public void ApplySettings()
    {
        if (_capture is not null)
        {
            _capture.Threshold = _settings.Identity.Threshold;
            _capture.IdentityEnabled = _settings.Identity.Enabled;
        }
    }

    private void Exit()
    {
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

        try
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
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
