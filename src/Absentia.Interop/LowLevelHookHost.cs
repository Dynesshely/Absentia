using System.Threading;

namespace Absentia.Interop;

public enum MouseButton
{
    Left = 1,
    Right = 2,
    Middle = 3,
    X1 = 4,
    X2 = 5,
    Wheel = 6,
    WheelDown = 7,
}

public readonly record struct InputEvent(bool IsDown, bool IsMouse, int Code);

/// <summary>
/// 低级键盘 / 鼠标钩子的宿主。钩子必须在带消息循环的独立线程上安装，
/// 且回调必须 O(1) 返回 —— 系统 <c>LowLevelHooksTimeout</c> 默认 ~300ms，超时即漏输入。
/// </summary>
public sealed class LowLevelHookHost : IDisposable
{
    private readonly NativeMethods.LowLevelHookProc _keyboardProc; // 持有委托引用，防止被 GC 回收
    private readonly NativeMethods.LowLevelHookProc _mouseProc;
    private readonly ManualResetEventSlim _ready = new(false);

    private Thread? _thread;
    private uint _threadId;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;

    /// <summary>每次输入都会触发（在钩子线程上，必须极快返回）。</summary>
    public event Action<InputEvent>? Input;

    /// <summary>当且仅当返回 true 时该输入被吞掉。</summary>
    public volatile bool SwallowKeyboard;
    public volatile bool SwallowMouseButtons;

    public LowLevelHookHost()
    {
        _keyboardProc = KeyboardProc;
        _mouseProc = MouseProc;
    }

    public bool IsRunning => _thread is { IsAlive: true } && _keyboardHook != IntPtr.Zero;

    public void Start()
    {
        if (_thread is { IsAlive: true })
            return;

        _ready.Reset();
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "Absentia.InputHook",
            Priority = ThreadPriority.Highest,
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    private void ThreadMain()
    {
        _threadId = NativeMethods.GetCurrentThreadId();
        var module = NativeMethods.GetModuleHandle(null);

        _keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, module, 0);
        _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, module, 0);
        _ready.Set();

        while (NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessage(ref msg);
        }
    }

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = System.Runtime.InteropServices.Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var message = (int)wParam;
            var isDown = message is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN;
            try
            {
                Input?.Invoke(new InputEvent(isDown, false, (int)info.vkCode));
            }
            catch
            {
                // 回调绝不能抛异常到系统层
            }

            if (SwallowKeyboard)
                return new IntPtr(1);
        }

        return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var message = (int)wParam;
            var isDown = message is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_RBUTTONDOWN
                or NativeMethods.WM_MBUTTONDOWN or NativeMethods.WM_XBUTTONDOWN;
            var isMouseButton = message is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_LBUTTONUP
                or NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_RBUTTONUP
                or NativeMethods.WM_MBUTTONDOWN or NativeMethods.WM_MBUTTONUP
                or NativeMethods.WM_MOUSEWHEEL or NativeMethods.WM_XBUTTONDOWN;

            if (isMouseButton)
            {
                var code = message switch
                {
                    NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_LBUTTONUP => (int)MouseButton.Left,
                    NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_RBUTTONUP => (int)MouseButton.Right,
                    NativeMethods.WM_MBUTTONDOWN or NativeMethods.WM_MBUTTONUP => (int)MouseButton.Middle,
                    NativeMethods.WM_XBUTTONDOWN => (int)MouseButton.X1,
                    _ => (int)MouseButton.Wheel,
                };

                try
                {
                    Input?.Invoke(new InputEvent(isDown, true, code));
                }
                catch
                {
                }

                if (SwallowMouseButtons)
                    return new IntPtr(1);
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        SwallowKeyboard = false;
        SwallowMouseButtons = false;

        if (_threadId != 0)
            NativeMethods.PostThreadMessage(_threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);

        _thread?.Join(TimeSpan.FromSeconds(2));

        if (_keyboardHook != IntPtr.Zero)
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
        if (_mouseHook != IntPtr.Zero)
            NativeMethods.UnhookWindowsHookEx(_mouseHook);

        _keyboardHook = IntPtr.Zero;
        _mouseHook = IntPtr.Zero;
        _ready.Dispose();
    }
}
