namespace Absentia.Core;

/// <summary>
/// App → Supervisor 的心跳上报只能重发 Supervisor 真正持有的 wire 状态。
/// SafeLocked 期间状态机停在 SafeLocked，但 OnObservation 识别到主人时会单独上报
/// present；因此心跳必须在最近观测到主人时重发 Present，而不是重发 _state.State
/// （否则 1s 心跳会把 present 覆盖回 absent，CP 永远等不到完整的解锁窗口）。
/// </summary>
public static class SupervisorReportState
{
    /// <summary>主人最后一次上报 present 后，心跳最多续多久；抓帧/识别线程停摆后必须回落。</summary>
    public const long SafeLockedOwnerFreshMs = 4000;

    public static PresenceState Resolve(
        PresenceState state,
        bool safeLockedOwnerReported,
        long ownerSeenTick,
        long nowTick)
    {
        if (state != PresenceState.SafeLocked || !safeLockedOwnerReported)
            return state;
        if (ownerSeenTick == 0 || nowTick < ownerSeenTick)
            return state;
        return nowTick - ownerSeenTick <= SafeLockedOwnerFreshMs
            ? PresenceState.Present
            : state;
    }
}