using System.Runtime.InteropServices;

namespace Absentia.Interop;

/// <summary>托盘图标（Shell_NotifyIcon），不依赖 WinForms。事件在调用 <see cref="HandleMessage"/> 的线程上触发。</summary>
public sealed class TrayIcon : IDisposable
{
    private NOTIFYICONDATA _data;
    private IntPtr _hIcon;
    private bool _added;

    public event Action? LeftDoubleClick;
    public event Action? RightClick;

    public bool IsAdded => _added;

    public void Add(IntPtr hwnd, string tooltip)
    {
        if (_added) return;

        _hIcon = LoadAppIcon();
        _data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = hwnd,
            uID = 1,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = NativeMethods.WM_TRAYICON,
            hIcon = _hIcon,
            szTip = tooltip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };

        _added = NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_ADD, ref _data);
    }

    public void UpdateTooltip(string tooltip)
    {
        if (!_added) return;
        _data.szTip = tooltip;
        _data.uFlags = NativeMethods.NIF_TIP;
        NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_MODIFY, ref _data);
        _data.uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP;
    }

    /// <summary>在窗口过程里把 WM_TRAYICON 转进来。</summary>
    public void HandleMessage(IntPtr lParam)
    {
        var msg = (int)lParam.ToInt64();
        if (msg == NativeMethods.WM_LBUTTONDBLCLK)
            LeftDoubleClick?.Invoke();
        else if (msg == NativeMethods.WM_RBUTTONUP)
            RightClick?.Invoke();
    }

    private static IntPtr LoadAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath ?? string.Empty;
            var small = new IntPtr[1];
            if (!string.IsNullOrEmpty(exe)
                && NativeMethods.ExtractIconEx(exe, 0, null!, small, 1) > 0
                && small[0] != IntPtr.Zero)
            {
                return small[0];
            }
        }
        catch
        {
            // 退化为无图标
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_added)
        {
            NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_DELETE, ref _data);
            _added = false;
        }

        if (_hIcon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
    }
}
