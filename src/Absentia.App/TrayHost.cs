using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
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

    public event Action? OpenSettingsRequested;
    public event Action? PauseRequested;
    public event Action? ResumeRequested;
    public event Action? EnrollRequested;
    public event Action? ExitRequested;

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

        _icon.Add(_source.Handle, "Absentia · 主人不在时自动锁屏");
        _icon.LeftDoubleClick += () => OpenSettingsRequested?.Invoke();
        _icon.RightClick += ShowMenu;
        Log.Info("托盘已创建");
    }

    public void SetState(string tip) => _icon.UpdateTooltip(tip);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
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

        menu.Items.Add(CreateItem("打开设置", () => OpenSettingsRequested?.Invoke()));
        menu.Items.Add(CreateItem("重新录入人脸", () => EnrollRequested?.Invoke()));
        menu.Items.Add(CreateDivider());
        menu.Items.Add(CreateItem("暂停 30 分钟", () => PauseRequested?.Invoke()));
        menu.Items.Add(CreateItem("从暂停恢复", () => ResumeRequested?.Invoke()));
        menu.Items.Add(CreateDivider());
        menu.Items.Add(CreateItem("退出 Absentia", () => ExitRequested?.Invoke()));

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

    private static MenuItem CreateItem(string header, Action action)
    {
        var item = new MenuItem
        {
            Header = header,
            Margin = new Thickness(6, 0, 6, 0),
        };

        item.Click += (_, _) => action();
        return item;
    }

    public void Dispose()
    {
        _icon.Dispose();
        _source?.RemoveHook(WndProc);
        _source?.Dispose();
        _source = null;
    }
}
