using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using Absentia.Core;
using Absentia.Interop;

namespace Absentia.App;

/// <summary>托盘图标 + 自绘右键菜单（决策记录 Q11）。</summary>
public sealed class TrayHost : IDisposable
{
    private HwndSource? _source;
    private readonly TrayIcon _icon = new();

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
            _icon.HandleMessage(lParam);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        var menu = new ContextMenu
        {
            Placement = PlacementMode.MousePoint,
            StaysOpen = false,
        };

        menu.Items.Add(CreateItem("打开设置", () => OpenSettingsRequested?.Invoke()));
        menu.Items.Add(CreateItem("重新录入人脸", () => EnrollRequested?.Invoke()));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateItem("暂停 30 分钟", () => PauseRequested?.Invoke()));
        menu.Items.Add(CreateItem("从暂停恢复", () => ResumeRequested?.Invoke()));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateItem("退出 Absentia", () => ExitRequested?.Invoke()));

        menu.IsOpen = true;
    }

    private static MenuItem CreateItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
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
