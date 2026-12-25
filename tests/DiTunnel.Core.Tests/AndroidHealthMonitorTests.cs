using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class AndroidHealthMonitorTests
{
    [Fact]
    public void ReentrantNetworkCallbackDuringStopCannotScheduleAnotherEvaluation()
    {
        var watch = new AndroidHealthMonitorTokens();
        var health = watch.Start(default);
        var first = watch.ScheduleEvaluation()!.Value;
        var second = watch.ScheduleEvaluation()!.Value;
        Assert.True(first.IsCancellationRequested);
        Assert.False(second.IsCancellationRequested);
        CancellationToken? late = default(CancellationToken);
        using var registration = second.Register(() => late = watch.ScheduleEvaluation());
        watch.Stop();
        Assert.Null(late);
        Assert.True(health.IsCancellationRequested);
        Assert.True(second.IsCancellationRequested);
        Assert.Null(watch.ScheduleEvaluation());
    }

    [Fact]
    public async Task NetworkChangesRacingRestartsLeaveNoLiveOldEvaluations()
    {
        var watch = new AndroidHealthMonitorTokens();
        var tokens = new List<CancellationToken>();
        watch.Start(default);
        await Task.WhenAll(Task.Run(() =>
        {
            for (var index = 0; index < 500; index++)
                if (watch.ScheduleEvaluation() is { } token) tokens.Add(token);
        }), Task.Run(() =>
        {
            for (var index = 0; index < 100; index++) { watch.Stop(); watch.Start(default); }
        }));
        watch.Stop();
        Assert.All(tokens, token => Assert.True(token.IsCancellationRequested));
        using var lifetime = new CancellationTokenSource();
        var current = watch.Start(lifetime.Token);
        Assert.False(current.IsCancellationRequested);
        lifetime.Cancel();
        Assert.Null(watch.ScheduleEvaluation());
        watch.Stop();
    }
}
