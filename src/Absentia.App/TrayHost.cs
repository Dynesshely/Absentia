using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using Absentia.App.Localization;
using Absentia.Core;
using Absentia.Interop;
using Point = System.Windows.Point;

namespace Absentia.App;

/// <summary>托盘图标 + 自绘右键菜单（决策记录 Q11）。</summary>
public sealed class TrayHost : IDisposable
{
    private HwndSource? _source;
    private readonly TrayIcon _icon = new();
    private POINT _lastClickPos;

    /// <summary>RegisterWindowMessage("TaskbarCreated") 的 ID；0 表示注册失败。</summary>
    private uint _taskbarCreatedMessage;

    private const int TrayReAddMaxAttempts = 4;
    private static readonly TimeSpan TrayReAddRetryInterval = TimeSpan.FromMilliseconds(800);

    /// <summary>只在「Explorer 重启后恢复图标」或「首次注册失败」期间才存在的重试计时器。</summary>
    private DispatcherTimer? _reAddTimer;
    private int _reAddAttempts;

    public event Action? OpenSettingsRequested;
    public event Action? PauseRequested;
    public event Action? ResumeRequested;
    public event Action? EnrollRequested;
    public event Action? ExitRequested;
    public event Action<string>? LockScreenProfileSelected;

    /// <summary>右键菜单打开时读取当前所有锁屏配置（由 AppHost 提供；设置改过会实时生效）。</summary>
    public Func<IReadOnlyList<LockScreenProfile>>? LockScreenProfilesProvider { get; set; }

    /// <summary>当前激活的锁屏配置 Id（用于菜单项的勾选状态）。</summary>
    public Func<string?>? ActiveLockScreenProfileIdProvider { get; set; }

    public void Start()
    {
        var parameters = new HwndSourceParameters("Absentia.TrayHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
        };

        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);

        _icon.Add(_source.Handle, Loc.Get("tray.tooltip"));
        _icon.LeftDoubleClick += () => OpenSettingsRequested?.Invoke();
        _icon.RightClick += ShowMenu;

        // Explorer 重启后会向所有顶层窗口广播这条消息。把它记下来，在窗口过程里比对。
        _taskbarCreatedMessage = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        if (_taskbarCreatedMessage == 0)
            Log.Warn("注册 TaskbarCreated 消息失败，Explorer 重启后托盘图标可能不会自动恢复");

        if (!_icon.IsAdded)
        {
            Log.Warn("托盘图标首次注册失败，稍后重试");
            StartReAddRetries();
        }

