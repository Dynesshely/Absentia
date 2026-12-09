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

    public event Action? EscapeTriggered;

    public bool IsActive => _active;
    public bool IsHardMode => _hardMode;

    public void Activate(IReadOnlyList<EscapeInput> sequence, bool hardMode = false)
    {
        if (_active)
            return;

        if (hardMode)
        {
            if (NativeMethods.BlockInput(true))
            {
                _hardMode = true;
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
            NativeMethods.BlockInput(false);
            _hardMode = false;
        }

        _hooks.SwallowKeyboard = false;
        _hooks.SwallowMouseButtons = false;

        if (_inputHandler is not null)
            _hooks.Input -= _inputHandler;

        _inputHandler = null;
        _matcher = null;
        _active = false;
        Log.Info("输入拦截已关闭");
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

        Log.Warn("escape 序列命中，转入系统锁屏");
        NativeMethods.LockWorkStation();
        EscapeTriggered?.Invoke();
    }

    public void Dispose()
    {
        Deactivate();
        _hooks.Dispose();
    }
}
