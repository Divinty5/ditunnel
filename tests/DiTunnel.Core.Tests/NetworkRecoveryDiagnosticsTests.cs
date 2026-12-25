using DiTunnel.Core.Connection;
using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class NetworkRecoveryDiagnosticsTests
{
    [Fact]
    public async Task PreviousSuccessfulShutdownCannotAcknowledgeNewFailedShutdown()
    {
        var first = new AndroidStopRequest();
        Assert.True(first.Confirm(first.Id, true));
        Assert.True(await first.Reply);
        var second = new AndroidStopRequest();
        Assert.False(second.Confirm(first.Id, true));
        Assert.False(second.Reply.IsCompleted);
        Assert.True(second.Confirm(second.Id, false));
        Assert.False(second.Confirm(second.Id, true));
        var report = new NetworkRecoveryDiagnostics(DateTimeOffset.UnixEpoch, 500, true, true,
            RecoveryNetworkTransport.Mobile, false, true, 235, 5000, true, false, await second.Reply).ToDisplayString();
        Assert.Contains("Ответ STOPPED: да", report);
        Assert.Contains("Успешный ответ stopXray: нет", report);
        Assert.DoesNotContain(second.Id, report);
    }

    [Fact]
    public void ObservesRemovalAndFirstValidatedPhysicalNetwork()
    {
        var state = new NetworkRecoveryState(true);
        state = state.Observe(true, 12, null, RecoveryNetworkTransport.Mobile, true, 0);
        Assert.False(state.VpnRemoved);
        Assert.Null(state.Validated);
        Assert.Null(state.FirstValidatedMilliseconds);
        state = state.Observe(false, 12, 12, RecoveryNetworkTransport.Mobile, false, 220);
        Assert.True(state.VpnRemoved);
        Assert.False(state.NetworkChanged);
        Assert.False(state.Validated);
        state = state.Observe(false, 12, 12, RecoveryNetworkTransport.Mobile, true, 680);
        Assert.Equal(680, state.FirstValidatedMilliseconds);
        state = state.Observe(false, 12, 55, RecoveryNetworkTransport.Wifi, false, 900);
        Assert.True(state.NetworkChanged);
        Assert.False(state.Validated);
        Assert.Equal(680, state.FirstValidatedMilliseconds);
    }

    [Fact]
    public void DoesNotClaimRemovalOrNetworkChangeWithoutBaseline()
    {
        var state = new NetworkRecoveryState(false).Observe(false, null, 12345,
            RecoveryNetworkTransport.Mobile, true, 10);
        Assert.Null(state.VpnRemoved);
        Assert.Null(state.NetworkChanged);
        Assert.True(state.Validated);
    }

    [Fact]
    public void FormatsUnknownAndInterruptedWithoutNetworkIdentifiers()
    {
        var report = new NetworkRecoveryDiagnostics(DateTimeOffset.UnixEpoch, 500, false, null,
            RecoveryNetworkTransport.Mobile, null, false, null, 800, true, true).ToDisplayString();
        Assert.Contains("Ответ STOPPED: нет", report);
        Assert.Contains("Успешный ответ stopXray: неизвестно", report);
        Assert.Contains("VPN-сеть исчезла из событий Android: неизвестно", report);
        Assert.Contains("Интернет подтверждён Android (VALIDATED): нет", report);
        Assert.Contains("прервано новым подключением", report);
        Assert.Contains("500 мс", report);
    }
}
