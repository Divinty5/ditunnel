using DiTunnel.Core.Connection;
using DiTunnel.Platform.Android;
using DiTunnel.Core;
using System.Text.Json;

namespace DiTunnel.Core.Tests;

public sealed class AndroidAwgHandshakeRecoveryTests
{
    [Theory]
    [InlineData(5.9, 0, 5, 0, 0, false)]
    [InlineData(6, 0, 5, 0, 0, true)]
    [InlineData(11.9, 1, 10, 0, 0, false)]
    [InlineData(12, 1, 10, 0, 0, true)]
    [InlineData(17, 2, 15, 0, 0, false)]
    [InlineData(6, 0, 0, 0, 0, false)]
    [InlineData(6, 0, 5, 1, 0, false)]
    [InlineData(6, 0, 5, 0, 1, false)]
    public void RenewalIsBoundedAndOnlyForCompleteSilence(double seconds, int renewals, long sent, long received, long errors, bool expected) =>
        Assert.Equal(expected, AndroidAwgHandshakeRecovery.ShouldRenew(TimeSpan.FromSeconds(seconds), renewals, new(sent, received, errors)));

    [Fact]
    public void MissingNativeStatisticsDoNotEnableRecovery() =>
        Assert.False(AndroidAwgHandshakeRecovery.ShouldRenew(TimeSpan.FromSeconds(6), 0, null));

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public void CurrentFailureReplacesEarlierSuccessAndPreservesPerAttemptRenewals(string platform)
    {
        var history = new AndroidConnectionAttemptHistory();
        history.Record(ProbePolicy.WithAwgHandshake(ProbePolicy.Success(400, "HTTPS", "HTTPS", true, platform: platform), new(true, 10000, new(12, 1, 0, 1))), 1);
        var failure = history.Record(ProbePolicy.WithAwgHandshake(ProbePolicy.Failure(new TimeoutException(), "Handshake AWG", "HTTPS", 18000, platform), new(false, 18000, new(18, 0, 0, 2))), 2);
        Assert.Equal("Handshake AWG · Тайм-аут", failure.Message);
        var text = failure.Diagnostics!.ToDisplayString();
        Assert.Contains("Handshake AWG подтверждён: нет", text);
        Assert.Contains("Смен UDP-сокета AWG: 2", text);
        Assert.Contains("1. HTTPS: None (400 мс); UDP AWG: отправлено 12, получено 1, ошибок отправки 0; смен UDP-сокета AWG: 1", text);
        Assert.Contains("2. Handshake AWG: Timeout (18000 мс); UDP AWG: отправлено 18, получено 0, ошибок отправки 0; смен UDP-сокета AWG: 2", text);
        Assert.False(failure.Diagnostics.ProfileConfirmed);
        var json = JsonSerializer.Serialize(failure, DiTunnelJsonContext.Default.ServerProbeResult);
        Assert.Equal(failure, JsonSerializer.Deserialize(json, DiTunnelJsonContext.Default.ServerProbeResult));
    }
}
