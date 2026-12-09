using Absentia.Core;

namespace Absentia.Core.Tests;

public class PresenceStateMachineTests
{
    private static Settings FastSettings() => new()
    {
        Detection = { LeaveTimeoutSec = 10, ReturnGraceSec = 1.5, InputGraceMaxSec = 120 },
    };

    private static FaceObservation Owner() => new(true, true, 0.9, 1);
    private static FaceObservation Stranger() => new(true, false, 0.2, 1);
    private static FaceObservation Nobody() => new(false, false, 0, 0);

    [Fact]
    public void Starts_present()
    {
        var sm = new PresenceStateMachine(FastSettings());
        sm.Start(DateTime.UtcNow);
        Assert.Equal(PresenceState.Present, sm.State);
    }

    [Fact]
    public void No_face_for_leave_timeout_goes_absent()
    {
        var sm = new PresenceStateMachine(FastSettings());
        var t = DateTime.UtcNow;
        sm.Start(t);

        // 无人脸，键盘也在闲置（idle 大），10 秒后应缺席
        for (var s = 1; s <= 11; s++)
            sm.Update(Nobody(), 999, t.AddSeconds(s));

        Assert.Equal(PresenceState.Absent, sm.State);
    }

    [Fact]
    public void Recent_input_only_delays_until_cap()
    {
        var settings = FastSettings();
        settings.Detection.InputGraceMaxSec = 120;
        var sm = new PresenceStateMachine(settings);
        var t = DateTime.UtcNow;
        sm.Start(t);

        // 键鼠一直在动（idle=0），应先进入 Suspect 而不是 Absent
        for (var s = 1; s <= 20; s++)
            sm.Update(Nobody(), 0, t.AddSeconds(s));

        Assert.Equal(PresenceState.Suspect, sm.State);
    }

    [Fact]
    public void Owner_return_restores_present_after_grace()
    {
        var sm = new PresenceStateMachine(FastSettings());
        var t = DateTime.UtcNow;
        sm.Start(t);

        for (var s = 1; s <= 11; s++)
            sm.Update(Nobody(), 999, t.AddSeconds(s));
        Assert.Equal(PresenceState.Absent, sm.State);

        sm.Update(Owner(), 0, t.AddSeconds(12));
        sm.Update(Owner(), 0, t.AddSeconds(14)); // 超过 1.5s grace

        Assert.Equal(PresenceState.Present, sm.State);
    }

    [Fact]
    public void Stranger_does_not_refresh_last_face()
    {
        var sm = new PresenceStateMachine(FastSettings());
        var t = DateTime.UtcNow;
        sm.Start(t);

        // 一直是陌生人的脸：虽然 HasAnyFace=true，也不该算在场
        for (var s = 1; s <= 11; s++)
            sm.Update(Stranger(), 999, t.AddSeconds(s));

        Assert.Equal(PresenceState.Absent, sm.State);
    }

    [Fact]
    public void Pause_then_expiry_restores_present()
    {
        var settings = FastSettings();
        settings.Pause.DefaultMinutes = 1;
        var sm = new PresenceStateMachine(settings);
        var t = DateTime.UtcNow;
        sm.Start(t);

        sm.Pause(t);
        Assert.Equal(PresenceState.Paused, sm.State);

        sm.Update(Nobody(), 999, t.AddSeconds(30));
        Assert.Equal(PresenceState.Paused, sm.State);

        sm.Update(Nobody(), 999, t.AddSeconds(61));
        Assert.Equal(PresenceState.Present, sm.State);
    }

    [Fact]
    public void Degraded_ignores_updates()
    {
        var sm = new PresenceStateMachine(FastSettings());
        var t = DateTime.UtcNow;
        sm.Start(t);
        sm.MarkDegraded();

        for (var s = 1; s <= 30; s++)
            sm.Update(Nobody(), 999, t.AddSeconds(s));

        Assert.Equal(PresenceState.Degraded, sm.State);
    }
}
