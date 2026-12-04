using DiTunnel.Core.Connection;
using DiTunnel.Platform.Windows;
using DiTunnel.Platform.Windows.Network;

namespace DiTunnel.Platform.Windows.Tests;

public sealed class WindowsReplyDiagnosticsTests
{
    [Fact]
    public void RejectedSwitchReportsCurrentFailureWhileOldTunnelCanRemainConnected()
    {
        var previous = ProbePolicy.Success(400, "HTTPS", "HTTPS", true, platform: "Windows");
        var current = new ConnectionAttemptHistory().Record(ProbePolicy.Failure(new FormatException(), "Профиль", "Запуск VPN", 10, "Windows"), 1);
        var reply = new NetworkReply(1, new(VpnConnectionState.Connected, Probe: previous), true, current, Error: current.Message);
        var error = Assert.Throws<ProbeFailureException>(() => WindowsNetworkClient.ThrowReplyError(reply));
        Assert.Same(current.Diagnostics, error.Diagnostics);
        Assert.Equal(1, error.Diagnostics!.Connection!.Attempt);
        Assert.False(error.Diagnostics.ProfileConfirmed);
        Assert.Equal("Configuration", error.Diagnostics.ErrorType);
        var unknown = reply with { Probe = null };
        Assert.IsNotType<ProbeFailureException>(Assert.Throws<InvalidOperationException>(() => WindowsNetworkClient.ThrowReplyError(unknown)));
    }
}
