namespace Absentia.Core;

public enum PresenceState
{
    Present,
    Suspect,
    Absent,
    SafeLocked,
    Paused,
    Degraded,
}

/// <summary>
/// 在场状态机。M0 只定义状态与事件通道，完整转移逻辑（含 T_leave / T_grace / 失败计数）
/// 在 M1 实现，见技术方案 v1.0 §6。
/// </summary>
public sealed class PresenceStateMachine
{
    public PresenceState State { get; private set; } = PresenceState.Present;

    public event EventHandler<PresenceState>? StateChanged;

    public void Transition(PresenceState next)
    {
        if (next == State)
            return;

        State = next;
        StateChanged?.Invoke(this, next);
    }
}
