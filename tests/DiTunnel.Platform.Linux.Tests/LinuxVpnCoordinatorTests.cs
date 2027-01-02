using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;
using DiTunnel.Platform.Linux.Network;

namespace DiTunnel.Platform.Linux.Tests;

public sealed class LinuxVpnCoordinatorTests
{
    private static readonly ImportedProfile Profile = new("Synthetic", "VLESS", "unused");
    private static Task<bool> Allow(CancellationToken _) => Task.FromResult(true);

    [Fact]
    public async Task Active_probe_is_scoped_to_owner_and_cancelled_on_disconnect()
    {
        var session = new Session();
        await using var host = new LinuxVpnCoordinator(() => session);
        var id = Guid.NewGuid();
        await host.ConnectAsync(":1.1", id, Profile, Allow);
        Assert.True((await host.ProbeActiveTunnelAsync(":1.2", id, default)).IsDeferred);
        Assert.True((await host.ProbeActiveTunnelAsync(":1.1", Guid.NewGuid(), default)).IsDeferred);
        Assert.False(session.Probing.Task.IsCompleted);
        var pending = host.ProbeActiveTunnelAsync(":1.1", id, default);
        await session.Probing.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True((await host.ProbeActiveTunnelAsync(":1.1", id, default)).IsDeferred);
        await host.DisconnectAsync(":1.1", id);
        Assert.True((await pending.WaitAsync(TimeSpan.FromSeconds(2))).IsDeferred);
        Assert.True((await host.ProbeActiveTunnelAsync(":1.1", id, default)).IsDeferred);
    }

    [Fact]
    public async Task Protected_switch_prepares_before_teardown_and_never_releases_old_firewall()
    {
        var old = new Session { Protected = true };
        var next = new Session { Protected = true };
        var sessions = new Queue<Session>([old, next]);
        await using var host = new LinuxVpnCoordinator(() => sessions.Dequeue());
        var id = Guid.NewGuid();
        await host.ConnectAsync(":1.1", id, Profile, Allow);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.SwitchAsync(":1.2", id, Profile, Allow, LinuxVpnPolicy.Default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.SwitchAsync(":1.1", id, Profile, _ => Task.FromResult(false), LinuxVpnPolicy.Default));
        Assert.Equal(0, old.Cleanups);
        await host.SwitchAsync(":1.1", id, Profile, Allow, LinuxVpnPolicy.Default);
        Assert.True(old.Prepared);
        Assert.True(old.Protected);
        Assert.Equal(0, old.Releases);
        Assert.True(host.ProtectionActive);
        Assert.Equal(VpnConnectionState.Connected, host.Status.State);
        await host.DisconnectAsync(":1.1", id);
        Assert.Equal(1, next.Releases);
        Assert.False(host.ProtectionActive);
    }

