using System.Runtime.InteropServices;

namespace Absentia.Interop;

/// <summary>托盘图标（Shell_NotifyIcon），不依赖 WinForms。事件在调用 <see cref="HandleMessage"/> 的线程上触发。</summary>
public sealed class TrayIcon : IDisposable
{
    private NOTIFYICONDATA _data;
    private IntPtr _hIcon;
    private IntPtr _hwnd;
    private bool _added;

    public event Action? LeftDoubleClick;
    public event Action? RightClick;

    public bool IsAdded => _added;

    public void Add(IntPtr hwnd, string tooltip)
    {
        if (_added) return;

        _hwnd = hwnd;
        // 图标句柄只加载一次：重新注册（Explorer 重启）时复用同一个 HICON，不重复 Load 也不泄漏。
        if (_hIcon == IntPtr.Zero)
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

    /// <summary>
    /// Explorer 崩溃重启后，通知区里由它托管的图标全部消失（图标属于 Explorer 的通知区），
    /// 但我们的窗口还在、<see cref="_added"/> 仍然是 true，所以 Add() 不会做任何事 —— 这就是
    /// 「程序还在跑、托盘图标却没了」的原因。
    /// <para>
    /// Explorer 初始化完任务栏后会向所有顶层窗口广播 <c>TaskbarCreated</c> 消息。
    /// 收到后调用这里：复位 _added 并用同一份 NOTIFYICONDATA（同一个 hWnd / uID / HICON / 当前 tooltip）
    /// 重新 NIM_ADD。纯事件驱动，没有定时器也没有轮询，Explorer 不重启就一行都不执行。
    /// </para>
    /// </summary>
    public void ReAdd()
    {
        if (_hwnd == IntPtr.Zero) return;

        _data.hWnd = _hwnd;
        _data.uID = 1;
        _data.uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP;
        _data.uCallbackMessage = NativeMethods.WM_TRAYICON;
        _data.hIcon = _hIcon;

        _added = NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_ADD, ref _data);
        if (_added) return;

        // 极少数竞态下（重复广播 / 通知区还没清干净）旧条目仍存在，NIM_ADD 会失败；
        // 这时用 NIM_MODIFY 原地刷新一次，成功就说明图标还在托盘上。
        _added = NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_MODIFY, ref _data);
    }

    public void UpdateTooltip(string tooltip)
    {
        if (!_added) return;
        _data.szTip = tooltip;
        _data.uFlags = NativeMethods.NIF_TIP;
        var ok = NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_MODIFY, ref _data);
        _data.uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP;
        // 修改失败了说明图标已经不在（比如漏掉了 Explorer 重启的广播）→ 顺手补回。
        // SetState 只在状态切换时调用，不是轮询。
        if (!ok) ReAdd();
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
