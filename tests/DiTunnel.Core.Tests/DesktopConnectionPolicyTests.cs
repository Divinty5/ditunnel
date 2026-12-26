using DiTunnel.Core.Connection;
using System.Text.Json;

namespace DiTunnel.Core.Tests;

public sealed class DesktopConnectionPolicyTests
{
    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public async Task ThreeTransientFailuresKeepCurrentAttemptAndStop(string platform)
    {
        var calls = 0;
        var history = new ConnectionAttemptHistory();
        var error = await Assert.ThrowsAsync<ConnectionAttemptsExhaustedException>(() => ConnectionAttempts.RunAsync((attempt, _) =>
        {
            calls++;
            var result = history.Record(ProbePolicy.Failure(new TimeoutException(), "Handshake AWG", "HTTPS", 18000, platform), attempt);
            throw new ProbeFailureException(result.Diagnostics!.Stage, result.Diagnostics.ErrorType) { Diagnostics = result.Diagnostics };
        }, (_, _, _) => Task.CompletedTask, default));
        Assert.Equal(3, calls);
        Assert.Contains("3 попыток", error.Message);
        Assert.Equal(3, error.Diagnostics!.Connection!.Attempt);
        Assert.Equal(3, error.Diagnostics.Connection.Limit);
        Assert.Equal(3, error.Diagnostics.Connection.History.Split('\n').Length);
        Assert.False(error.Diagnostics.ProfileConfirmed);
        Assert.Equal(platform, error.Diagnostics.Platform);
    }
    [Fact]
    public async Task ConfigurationFailureNeverRetriesAndCancellationStopsBackoff()
    {
        var calls = 0;
        await Assert.ThrowsAsync<ProbeFailureException>(() => ConnectionAttempts.RunAsync((_, _) =>
        { calls++; throw new ProbeFailureException("Xray", "Configuration"); }, (_, _, _) => Task.CompletedTask, default));
        Assert.Equal(1, calls);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConnectionAttempts.RunAsync((_, _) =>
        { throw new TimeoutException(); }, (schedule, _, token) =>
        { if (schedule.Attempt == 2) stop.Cancel(); return Task.CompletedTask; }, stop.Token));
    }
    [Theory]
    [InlineData("Windows")]
    [InlineData("Linux")]
    public async Task FreshAwgRetryPreservesFailureAndSuccessfulHandshake(string platform)
    {
        var calls = 0;
        var result = await ProbeAttempts.RunAwgAsync(_ => Task.FromResult(++calls == 1
            ? ProbePolicy.Failure(new TimeoutException(), "Handshake AWG", "HTTPS", 18000, platform) with {
                Diagnostics = new("HTTPS", "Handshake AWG", "Timeout", 18000, false, "test", Platform: platform,
                    AwgHandshake: new(false, 18000, new(20, 0, 0, 2))) }
            : ProbePolicy.Success(400, "HTTPS", "HTTPS", true, platform: platform) with {
                Diagnostics = new("HTTPS", "HTTPS", "None", 1000, true, "test", Platform: platform,
                    AwgHandshake: new(true, 200, new(6, 1, 0))) }), default);
        Assert.Equal(2, calls);
        Assert.True(result.Diagnostics!.ProfileConfirmed);
        Assert.True(result.Diagnostics.AwgHandshake!.Confirmed);
        Assert.Contains("1. Handshake AWG: Timeout", result.Diagnostics.Check!.History);
        var state = new VpnStatus(VpnConnectionState.Connected, "VPN подключён.", Probe: result);
        var roundtrip = JsonSerializer.Deserialize(JsonSerializer.Serialize(state, DiTunnelJsonContext.Default.VpnStatus), DiTunnelJsonContext.Default.VpnStatus)!;
        Assert.Equal(result.Diagnostics.Check, roundtrip.Probe!.Diagnostics!.Check);
        Assert.Equal(result.Diagnostics.AwgHandshake, roundtrip.Probe.Diagnostics.AwgHandshake);
    }
    [Fact]
    public void ExpectedServerErrorsDoNotFillGlobalReport()
    {
        var now = DateTimeOffset.UtcNow;
        var noise = Enumerable.Range(0, 1000).Select(i => new AppDiagnosticEvent(now.AddSeconds(-i), AppDiagnosticEventKind.ProbeFinished, i % 2 == 0 ? "Timeout" : "Tls"));
        Assert.Empty(AppExitHistory.PruneErrors(noise, now));
        var faults = Enumerable.Range(0, 30).Select(i => new AppDiagnosticEvent(now.AddSeconds(-i), AppDiagnosticEventKind.WorkerExited, "Runtime", Stage: "Xray"));
        var report = AppExitHistory.Format("test", "synthetic", [], null, now, [..noise, ..faults]);
        Assert.Contains("повторений: 30", report);
        Assert.DoesNotContain("Timeout", report);
        Assert.True(report.Length < 1500);
    }
}
