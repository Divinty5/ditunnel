using DiTunnel.Core.Connection;
using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class AndroidConnectionAttemptsTests
{
    private static ServerProbeResult Failure(string kind, int attempt = 1) =>
        ProbePolicy.Failure(new ProbeFailureException("HTTPS", kind), "HTTPS", "HTTPS", attempt);

    [Theory]
    [InlineData("Timeout")]
    [InlineData("Connection")]
    [InlineData("Tls")]
    [InlineData("Dns")]
    [InlineData("ControlService")]
    public async Task StartingNativeTunnelWithoutVerifiedHttpsStopsAfterExactlyThreeAttempts(string kind)
    {
        var starts = new List<int>();
        var waits = new List<ReconnectSchedule>();
        ServerProbeResult? final = null;
        var error = await Assert.ThrowsAsync<AndroidConnectionAttemptsExhaustedException>(() => AndroidConnectionAttempts.RunAsync(
            (attempt, _) =>
            {
                starts.Add(attempt); // A started service is followed by a failed HTTPS check.
                final = Failure(kind, attempt);
                AndroidConnectionAttempts.RequireVerified(final);
                return Task.CompletedTask;
            }, (schedule, previous, _) =>
            {
                waits.Add(schedule);
                Assert.Equal(schedule.Attempt == 1, previous is null);
                return Task.CompletedTask;
            }, default));

        Assert.Equal(Enumerable.Range(1, 3), starts);
        Assert.Equal(3, waits.Count);
        Assert.Equal([1d, 2, 4], waits.Select(item => item.Delay.TotalSeconds));
        Assert.Same(final, Assert.IsType<AndroidVpnStartupException>(error.LastError).Result);
        Assert.Equal(kind, error.ErrorType);
        Assert.Equal(3, error.Diagnostics!.DurationMilliseconds);
        Assert.Contains("3 попыток", error.Message);
        Assert.False(error.Diagnostics.ProfileConfirmed);
    }

    [Fact]
    public async Task VerifiedThirdAttemptCompletesTheOperationAndStopsRetrying()
    {
        var starts = 0;
        var prepared = 0;
        await AndroidConnectionAttempts.RunAsync((attempt, _) =>
        {
            starts++;
            AndroidConnectionAttempts.RequireVerified(attempt == 3
                ? ProbePolicy.Success(31, "HTTPS", "HTTPS", true) : Failure("Timeout", attempt));
            return Task.CompletedTask;
        }, (_, _, _) => { prepared++; return Task.CompletedTask; }, default);
        Assert.Equal(3, starts);
        Assert.Equal(3, prepared);
    }

    [Fact]
    public async Task NewOutageGetsItsOwnBudgetAfterAnEarlierSuccess()
    {
        await AndroidConnectionAttempts.RunAsync((_, _) => Task.CompletedTask, (_, _, _) => Task.CompletedTask, default);
        var attempts = 0;
        await Assert.ThrowsAsync<AndroidConnectionAttemptsExhaustedException>(() => AndroidConnectionAttempts.RunAsync((_, _) =>
        {
            attempts++;
            AndroidConnectionAttempts.RequireVerified(Failure("Tls", attempts));
            return Task.CompletedTask;
        }, (_, _, _) => Task.CompletedTask, default));
        Assert.Equal(3, attempts);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task CancellingBackoffSkipsOnlyAnAlreadyConfirmedStop(bool confirmed, int expectedStops)
    {
        using var cancellation = new CancellationTokenSource();
        var stops = 0;
        var cleanup = new AndroidAttemptCleanup(() => { stops++; return Task.FromResult(confirmed); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AndroidConnectionAttempts.RunAsync(
            async (_, _) =>
            {
                cleanup.Starting();
                await cleanup.StopAsync();
                throw new TimeoutException();
            }, (schedule, _, _) =>
            {
                if (schedule.Attempt == 2) cancellation.Cancel();
                return Task.CompletedTask;
            }, cancellation.Token));
        await cleanup.StopAsync();
        Assert.Equal(expectedStops, stops);
    }

    [Fact]
    public async Task NewStartOrThrownShutdownAlwaysRearmsCleanup()
    {
        var stops = 0;
        var cleanup = new AndroidAttemptCleanup(() => ++stops == 2
            ? Task.FromException<bool>(new IOException()) : Task.FromResult(true));
        cleanup.Starting();
        await cleanup.StopAsync();
        cleanup.Starting();
        await Assert.ThrowsAsync<IOException>(cleanup.StopAsync);
        await cleanup.StopAsync();
        Assert.Equal(3, stops);
    }

    [Fact]
    public async Task CancellationDuringBackoffNeverStartsAnotherSession()
    {
        using var cancellation = new CancellationTokenSource();
        var attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AndroidConnectionAttempts.RunAsync((_, _) =>
        {
            attempts++;
            return Task.FromException(new TimeoutException());
        }, (schedule, _, token) =>
        {
            if (schedule.Attempt == 2) cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }, cancellation.Token));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task CancellationInsideAnAttemptDoesNotTurnIntoThreeFailures()
    {
        using var cancellation = new CancellationTokenSource();
        var attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AndroidConnectionAttempts.RunAsync(async (_, token) =>
        {
            attempts++;
            cancellation.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, (_, _, _) => Task.CompletedTask, cancellation.Token));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task WaitingOfflineConsumesNoConnectionAttemptsAndCanBeCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var task = AndroidConnectionAttempts.RunAsync((_, _) => { attempts++; return Task.CompletedTask; }, async (_, _, token) =>
        {
            waiting.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, cancellation.Token);
        await waiting.Task;
        Assert.Equal(0, attempts);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task InvalidConfigurationIsNotRetried()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<FormatException>(() => AndroidConnectionAttempts.RunAsync((_, _) =>
        {
            attempts++;
            return Task.FromException(new FormatException("Synthetic invalid profile"));
        }, (_, _, _) => Task.CompletedTask, default));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void HealthRequiresTwoFailuresAndSuccessfulHttpsResetsTheOutage()
    {
        var health = new AndroidTunnelHealth();
        Assert.False(health.Observe(Failure("Tls")));
        Assert.True(health.Observe(Failure("Timeout")));
        Assert.False(health.Observe(ProbePolicy.Success(12, "HTTPS", "HTTPS", true)));
        Assert.False(health.Observe(Failure("Connection")));
        Assert.True(health.Observe(Failure("Connection")));
    }

    [Fact]
    public void AbsentPhysicalNetworkWaitsForNetworkRecoveryInsteadOfConsumingTheBudget()
    {
        var health = new AndroidTunnelHealth();
        Assert.False(health.Observe(Failure("Timeout")));
        Assert.False(health.Observe(ProbePolicy.NetworkUnavailable("HTTPS", 5, "Android")));
        Assert.False(health.Observe(Failure("Timeout")));
    }
}
