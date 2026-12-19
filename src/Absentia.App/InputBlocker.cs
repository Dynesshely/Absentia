using System.Runtime.InteropServices;
using System.Windows.Interop;
using Absentia.Core;
using Absentia.Interop;

namespace Absentia.App;

/// <summary>
/// 遮罩期间吞掉全部键鼠并检测 escape 序列。
/// 默认 hook 模式：可阻断、可检测序列、不需要管理员。
/// 可选 blockInput 硬模式：系统级阻断（需管理员），但钩子收不到事件，escape 序列随之失效。
/// </summary>
public sealed class InputBlocker : IDisposable
{
    private readonly LowLevelHookHost _hooks = new();
    private EscapeSequenceMatcher? _matcher;
    private Action<InputEvent>? _inputHandler;
    private volatile bool _active;
    private bool _hardMode;
    private volatile bool _lockOnEscape = true;

    // BlockInput 只有调用它的线程能解除（MS 文档）。记录所属线程，跨线程解不了的请求
    // 只能投递到该线程自己的隐藏窗口上，让它自己调 BlockInput(false)。
    private uint _hardModeOwnerThreadId;
    private HwndSource? _unblockSource;

    public event Action? EscapeTriggered;

    public bool IsActive => _active;
    public bool IsHardMode => _hardMode;

    public void Activate(IReadOnlyList<EscapeInput> sequence, bool hardMode = false, bool lockOnEscape = true)
    {
        if (_active)
            return;

        _lockOnEscape = lockOnEscape;

        if (hardMode)
        {
            if (NativeMethods.BlockInput(true))
            {
                _hardMode = true;
                _hardModeOwnerThreadId = NativeMethods.GetCurrentThreadId();
                EnsureUnblockWindow();
                _active = true;
                Log.Warn("输入拦截已启用（硬模式）：键鼠被系统级阻断，escape 序列不可用，只能 Ctrl+Alt+Del");
                return;
            }

            Log.Warn("BlockInput 失败（需要管理员权限），回退到钩子模式");
        }

        _matcher = new EscapeSequenceMatcher(sequence);
        _inputHandler = OnInput;
        _hooks.Input += _inputHandler;
        _hooks.Start();
        _hooks.SwallowKeyboard = true;
        _hooks.SwallowMouseButtons = true;
        _active = true;
        Log.Info("输入拦截已启用（钩子模式）");
    }

    public void Deactivate()
    {
        if (!_active)
            return;

        if (_hardMode)
        {
            if (NativeMethods.GetCurrentThreadId() != _hardModeOwnerThreadId)
            {
                // 看门狗 / 紧急撤销可能在别的线程：直接 BlockInput(false) 会失败，
                // 但绝不能不成功还把 _hardMode 置回 false（假装已解除）。请所属线程自己解。
                RequestOwnerThreadUnblock();
                return;
            }

            if (!NativeMethods.BlockInput(false))
            {
                Log.Error("输入拦截硬模式：BlockInput(false) 失败，保留标志不假装已解除（Win32 "
                    + Marshal.GetLastWin32Error() + "）");
                return;
            }

            _hardMode = false;
            _hardModeOwnerThreadId = 0;
        }

        _hooks.SwallowKeyboard = false;
        _hooks.SwallowMouseButtons = false;

        if (_inputHandler is not null)
            _hooks.Input -= _inputHandler;

        _inputHandler = null;
        _matcher = null;
        _active = false;
        _lockOnEscape = true;
        Log.Info("输入拦截已关闭");
    }

    /// <summary>
    /// 在所属线程上建一个 message-only 窗口，只用来接收「请解除 BlockInput」的窗口消息。
    /// 不用 PostThreadMessage：线程消息没有窗口，WPF 的 Dispatcher 不会把它交给 HwndSource 钩子。
    /// </summary>
    private void EnsureUnblockWindow()
    {
        if (_unblockSource is not null)
            return;

        try
        {
            var parameters = new HwndSourceParameters("Absentia.InputBlocker")
            {
                WindowStyle = 0,
                ExtendedWindowStyle = 0,
                ParentWindow = NativeMethods.HWND_MESSAGE,
                Width = 0,
                Height = 0,
            };
            _unblockSource = new HwndSource(parameters);
            _unblockSource.AddHook(OnUnblockMessage);
        }
        catch (Exception ex)
        {
            Log.Warn("创建硬模式解除窗口失败，看门狗将依赖锁屏 + 进程退出清理：" + ex.Message);
            _unblockSource = null;
        }
    }

    private void RequestOwnerThreadUnblock()
    {
        var posted = false;
        try
        {
            if (_unblockSource is not null)
                posted = NativeMethods.PostMessage(_unblockSource.Handle, (uint)NativeMethods.WM_APP_INPUT_UNBLOCK, IntPtr.Zero, IntPtr.Zero);
            if (!posted)
                posted = NativeMethods.PostThreadMessage(_hardModeOwnerThreadId, (uint)NativeMethods.WM_APP_INPUT_UNBLOCK, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log.Warn("请求所属线程解除硬模式失败：" + ex.Message);
        }

        if (posted)
            Log.Warn("输入拦截硬模式：跨线程不能直接解除，已请求所属线程解除");
        else
            Log.Warn("输入拦截硬模式：无法请求所属线程解除，保留标志不假装已解除");
    }

    private IntPtr OnUnblockMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_APP_INPUT_UNBLOCK)
            return IntPtr.Zero;

        handled = true;
        if (_hardMode && NativeMethods.GetCurrentThreadId() == _hardModeOwnerThreadId)
        {
            // 回到所属线程，这时 BlockInput(false) 才真的有效
            Deactivate();
        }
        return IntPtr.Zero;
    }

    private void OnInput(InputEvent e)
    {
        var matcher = _matcher;
        if (matcher is null)
            return;

        var input = e.IsMouse ? EscapeInput.Mouse(e.Code) : EscapeInput.Key(e.Code);

        if (!e.IsDown)
        {
            matcher.OnUp(input);
            return;
        }

        if (!matcher.OnDown(input))
            return;

        if (_lockOnEscape)
        {
            Log.Warn("escape 序列命中，转入系统锁屏");
            NativeMethods.LockWorkStation();
        }
        else
        {
            Log.Info("escape 序列命中（预览：只通知退出，不进入系统锁屏）");
        }
        EscapeTriggered?.Invoke();
    }

    public void Dispose()
    {
        Deactivate();
        _hooks.Dispose();

        try
        {
            _unblockSource?.RemoveHook(OnUnblockMessage);
            _unblockSource?.Dispose();
        }
        catch
        {
        }
        _unblockSource = null;
    }
}
