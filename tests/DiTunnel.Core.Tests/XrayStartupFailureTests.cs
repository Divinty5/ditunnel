using System.Text.Json;
using DiTunnel.Core;
using DiTunnel.Core.Connection;
using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class XrayStartupFailureTests
{
    [Theory]
    [InlineData("VLESS users: \"flow\" doesn't support \"synthetic-private\" in this version", XrayStartupReason.UnsupportedFlow)]
    [InlineData("VLESS users: unsupported \"encryption\": synthetic-private", XrayStartupReason.UnsupportedEncryption)]
    [InlineData("unknown \"fingerprint\": synthetic-private", XrayStartupReason.UnsupportedFingerprint)]
    [InlineData("REALITY: invalid \"publicKey\": synthetic-private", XrayStartupReason.InvalidRealityKey)]
    [InlineData("failed to parse json config > synthetic-private", XrayStartupReason.InvalidConfiguration)]
    [InlineData("bind: address already in use: synthetic-private", XrayStartupReason.PortInUse)]
    [InlineData("failed to open file geoip.dat: synthetic-private", XrayStartupReason.MissingAssets)]
    [InlineData("synthetic-private", XrayStartupReason.Unknown)]
    public void OnlyGeneratedReasonCodesLeaveTheNativeBoundary(string message, XrayStartupReason expected)
    {
        var calls = 0;
        var adapter = new LibXrayInvocation(_ => ++calls == 1 ? "{\"success\":true}"
            : JsonSerializer.Serialize(new { success = false, error = message }));
        var error = Assert.Throws<XrayStartupException>(() => adapter.Run("{}"));
        Assert.Equal(expected, error.Reason);
        Assert.DoesNotContain("synthetic-private", error.ToString());
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public async Task KnownBadProfileStopsImmediatelyAndItsCurrentReportSurvivesSerialization(string platform)
    {
        var attempts = 0;
        var error = await Assert.ThrowsAsync<XrayStartupException>(() => AndroidConnectionAttempts.RunAsync((_, _) =>
        {
            attempts++; throw new XrayStartupException(XrayStartupReason.UnsupportedFlow);
        }, (_, _, _) => Task.CompletedTask, default));
        Assert.Equal(1, attempts);
        var history = new AndroidConnectionAttemptHistory();
        history.Record(ProbePolicy.Success(5, "HTTPS", "HTTPS", true, platform: platform), 1);
        var failure = history.Record(ProbePolicy.Failure(error, "Xray", "Запуск VPN", 30, platform), 2);
        Assert.Equal("Xray · Ошибка конфигурации", failure.Message);
        Assert.Contains("Причина отказа Xray: UnsupportedFlow", failure.Diagnostics!.ToDisplayString());
        Assert.False(failure.Diagnostics.ProfileConfirmed);
        var json = JsonSerializer.Serialize(failure, DiTunnelJsonContext.Default.ServerProbeResult);
        Assert.Equal(failure, JsonSerializer.Deserialize(json, DiTunnelJsonContext.Default.ServerProbeResult));
    }

    [Fact]
    public async Task UnknownCoreStartupFailureGetsOnlyOneFreshProcessRetry()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<XrayStartupException>(() => AndroidConnectionAttempts.RunAsync((_, _) =>
        {
            attempts++; throw new XrayStartupException(XrayStartupReason.Unknown);
        }, (_, _, _) => Task.CompletedTask, default));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task FreshProcessRetryCanRecoverAStartupFailure()
    {
        var attempts = 0;
        await AndroidConnectionAttempts.RunAsync((_, _) =>
        {
            if (++attempts == 1) throw new XrayStartupException(XrayStartupReason.PortInUse);
            return Task.CompletedTask;
        }, (_, _, _) => Task.CompletedTask, default);
        Assert.Equal(2, attempts);
    }
}