        Log.Info("托盘已创建");
    }

    public void SetState(string tip)
    {
        _icon.UpdateTooltip(tip);
        // UpdateTooltip 的 NIM_MODIFY 失败时会 ReAdd；若仍没回托盘就再走一次有上限的重试。
        // SetState 只在状态切换时调用（不是轮询），平时 IsAdded 为 true 直接跳过。
        if (!_icon.IsAdded && _source is not null)
            StartReAddRetries();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMessage != 0 && (uint)msg == _taskbarCreatedMessage)
        {
            // Explorer 崩溃重启 → 它的通知区是新的，之前 NIM_ADD 的图标全都没了；
            // 而我们的窗口还在、TrayIcon._added 仍是 true，所以必须显式 ReAdd。
            // 事件驱动：Explorer 不重启就永远不会走到这里，没有轮询、没有常驻计时器。
            Log.Info("收到 TaskbarCreated：Explorer 已重启，重新注册托盘图标");
            handled = true;
            StartReAddRetries();
            return IntPtr.Zero;
        }

        if (msg == NativeMethods.WM_TRAYICON)
        {
            // 记下点击那一刻的光标位置：菜单随后异步打开，若那时再取光标，
            // 用户已经把鼠标移走，菜单就会跑偏。
            NativeMethods.GetCursorPos(out _lastClickPos);
            _icon.HandleMessage(lParam);
            handled = true;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 立刻尝试重新注册托盘图标；若 Shell_NotifyIcon 仍失败（Explorer 的通知区还没就绪），
    /// 以 800ms 间隔最多再试 3 次。成功或达到上限即停，平时没有任何计时器在跑。
    /// </summary>
    private void StartReAddRetries()
    {
        _reAddAttempts = 0;
        _reAddTimer?.Stop();
        TryReAdd();
    }

    private void TryReAdd()
    {
        _icon.ReAdd();
        if (_icon.IsAdded)
        {
            Log.Info("托盘图标已重新注册");
            return;
        }

        _reAddAttempts++;
        if (_reAddAttempts >= TrayReAddMaxAttempts)
        {
            Log.Warn($"托盘图标重新注册失败：已尝试 {_reAddAttempts} 次，放弃");
            return;
        }

        if (_reAddTimer is null)
        {
            _reAddTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TrayReAddRetryInterval,
            };
            _reAddTimer.Tick += (_, _) =>
            {
                _reAddTimer!.Stop();
                TryReAdd();
            };
        }

        _reAddTimer.Start();
    }

    private Point ToDip(POINT physical)
    {
        var dpi = _source is null ? 96u : NativeMethods.GetDpiForWindow(_source.Handle);
        if (dpi == 0)
            dpi = 96;

        var scale = 96.0 / dpi;
        return new Point(physical.X * scale, physical.Y * scale);
    }

    private void ShowMenu()
    {
        var previous = NativeMethods.GetForegroundWindow();
        if (_source is not null)
            NativeMethods.SetForegroundWindow(_source.Handle);

        var anchor = ToDip(_lastClickPos);

        var menu = new ContextMenu
        {
            // 用点击时的绝对坐标，而不是打开瞬间的鼠标位置
            Placement = PlacementMode.AbsolutePoint,
            HorizontalOffset = anchor.X,
            VerticalOffset = anchor.Y,
            StaysOpen = false,
        };

        menu.Items.Add(CreateItem(Loc.Get("tray.menu.settings"), () => OpenSettingsRequested?.Invoke()));
        menu.Items.Add(CreateItem(Loc.Get("tray.menu.enroll"), () => EnrollRequested?.Invoke()));
        var lockScreens = CreateLockScreenProfilesMenu();
        if (lockScreens is not null)
        {
            menu.Items.Add(CreateDivider());
            menu.Items.Add(lockScreens);
        }
        menu.Items.Add(CreateDivider());
        menu.Items.Add(CreateItem(Loc.Format("tray.menu.pauseFormat", 30), () => PauseRequested?.Invoke()));
        menu.Items.Add(CreateItem(Loc.Get("tray.menu.resume"), () => ResumeRequested?.Invoke()));
        menu.Items.Add(CreateDivider());
        menu.Items.Add(CreateItem(Loc.Get("tray.menu.exit"), () => ExitRequested?.Invoke(), "TrayMenuDangerItemStyle"));

        menu.Opened += (_, _) =>
        {
            menu.UpdateLayout();
            Log.Info($"菜单宽度={menu.ActualWidth:F0} 锚点=({anchor.X:F0},{anchor.Y:F0})");
            foreach (var o in menu.Items)
            {
                if (o is FrameworkElement fe)
                    Log.Info($"  {fe.GetType().Name} W={fe.ActualWidth:F0} Margin={fe.Margin}");
            }
        };

        menu.Closed += (_, _) =>
        {
            if (previous != IntPtr.Zero)
                NativeMethods.SetForegroundWindow(previous);
        };

        menu.IsOpen = true;
    }

    /// <summary>「锁屏配置」子菜单：列出全部配置并勾选当前项；只有一套时不显示。</summary>
    private MenuItem? CreateLockScreenProfilesMenu()
    {
        var profiles = LockScreenProfilesProvider?.Invoke();
        if (profiles is null || profiles.Count < 2)
            return null;

        var activeId = ActiveLockScreenProfileIdProvider?.Invoke();
        var root = new MenuItem { Header = Loc.Get("tray.menu.lockScreens") };
        if (Application.Current?.TryFindResource("TrayMenuSubmenuItemStyle") is Style submenuStyle)
            root.Style = submenuStyle;
        foreach (var profile in profiles)
        {
            var id = profile.Id;
            var item = CreateItem(profile.Name, () => LockScreenProfileSelected?.Invoke(id), "TrayMenuCheckableItemStyle");
            item.IsCheckable = true;
            item.IsChecked = string.Equals(profile.Id, activeId, StringComparison.Ordinal);
            root.Items.Add(item);
        }
        root.Items.Add(CreateDivider());
        root.Items.Add(CreateItem(Loc.Get("tray.menu.lockScreensManage"), () => OpenSettingsRequested?.Invoke(), "TrayMenuCheckableItemStyle"));
        return root;
    }

    /// <summary>
    /// 分隔线必须是 Separator，不能拿 Border 顶替：
    /// MenuBase 只把 MenuItem / Separator 当成「自带容器」，其它 UIElement 会被包进
    /// 自动生成的 MenuItem，套上菜单项模板（含 IsHighlighted 高亮）后，
    /// 分隔线鼠标移上去就会像可点击项一样整行高亮。
    /// 线条外观由 Controls.xaml 的 TrayMenuSeparator 决定（1px 细线、无 hover）。
    /// </summary>
    private static Separator CreateDivider()
    {
        var separator = new Separator();
        if (Application.Current?.TryFindResource("TrayMenuSeparator") is Style style)
            separator.Style = style;
        return separator;
    }

    private static MenuItem CreateItem(string header, Action action, string? styleKey = null)
    {
        // 不再用本地 Margin 覆盖：左右 6、上下 2 的节奏由 Controls.xaml 的 MenuItem 隐式样式
        // 统一给（ContextMenu 模板 Padding 6,4）。这样首项 hover 的顶 / 左右、末项 hover 的底 / 左右
        // 都是 1(边框)+4(上下 padding)+2(item 上下 margin)=7，与左右 1+6 一致。
        var item = new MenuItem { Header = header };

        // 设计系统里的菜单样式：退出项用 TrayMenuDangerItemStyle（危险色文字 + 危险色悬停底）。
        // 资源缺失时保持隐式菜单样式，不影响菜单可用性。
        if (styleKey is not null && Application.Current?.TryFindResource(styleKey) is Style style)
            item.Style = style;

        item.Click += (_, _) => action();
        return item;
    }

    public void Dispose()
    {
        _reAddTimer?.Stop();
        _reAddTimer = null;
        _icon.Dispose();
        _source?.RemoveHook(WndProc);
        _source?.Dispose();
        _source = null;
    }
}
