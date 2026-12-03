using System.Text.Json;
using DiTunnel.Core;
using DiTunnel.Core.Connection;
using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class AndroidAwgProbeRetryTests
{
    private static ServerProbeResult Silence(string platform = "Android", long received = 0, long errors = 0) => ProbePolicy.WithAwgHandshake(
        ProbePolicy.Failure(new TimeoutException(), "Handshake AWG", "HTTPS", 18000, platform), new(false, 18000, new(20, received, errors, 2)));

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public async Task FreshRetryPreservesTheCurrentFailureAndThenVerifiedSuccess(string platform)
    {
        var calls = 0;
        var cleaned = false;
        var result = await AndroidAwgProbeRetry.RunAsync(_ =>
        {
            if (++calls == 1) { cleaned = true; return Task.FromResult(Silence(platform)); }
            Assert.True(cleaned);
            return Task.FromResult(ProbePolicy.WithAwgHandshake(ProbePolicy.Success(500, "HTTPS", "HTTPS", true, platform: platform), new(true, 200, new(6, 1, 0))));
        }, default, _ => Task.CompletedTask);
        Assert.Equal(2, calls);
        Assert.Equal(500, result.Milliseconds);
        Assert.True(result.Diagnostics!.ProfileConfirmed);
        Assert.Equal(2, result.Diagnostics.Check!.Attempt);
        Assert.Contains("1. Handshake AWG: Timeout (18000 мс)", result.Diagnostics.Check.History);
        Assert.Contains("2. HTTPS: None (500 мс)", result.Diagnostics.Check.History);
        var json = JsonSerializer.Serialize(result, DiTunnelJsonContext.Default.ServerProbeResult);
        Assert.Equal(result, JsonSerializer.Deserialize(json, DiTunnelJsonContext.Default.ServerProbeResult));
    }

    [Fact]
    public async Task TwoFailedChecksRemainAFailureAndNeverTriggerAThird()
    {
        var calls = 0;
        var result = await AndroidAwgProbeRetry.RunAsync(_ => { calls++; return Task.FromResult(Silence()); }, default, _ => Task.CompletedTask);
        Assert.Equal(2, calls);
        Assert.Null(result.Milliseconds);
        Assert.False(result.Diagnostics!.ProfileConfirmed);
        Assert.Equal(2, result.Diagnostics.Check!.History.Split('\n').Length);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public void ReceivedDatagramsOrLocalSendErrorsAreNotRetried(long received, long errors) =>
        Assert.False(AndroidAwgProbeRetry.CanRetry(Silence(received: received, errors: errors)));

    [Fact]
    public async Task SuccessfulCheckHasOneRequestAndCancellationBeforeRetryStopsIt()
    {
        var calls = 0;
        await AndroidAwgProbeRetry.RunAsync(_ => { calls++; return Task.FromResult(ProbePolicy.Success(5, "HTTPS", "HTTPS", true)); }, default);
        Assert.Equal(1, calls);
        using var cancel = new CancellationTokenSource();
        calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AndroidAwgProbeRetry.RunAsync(_ => { calls++; return Task.FromResult(Silence()); }, cancel.Token,
            _ => { cancel.Cancel(); return Task.CompletedTask; }));
        Assert.Equal(1, calls);
        Assert.False(AndroidAwgProbeRetry.CanRetry(ProbePolicy.Failure(new XrayStartupException(XrayStartupReason.InvalidConfiguration), "Xray", "HTTPS", 1)));
    }
}
