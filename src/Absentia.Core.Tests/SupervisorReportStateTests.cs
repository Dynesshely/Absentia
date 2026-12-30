using Absentia.Core;

namespace Absentia.Core.Tests;

public class SupervisorReportStateTests
{
    [Fact]
    public void Heartbeat_repeats_present_while_safelocked_owner_is_fresh()
    {
        Assert.Equal(PresenceState.Present, SupervisorReportState.Resolve(
            PresenceState.SafeLocked, safeLockedOwnerReported: true,
            ownerSeenTick: 10_000, nowTick: 13_000));
    }

    [Fact]
    public void Heartbeat_falls_back_to_safelocked_when_owner_is_stale()
    {
        Assert.Equal(PresenceState.SafeLocked, SupervisorReportState.Resolve(
            PresenceState.SafeLocked, safeLockedOwnerReported: true,
            ownerSeenTick: 10_000, nowTick: 14_001));
    }

    [Fact]
    public void No_owner_report_keeps_safelocked()
    {
        Assert.Equal(PresenceState.SafeLocked, SupervisorReportState.Resolve(
            PresenceState.SafeLocked, safeLockedOwnerReported: false,
            ownerSeenTick: 10_000, nowTick: 10_100));
    }

    [Theory]
    [InlineData(PresenceState.Present)]
    [InlineData(PresenceState.Absent)]
    [InlineData(PresenceState.Suspect)]
    [InlineData(PresenceState.Paused)]
    [InlineData(PresenceState.Degraded)]
    public void Other_states_pass_through(PresenceState state)
    {
        Assert.Equal(state, SupervisorReportState.Resolve(state, true, 10_000, 10_100));
    }
}