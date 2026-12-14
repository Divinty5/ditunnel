using System.Text.Json;
using DiTunnel.Core;
using DiTunnel.Core.Connection;
using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class ProbeLifecycleDiagnosticsTests
{
    [Theory]
    [InlineData(AppDiagnosticEventKind.ProbeStarted, "Xray", 4)]
    [InlineData(AppDiagnosticEventKind.ProbeFinished, "Timeout", 4)]
    [InlineData(AppDiagnosticEventKind.ProbeBatchFinished, "Cancelled", 4)]
    [InlineData(AppDiagnosticEventKind.ProbeStarted, "Xray", -1)]
    public void AndroidLinkageCrashDuringProbeLimitsNextRunForOneDay(AppDiagnosticEventKind kind, string code, int reason)
    {
        var now = DateTimeOffset.UtcNow;
        const string type = "Java.Lang.LinkageError";
        var run = new AppRunDiagnostics(42, now.AddMinutes(-1).ToUnixTimeMilliseconds(), "test",
            [new(now.AddSeconds(-1), kind, code), new(now, AppDiagnosticEventKind.ManagedExceptionObserved, "Terminating", ExceptionType: type)], true, type,
            ["java.lang.NoSuchMethodError", "android.os.Handler.dispatchMessage", "invalid/path"]);
        var exit = new AppExitDiagnostics("Android", "test", now, reason, type, 42, ManagedFrames: run.Frames);
        var history = AppExitHistory.Merge([], [new(exit, run)], now);
        Assert.Equal(now.AddDays(1), AndroidProbeConcurrency.SerialUntil(history));
        var report = AppExitHistory.Format("test", "synthetic", history, null, now);
        Assert.Contains("java.lang.NoSuchMethodError", report);
        Assert.Contains("android.os.Handler.dispatchMessage", report);
        Assert.DoesNotContain("invalid/path", report);
    }

    [Fact]
    public void UnrelatedAndroidExitsDoNotExtendTheProbeLimit()
    {
        var now = DateTimeOffset.UtcNow;
        var run = new AppRunDiagnostics(42, now.AddMinutes(-1).ToUnixTimeMilliseconds(), "test",
            [new(now.AddSeconds(-1), AppDiagnosticEventKind.ProbeStarted, "Xray")]);
        var exit = new AppExitDiagnostics("Android", "test", now, 4, "Java.Lang.LinkageError", 42);
        var limit = AndroidProbeConcurrency.SerialUntil([
            new(exit with { ReasonCode = 3, Timestamp = now.AddHours(-2) }),
            new(exit with { ProcessRole = "Vpn" }, run),
            new(exit with { ExceptionType = null }, run),
            new(exit with { ReasonCode = 13 }, run),
            new(exit, run with { Events = [new(now.AddSeconds(-31), AppDiagnosticEventKind.ProbeFinished)] }),
            new(exit, AppExitHistory.Append(run, new(now, AppDiagnosticEventKind.VpnStateChanged))),
            new(exit)
        ]);
        Assert.Equal(now.AddHours(22), limit);
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public void UdpCountersStayWithTheirAttemptAfterSuccessThenFailure(string platform)
    {
        var history = new AndroidConnectionAttemptHistory();
        history.Record(ProbePolicy.WithAwgHandshake(ProbePolicy.Success(400, "HTTPS", "HTTPS", true, platform: platform), new(true, 200, new(3, 2, 0))), 1);
        var failed = history.Record(ProbePolicy.WithAwgHandshake(ProbePolicy.Failure(new TimeoutException(), "Handshake AWG", "Запуск VPN", 18000, platform), new(false, 18000, new(7, 0, 1))), 2);
        var report = failed.Diagnostics!.ToDisplayString();
        Assert.Contains("Handshake AWG подтверждён: нет", report);
        Assert.Contains("UDP AWG: отправлено 7, получено 0, ошибок отправки 1", report);
        Assert.Contains("1. HTTPS: None (400 мс); UDP AWG: отправлено 3, получено 2, ошибок отправки 0", report);
        Assert.Contains("2. Handshake AWG: Timeout (18000 мс); UDP AWG: отправлено 7, получено 0, ошибок отправки 1", report);
        Assert.False(failed.Diagnostics.ProfileConfirmed);
        var json = JsonSerializer.Serialize(failed, DiTunnelJsonContext.Default.ServerProbeResult);
        Assert.Equal(failed, JsonSerializer.Deserialize(json, DiTunnelJsonContext.Default.ServerProbeResult));
    }
    [Theory]
    [InlineData(8, 3, false, 5)]
    [InlineData(8, 1, false, 2)]
    [InlineData(4, 3, false, 2)]
    [InlineData(8, 3, true, 1)]
    [InlineData(8, 0, false, 1)]
    [InlineData(3, 2, false, 1)]
    public void ParallelismAccountsForMemory(long totalGb, long availableGb, bool lowMemory, int expected)
        => Assert.Equal(expected, AndroidProbeConcurrency.Select(totalGb << 30, availableGb << 30, lowMemory));

    [Fact]
    public async Task AReplyAlreadyInFlightSurvivesAServiceDisconnect()
    {
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var grace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = AndroidProbeConcurrency.FailAfterPendingReplyAsync(completion, new Exception("synthetic disconnect"), grace.Task);
        Assert.False(completion.Task.IsCompleted);
        completion.SetResult(17);
        grace.SetResult();
        await failure;
        Assert.Equal(17, await completion.Task);
    }

    [Fact]
    public async Task AServiceThatNeverRepliesProducesTheCurrentFailure()
    {
        var completion = new TaskCompletionSource<int>();
        var error = new ProbeFailureException("Служба проверки", "ServiceStopped");
        await AndroidProbeConcurrency.FailAfterPendingReplyAsync(completion, error, Task.CompletedTask);
        Assert.Same(error, await Assert.ThrowsAsync<ProbeFailureException>(() => completion.Task));
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public void SuccessfulConnectionRetainsThePreviousHandshakeFailure(string platform)
    {
        var history = new AndroidConnectionAttemptHistory();
        var first = history.Record(ProbePolicy.WithAwgHandshake(ProbePolicy.Failure(new TimeoutException(), "Handshake AWG", "Запуск VPN", 18000, platform), new(false, 18000)), 1);
        Assert.False(first.Diagnostics!.AwgHandshake!.Confirmed);
        var second = history.Record(ProbePolicy.WithAwgHandshake(ProbePolicy.Success(400, "HTTPS", "HTTPS", true, platform: platform), new(true, 600)), 2);
        var report = second.Diagnostics!.ToDisplayString();
        Assert.Contains("Handshake AWG подтверждён: да", report);
        Assert.Contains("Длительность Handshake AWG: 600 мс", report);
        Assert.Contains("1. Handshake AWG: Timeout (18000 мс)\n2. HTTPS: None (400 мс)", report);
        var json = JsonSerializer.Serialize(second, DiTunnelJsonContext.Default.ServerProbeResult);
        Assert.Equal(second, JsonSerializer.Deserialize(json, DiTunnelJsonContext.Default.ServerProbeResult));
        var fresh = new AndroidConnectionAttemptHistory().Record(ProbePolicy.Success(5, "HTTPS", "HTTPS", true), 1);
        Assert.DoesNotContain("Handshake AWG: Timeout", fresh.Diagnostics!.ToDisplayString());
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public void ServiceFailureHasShortTextAndDetailedCurrentReport(string platform)
    {
        var reason = AndroidProbeConcurrency.ExitReason(3);
        var diagnostics = ProbePolicy.Failure(new TimeoutException(), "HTTPS", "HTTPS", 5, platform).Diagnostics! with { ServiceExitReason = reason };
        var failure = ProbePolicy.Failure(new ProbeFailureException("Служба проверки", "ServiceStopped") { Diagnostics = diagnostics }, "Служба проверки", "HTTPS", 15, platform);
        Assert.Equal("Сбой проверки", failure.Message);
        Assert.Contains("Этап: Служба проверки", failure.Diagnostics!.ToDisplayString());
        Assert.Contains("Завершение службы: LowMemory", failure.Diagnostics.ToDisplayString());
        Assert.False(failure.Diagnostics.ProfileConfirmed);
    }
}
