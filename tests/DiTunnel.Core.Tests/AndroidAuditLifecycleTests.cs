using DiTunnel.Core.Connection;

namespace DiTunnel.Core.Tests;

public sealed class AndroidAuditLifecycleTests
{
    [Theory]
    [InlineData(VpnConnectionState.Disconnected)]
    [InlineData(VpnConnectionState.Connecting)]
    [InlineData(VpnConnectionState.Connected)]
    [InlineData(VpnConnectionState.Reconnecting)]
    [InlineData(VpnConnectionState.Disconnecting)]
    [InlineData(VpnConnectionState.Error)]
    public void NotificationDisconnectNeverBecomesToggle(VpnConnectionState state)
    {
        Assert.True(AndroidControlActions.ShouldDisconnectBeforeGate(AndroidControlActions.Disconnect, state));
        Assert.Equal(state is VpnConnectionState.Connecting or VpnConnectionState.Reconnecting,
            AndroidControlActions.ShouldDisconnectBeforeGate(AndroidControlActions.Toggle, state));
        Assert.False(AndroidControlActions.ShouldDisconnectBeforeGate("unknown", state));
    }

    [Theory]
    [InlineData(null, 42, 42, true)]
    [InlineData("internal-request", 42, 42, false)]
    [InlineData(null, 41, 42, false)]
    [InlineData(null, 0, 0, false)]
    public void OnlyCurrentUnsolicitedStopCancelsController(string? requestId, int reportingPid, int currentPid, bool expected) =>
        Assert.Equal(expected, AndroidControlActions.IsCurrentExternalStop(requestId, reportingPid, currentPid));

    [Fact]
    public void LateCallbackCleanupDoesNotUnregisterNewLease()
    {
        var lease = new AndroidCallbackLease<object>();
        var first = new object();
        var second = new object();
        var registrations = 0;
        var cleanups = 0;
        void Register(object _) => registrations++;
        bool Cleanup(object _) { cleanups++; return true; }
        Assert.True(lease.TryOpen(first, Register, Cleanup));
        Assert.True(lease.Close(first, Cleanup));
        Assert.True(lease.TryOpen(second, Register, Cleanup));
        Assert.True(lease.Close(first, Cleanup));
        Assert.Equal(1, cleanups);
        Assert.True(lease.Close(second, Cleanup));
        Assert.Equal(2, registrations);
        Assert.Equal(2, cleanups);
    }

    [Fact]
    public void FailedRegistrationWithFailedCleanupRequiresFreshProcess()
    {
        var lease = new AndroidCallbackLease<object>();
        var owner = new object();
        Assert.False(lease.TryOpen(owner, _ => throw new InvalidOperationException(), _ => false));
        Assert.Throws<InvalidOperationException>(() => lease.TryOpen(new object(), _ => { }, _ => true));
        Assert.False(lease.Close(owner, _ => true));
        Assert.Throws<InvalidOperationException>(() => lease.TryOpen(new object(), _ => { }, _ => true));
    }

    [Fact]
    public void FailedRegistrationWithVerifiedCleanupLeavesNoActiveOwner()
    {
        var lease = new AndroidCallbackLease<object>();
        var first = new object();
        var second = new object();
        var cleaned = false;
        Assert.False(lease.TryOpen(first, _ => throw new InvalidOperationException(), _ => { cleaned = true; return true; }));
        Assert.True(cleaned);
        Assert.True(lease.TryOpen(second, _ => { }, _ => true));
        Assert.True(lease.Close(second, _ => true));
    }
}
