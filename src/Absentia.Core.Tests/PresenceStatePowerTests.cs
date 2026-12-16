using Absentia.Core;

namespace Absentia.Core.Tests;

/// <summary>睡眠 / 唤醒相关的状态机语义（02-laptop §0.1、G1、G4 的纯逻辑部分）。</summary>
public class PresenceStatePowerTests
{
    private static readonly DateTime T = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    private static Settings FastSettings() => new()
    {
        Detection = { LeaveTimeoutSec = 10, ReturnGraceSec = 1.5, InputGraceMaxSec = 120 },
        Pause = { DefaultMinutes = 1 },
    };

    private static FaceObservation Owner() => new(true, true, 0.9, 1);
    private static FaceObservation Stranger() => new(true, false, 0.2, 1);
    private static FaceObservation Nobody() => new(false, false, 0, 0);

    [Fact]
    public void Suspend_from_present_goes_suspect_and_ignores_updates()
    {
        var sm = new PresenceStateMachine(FastSettings());
        sm.Start(T);

        sm.OnPowerSuspend(T.AddSeconds(1));

        Assert.Equal(PresenceState.Suspect, sm.State);
        Assert.True(sm.IsPowerSuspended);

        // 睡眠期间即使有旧线程递来的「无人脸」，也不能计时 / 转 Absent
        sm.Update(Nobody(), 999, T.AddHours(3));
        Assert.Equal(PresenceState.Suspect, sm.State);
    }

    [Fact]
    public void Resume_resets_time_bases_so_stale_timestamp_does_not_lock()
    {
        var sm = new PresenceStateMachine(FastSettings());
        var resume = T.AddHours(2);
        sm.Start(T);
        sm.OnPowerSuspend(T.AddSeconds(1));

        sm.OnPowerResume(resume);

        Assert.Equal(PresenceState.Suspect, sm.State);
        Assert.False(sm.IsPowerSuspended);

        // 刚醒 1 秒：旧时间戳（2 小时前）不能让 noFaceSec 直接超过 LeaveTimeoutSec
        sm.Update(Nobody(), 999, resume.AddSeconds(1));
        Assert.Equal(PresenceState.Suspect, sm.State);

        // 从 resume 起完整等满 LeaveTimeoutSec 才允许判缺席
        sm.Update(Nobody(), 999, resume.AddSeconds(11));
        Assert.Equal(PresenceState.Absent, sm.State);
    }

    [Fact]
    public void Resume_does_not_go_present_until_fresh_owner_face_for_grace()
    {
        var sm = new PresenceStateMachine(FastSettings());
        var resume = T.AddHours(1);
        sm.Start(T);
        sm.OnPowerSuspend(T.AddSeconds(1));
        sm.OnPowerResume(resume);

        Assert.Equal(PresenceState.Suspect, sm.State);

        sm.Update(Owner(), 0, resume.AddSeconds(0.5));
        Assert.Equal(PresenceState.Suspect, sm.State);

        sm.Update(Owner(), 0, resume.AddSeconds(2.1));
        Assert.Equal(PresenceState.Present, sm.State);
    }

    [Fact]
    public void Resume_from_absent_keeps_absent_and_still_needs_owner_grace()
    {
        var sm = new PresenceStateMachine(FastSettings());
        sm.Start(T);
        for (var s = 1; s <= 11; s++)
            sm.Update(Nobody(), 999, T.AddSeconds(s));
        Assert.Equal(PresenceState.Absent, sm.State);

        sm.OnPowerSuspend(T.AddSeconds(12));
        Assert.Equal(PresenceState.Absent, sm.State);

        sm.OnPowerResume(T.AddHours(2));
        Assert.Equal(PresenceState.Absent, sm.State);

        sm.Update(Owner(), 0, T.AddHours(2).AddSeconds(1));
        Assert.Equal(PresenceState.Absent, sm.State);

        sm.Update(Owner(), 0, T.AddHours(2).AddSeconds(3));
        Assert.Equal(PresenceState.Present, sm.State);
    }

    [Fact]
    public void Suspend_keeps_paused_and_wall_clock_expiry_still_applies()
    {
        var sm = new PresenceStateMachine(FastSettings());
        sm.Start(T);
        sm.Pause(T);

        sm.OnPowerSuspend(T.AddSeconds(10));
        Assert.Equal(PresenceState.Paused, sm.State);

        sm.OnPowerResume(T.AddHours(1));
        Assert.Equal(PresenceState.Paused, sm.State);

        // Paused 的到期时间按墙钟走：睡了 1 小时早就过期
        sm.Update(Nobody(), 999, T.AddHours(1));
        Assert.Equal(PresenceState.Present, sm.State);
    }

    [Fact]
    public void Suspend_and_resume_keep_safe_locked()
    {
        var sm = new PresenceStateMachine(FastSettings());
        sm.Start(T);
        sm.MarkSystemLocked();

        sm.OnPowerSuspend(T.AddSeconds(1));
        sm.OnPowerResume(T.AddHours(1));
        Assert.Equal(PresenceState.SafeLocked, sm.State);

        sm.Update(Owner(), 0, T.AddHours(2));
        Assert.Equal(PresenceState.SafeLocked, sm.State);
    }

    [Fact]
    public void Suspend_and_resume_keep_degraded()
    {
        var sm = new PresenceStateMachine(FastSettings());
        sm.Start(T);
        sm.MarkDegraded();

        sm.OnPowerSuspend(T.AddSeconds(1));
        sm.OnPowerResume(T.AddHours(1));

        Assert.Equal(PresenceState.Degraded, sm.State);
    }

    [Fact]
    public void Resume_resets_fail_streak_and_strangers_still_count_afterwards()
    {
        var settings = FastSettings();
        settings.Lock.OnFaceFailTimes = 0;   // 本用例只看计数，不触发锁屏事件
        var sm = new PresenceStateMachine(settings);
        sm.Start(T);

        sm.Update(Stranger(), 999, T.AddSeconds(1));
        Assert.Equal(1, sm.FailStreak);

        var resume = T.AddHours(1);
        sm.OnPowerSuspend(T.AddSeconds(2));
        sm.OnPowerResume(resume);
        Assert.Equal(0, sm.FailStreak);

        sm.Update(Stranger(), 999, resume.AddSeconds(1));
        Assert.Equal(1, sm.FailStreak);
    }

    [Fact]
    public void Resume_without_suspend_also_normalizes_present_to_suspect()
    {
        var sm = new PresenceStateMachine(FastSettings());
        sm.Start(T);

        sm.OnPowerResume(T.AddHours(1));

        Assert.Equal(PresenceState.Suspect, sm.State);
        Assert.False(sm.IsPowerSuspended);
    }
}