    [Fact]
    public async Task Owner_loss_cancels_pending_switch_authorization_before_prepare()
    {
        var old = new Session { Protected = true };
        await using var host = new LinuxVpnCoordinator(() => old);
        var id = Guid.NewGuid();
        await host.ConnectAsync(":1.1", id, Profile, Allow);
        var change = host.SwitchAsync(":1.1", id, Profile, async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return true;
        }, LinuxVpnPolicy.Default);
        await host.SenderDisconnectedAsync(":1.1");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => change.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(old.Prepared);
        Assert.True(host.IsIdle);
        Assert.True(host.ProtectionActive);
    }

    [Fact]
    public async Task Owner_loss_during_switch_cleanup_prevents_replacement_and_keeps_protection()
    {
        var old = new Session { Protected = true, HoldCleanup = true };
        var created = 0;
        await using var host = new LinuxVpnCoordinator(() => ++created == 1 ? old : new Session());
        var id = Guid.NewGuid();
        await host.ConnectAsync(":1.1", id, Profile, Allow);
        var change = host.SwitchAsync(":1.1", id, Profile, Allow, LinuxVpnPolicy.Default);
        await old.Cleaning.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var lost = host.SenderDisconnectedAsync(":1.1");
        old.AllowCleanup.SetResult();
        await lost.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => change.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(host.IsIdle);
        Assert.Equal(1, created);
        Assert.True(host.ProtectionActive);
        Assert.Equal(0, old.Releases);
    }

    [Fact]
    public async Task Retained_firewall_survives_denied_retry_and_allows_authorized_reconnect()
    {
        await using var host = new LinuxVpnCoordinator(() => new Session { Protected = true });
        host.RecordRetainedProtection();
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConnectAsync(":1.1", Guid.NewGuid(), Profile, _ => Task.FromResult(false)));
        Assert.True(host.ProtectionActive);
        var id = Guid.NewGuid();
        await host.ConnectAsync(":1.1", id, Profile, Allow);
        Assert.Equal(VpnConnectionState.Connected, host.Status.State);
        await host.DisconnectAsync(":1.1", id);
        Assert.False(host.ProtectionActive);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Cancel_in_retry_pause_releases_only_previously_connected_owner(bool connected, bool explicitDisconnect)
    {
        var initial = new Session { Protected = true, FailStart = !connected };
        var retry = new Session { FailStart = true }; // fails before adopting retained protection
        var sessions = new Queue<Session>([initial, retry]);
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new LinuxVpnCoordinator(() => sessions.Dequeue(), async (_, token) =>
        {
            delayed.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        var id = Guid.NewGuid();
        var connect = host.ConnectAsync(":1.1", id, Profile, Allow);
        if (connected)
        {
            await connect;
            initial.Exited.SetResult();
        }
        await delayed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.DisconnectAsync(":1.2", id));
        if (explicitDisconnect) await host.DisconnectAsync(":1.1", id);
        else await host.SenderDisconnectedAsync(":1.1");
        if (!connected) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        var released = connected && explicitDisconnect;
        Assert.Equal(released ? 1 : 0, initial.Releases);
        Assert.Equal(0, retry.Releases);
        Assert.Equal(!released, host.ProtectionActive);
        Assert.Equal(released ? VpnConnectionState.Disconnected : VpnConnectionState.Error, host.Status.State);
        Assert.True(host.IsIdle);
    }

    [Fact]
    public async Task Disconnect_waits_for_cleanup_and_rejects_other_sender()
    {
        var session = new Session { HoldCleanup = true };
        await using var host = new LinuxVpnCoordinator(() => session);
        var id = Guid.NewGuid();
        await host.ConnectAsync(":1.1", id, Profile, Allow);
        Assert.Equal(VpnConnectionState.Connected, host.Status.State);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.DisconnectAsync(":1.2", id));
        var disconnect = host.DisconnectAsync(":1.1", id);
        await session.Cleaning.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(disconnect.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConnectAsync(":1.2", Guid.NewGuid(), Profile, Allow));
        session.AllowCleanup.SetResult();
        await disconnect;
        Assert.True(host.IsIdle);
        Assert.Equal(VpnConnectionState.Disconnected, host.Status.State);
    }

    [Fact]
    public async Task Cancel_during_authorization_is_reserved_before_first_await()
    {
        var created = false;
        await using var host = new LinuxVpnCoordinator(() => { created = true; return new Session(); });
        var id = Guid.NewGuid();
        var connect = host.ConnectAsync(":1.1", id, Profile, async token => { await Task.Delay(Timeout.Infinite, token); return true; });
        await host.DisconnectAsync(":1.1", id);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        Assert.False(created);
    }

    [Fact]
    public async Task Denied_authorization_never_creates_session()
    {
        await using var host = new LinuxVpnCoordinator(() => throw new Exception("Must not create"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConnectAsync(":1.1", Guid.NewGuid(), Profile, _ => Task.FromResult(false)));
        Assert.True(host.IsIdle);
    }

    [Fact]
    public async Task Failed_cleanup_retains_session_and_authorized_recovery_retries()
    {
        var session = new Session { FailCleanup = true };
        await using var host = new LinuxVpnCoordinator(() => session);
        var id = Guid.NewGuid();
        await host.ConnectAsync(":1.1", id, Profile, Allow);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DisconnectAsync(":1.1", id));
        Assert.False(host.IsIdle);
        Assert.Equal(VpnConnectionState.Error, host.Status.State);
        session.FailCleanup = false;
        await host.RecoverAsync(":1.2", Allow, () => Task.CompletedTask);
        Assert.True(host.IsIdle);
        Assert.Equal(2, session.Cleanups);
    }

    [Fact]
    public async Task Authorized_recovery_does_not_cancel_another_live_owner()
    {
        await using var host = new LinuxVpnCoordinator(() => new Session());
        await host.ConnectAsync(":1.1", Guid.NewGuid(), Profile, Allow);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.RecoverAsync(":1.2", Allow, () => Task.CompletedTask));
        Assert.Equal(VpnConnectionState.Connected, host.Status.State);
        await host.SenderDisconnectedAsync(":1.1");
        Assert.True(host.IsIdle);
    }

    [Fact]
    public async Task Startup_failure_also_rolls_back()
    {
        var session = new Session { FailStart = true };
        await using var host = new LinuxVpnCoordinator(() => session, (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ConnectAsync(":1.1", Guid.NewGuid(), Profile, Allow));
        Assert.Equal(3, session.Cleanups);
        Assert.True(host.IsIdle);
        Assert.Equal(3, host.Status.Probe!.Diagnostics!.Connection!.Attempt);
        Assert.Equal(3, host.Status.Probe.Diagnostics.Connection.Limit);
        Assert.Equal("TUN", host.Status.Probe.Diagnostics.Stage);
        Assert.DoesNotContain("synthetic private endpoint", host.Status.Message);
    }

    [Fact]
    public async Task RetryAuthorizesOnceAwaitsCleanupAndReportsCurrentSuccess()
    {
        var first = new Session { FailStart = true };
        var second = new Session();
        var calls = 0;
        var authorized = 0;
        await using var host = new LinuxVpnCoordinator(() => ++calls == 1 ? first : second, (_, _) => { Assert.Equal(1, first.Cleanups); return Task.CompletedTask; });
        var id = Guid.NewGuid();
        await host.ConnectAsync(":1.1", id, Profile, _ => { authorized++; return Task.FromResult(true); });
        Assert.Equal(1, authorized);
        Assert.Equal(2, calls);
        Assert.Equal(2, host.Status.Probe!.Diagnostics!.Connection!.Attempt);
        Assert.Equal("None", host.Status.Probe.Diagnostics.ErrorType);
        Assert.Contains("1. TUN: Connection", host.Status.Probe.Diagnostics.Connection.History);
        await host.DisconnectAsync(":1.1", id);
    }

    [Fact]
    public async Task OwnedHealthRefreshesDelayWithoutReplacingStartupAttemptReport()
    {
        var session = new Session { CompleteProbe = true };
        await using var host = new LinuxVpnCoordinator(() => session, healthInterval: TimeSpan.FromMilliseconds(10));
        var id = Guid.NewGuid();
        await host.ConnectAsync(":1.1", id, Profile, Allow);
        var startup = host.Status.Probe;
        await session.Probing.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (host.Status.DelayMilliseconds != 222 && DateTime.UtcNow < deadline) await Task.Delay(1);
        Assert.Equal(222, host.Status.DelayMilliseconds);
        Assert.Same(startup, host.Status.Probe);
        await host.DisconnectAsync(":1.1", id);
    }

    [Fact]
    public async Task WarmAwgCheckReusesOnlyOwnersMatchingProfileWithoutNewSession()
    {
        var session = new Session();
        var creates = 0;
        await using var host = new LinuxVpnCoordinator(() => { creates++; return session; });
        var profile = new ImportedProfile("Synthetic", AmneziaWgConfiguration.ProfileKind, "synthetic active configuration");
        var id = Guid.NewGuid();
        await host.ConnectAsync(":1.1", id, profile, Allow);
        Assert.Null(await host.TryProbeActiveProfileAsync(":1.2", profile, ServerProbeMode.Https, default));
        Assert.Null(await host.TryProbeActiveProfileAsync(":1.1", profile with { Content = "different configuration" }, ServerProbeMode.Https, default));
        var result = await host.TryProbeActiveProfileAsync(":1.1", profile, ServerProbeMode.Https, default);
        Assert.Equal(333, result!.Milliseconds);
        Assert.Equal(1, creates);
        Assert.Equal(1, session.ProfileProbes);
        Assert.Equal(0, session.Cleanups);
        await host.DisconnectAsync(":1.1", id);
    }

    [Fact]
    public async Task CancellingWarmProbeWaitsForItsCleanupAndKeepsTheTunnel()
    {
        var session = new Session { HoldProfileProbe = true };
        await using var vpn = new LinuxVpnCoordinator(() => session);
        await using var probes = new LinuxProbeCoordinator(new NeverColdProbe(), vpn.TryProbeActiveProfileAsync);
        var profile = new ImportedProfile("Synthetic", AmneziaWgConfiguration.ProfileKind, "synthetic active configuration");
        var sessionId = Guid.NewGuid();
        await vpn.ConnectAsync(":1.1", sessionId, profile, Allow);
        var probeId = Guid.NewGuid();
        var pending = probes.ProbeAsync(":1.1", probeId, profile, ServerProbeMode.Https, default);
        await session.ProfileStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var cancel = probes.CancelAsync(":1.1", probeId);
        await session.ProfileCleaning.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(cancel.IsCompleted);
        session.AllowProfileCleanup.TrySetResult();
        await cancel.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(VpnConnectionState.Connected, vpn.Status.State);
        Assert.Equal(0, session.Cleanups);
        await vpn.DisconnectAsync(":1.1", sessionId);
    }

    private sealed class NeverColdProbe : IServerProbe
    {
        public Task<ServerProbeResult> ProbeAsync(ImportedProfile profile, CancellationToken cancellationToken = default, ServerProbeMode mode = ServerProbeMode.Fast) => throw new Exception("A warm probe started a cold peer");
    }

    private sealed class Session : ILinuxVpnSession
    {
        public bool HoldCleanup, FailCleanup, FailStart, CompleteProbe, HoldProfileProbe;
        public bool Protected, Prepared;
        public int Releases, ProfileProbes;
        public bool IsProtectionActive => Protected;
        public Task ReleaseProtectionAsync() { Releases++; Protected = false; return Task.CompletedTask; }
        public Task PrepareAsync(ImportedProfile profile, LinuxVpnPolicy policy, CancellationToken token)
        { Assert.Equal(0, Cleanups); Prepared = true; return Task.CompletedTask; }
        public int Cleanups;
        public TaskCompletionSource Cleaning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowCleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Probing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ServerProbeResult> ProbeActiveTunnelAsync(CancellationToken token)
        {
            Probing.TrySetResult();
            if (CompleteProbe) return ProbePolicy.Success(222, "HTTPS", "HTTPS", true, platform: "Linux");
            await Task.Delay(Timeout.Infinite, token);
            return ProbePolicy.ActiveTunnelDeferred("Linux");
        }
        public TaskCompletionSource ProfileStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ProfileCleaning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowProfileCleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ServerProbeResult?> ProbeProfileAsync(ServerProbeMode mode, CancellationToken token)
        {
            ProfileProbes++; ProfileStarted.TrySetResult();
            if (HoldProfileProbe)
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { ProfileCleaning.TrySetResult(); await AllowProfileCleanup.Task; }
            return ProbePolicy.Success(333, "HTTPS", "HTTPS", true, platform: "Linux");
        }
        public Task<ServerProbeResult> VerifyStartupAsync(CancellationToken token) => Task.FromResult(ProbePolicy.Success(500, "HTTPS", "HTTPS", true, platform: "Linux"));
        public Task StartAsync(ImportedProfile profile, CancellationToken token) => FailStart
            ? Task.FromException(new IOException("synthetic private endpoint")) : Task.CompletedTask;
        public TaskCompletionSource Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WaitForExitAsync(CancellationToken token) => Exited.Task.WaitAsync(token);
        public async ValueTask DisposeAsync()
        {
            Cleanups++;
            Cleaning.TrySetResult();
            if (HoldCleanup) await AllowCleanup.Task;
            if (FailCleanup) throw new InvalidOperationException();
        }
    }
}
