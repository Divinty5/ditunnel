using System.Text.Json;
using DiTunnel.Core;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;
using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class ProbeReportContextTests
{
    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public void ConnectionAttemptCountsTunnelStartsIndependentlyOfSockets(string platform)
    {
        var result = ProbePolicy.WithConnectionAttempt(ProbePolicy.Success(9, "HTTPS", "HTTPS", true, platform: platform), 5, 10);
        result = ProbePolicy.WithSocketDiagnostics(result, new(1, 0, 1, 0));
        var text = result.Diagnostics!.ToDisplayString();
        Assert.Contains("Попытка подключения: 5 из 10", text);
        Assert.Contains("Защита сокетов: попыток 1, ошибок 0", text);
        var json = JsonSerializer.Serialize(result, DiTunnelJsonContext.Default.ServerProbeResult);
        Assert.Equal(result, JsonSerializer.Deserialize(json, DiTunnelJsonContext.Default.ServerProbeResult));
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public void ReportNamesBelongToTheActualProfileAndContainNoPayloadOrSubscriptionUrl(string platform)
    {
        var profile = new ImportedProfile("Synthetic profile", "Hysteria 2", "hy2://synthetic-auth@192.0.2.1:443?obfs-password=synthetic-mask",
            "internal-id", "Synthetic subscription", "https://example.test/private-source-token");
        var success = ProbePolicy.WithProfileContext(ProbePolicy.Success(8, "HTTPS", "HTTPS", true, platform: platform), profile);
        var failure = ProbePolicy.WithProfileContext(ProbePolicy.Failure(new TimeoutException(), "HTTPS", "HTTPS", 5000, platform), profile);
        Assert.True(success.Diagnostics!.ProfileConfirmed);
        var text = failure.Diagnostics!.ToDisplayString();
        Assert.Contains("Профиль: Synthetic profile\nПодписка: Synthetic subscription\nМетод: HTTPS", text);
        Assert.Contains("Тип ошибки: Timeout", text);
        Assert.Contains("Работа профиля подтверждена: нет", text);
        Assert.DoesNotContain("synthetic-auth", text);
        Assert.DoesNotContain("synthetic-mask", text);
        Assert.DoesNotContain("private-source-token", text);
        Assert.DoesNotContain("internal-id", text);
        var serialized = JsonSerializer.Serialize(failure, DiTunnelJsonContext.Default.ServerProbeResult);
        Assert.Equal(failure, JsonSerializer.Deserialize(serialized, DiTunnelJsonContext.Default.ServerProbeResult));
    }

    [Fact]
    public void DisplayNamesCannotInjectAnotherReportLine()
    {
        var profile = new ImportedProfile("Name\r\nInjected: value", "VLESS", "synthetic", "group", "Group\tline\nnext");
        var result = ProbePolicy.WithProfileContext(ProbePolicy.Success(5, "HTTPS", "HTTPS", true), profile);
        Assert.Contains("Профиль: Name Injected: value\nПодписка: Group line next\n", result.Diagnostics!.ToDisplayString());
        Assert.DoesNotContain("\nInjected:", result.Diagnostics.ToDisplayString());
    }

    [Fact]
    public void BindingFailureIsReportedAsLocalAndCannotMarkTheProfileAsUnavailable()
    {
        var tracker = new AndroidSocketBindingTracker(_ => true, _ => false);
        Assert.False(tracker.ProtectFd(42));
        var failure = ProbePolicy.WithSocketDiagnostics(ProbePolicy.Failure(new TimeoutException(), "HTTPS", "HTTPS", 5000), tracker.Snapshot());
        Assert.True(failure.IsDeferred);
        Assert.Equal("Привязка сокета · Ошибка соединения", failure.Message);
        Assert.Equal("Привязка сокета", failure.Diagnostics!.Stage);
        Assert.Equal(new ProbeSocketDiagnostics(1, 0, 1, 1), failure.Diagnostics.Sockets);
        Assert.False(failure.Diagnostics.ProfileConfirmed);
        var json = JsonSerializer.Serialize(failure, DiTunnelJsonContext.Default.ServerProbeResult);
        Assert.Equal(failure, JsonSerializer.Deserialize(json, DiTunnelJsonContext.Default.ServerProbeResult));
    }

    [Fact]
    public void RecoveredSocketFailureDoesNotDiscardVerifiedHttps()
    {
        var success = ProbePolicy.Success(9, "HTTPS", "HTTPS", true);
        var result = ProbePolicy.WithSocketDiagnostics(success, new(2, 0, 2, 1));
        Assert.Equal(9, result.Milliseconds);
        Assert.True(result.Diagnostics!.ProfileConfirmed);
        Assert.Equal("None", result.Diagnostics.ErrorType);
        Assert.Equal(1, result.Diagnostics.Sockets!.BindingFailures);
    }

    [Fact]
    public void ProtectionFailureNeverCallsThePhysicalNetworkBinder()
    {
        var binds = 0;
        var tracker = new AndroidSocketBindingTracker(_ => false, _ => { binds++; return true; });
        Assert.False(tracker.ProtectFd(42));
        Assert.Equal(0, binds);
        Assert.Equal(new ProbeSocketDiagnostics(1, 1, 0, 0), tracker.Snapshot());
    }

    [Fact]
    public void CountersAreIndependentOfEarlierSessionsAndThreadSafe()
    {
        var previous = new AndroidSocketBindingTracker(_ => true, _ => false);
        previous.ProtectFd(42);
        var current = new AndroidSocketBindingTracker(_ => true, _ => true);
        Parallel.For(0, 100, index => Assert.True(current.ProtectFd(index)));
        Assert.Equal(new ProbeSocketDiagnostics(100, 0, 100, 0), current.Snapshot());
        Assert.Equal(new ProbeSocketDiagnostics(1, 0, 1, 1), previous.Snapshot());
    }

    [Fact]
    public void UnpreparedProbeBindsWithoutClaimingVpnProtection()
    {
        var tracker = new AndroidSocketBindingTracker(null, _ => true);
        Assert.True(tracker.ProtectFd(42));
        Assert.Equal(new ProbeSocketDiagnostics(0, 0, 1, 0), tracker.Snapshot());
        Assert.False(tracker.ProtectFd(long.MaxValue));
        Assert.Equal(new ProbeSocketDiagnostics(0, 0, 2, 1), tracker.Snapshot());
    }
}
