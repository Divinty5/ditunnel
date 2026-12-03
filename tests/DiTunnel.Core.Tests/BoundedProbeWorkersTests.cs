using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class BoundedProbeWorkersTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public async Task RunsBoundedChecksTogetherAndPreservesEachResult(int parallelism)
    {
        var pool = new BoundedProbeWorkers<int>(Enumerable.Range(1, parallelism).ToArray());
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var running = 0;
        var peak = 0;
        var tasks = Enumerable.Range(0, 8).Select(index => pool.RunAsync(async (worker, token) =>
        {
            var concurrent = Interlocked.Increment(ref running);
            lock (bothStarted) peak = Math.Max(peak, concurrent);
            if (Interlocked.Increment(ref starts) == parallelism) bothStarted.TrySetResult();
            await release.Task.WaitAsync(token);
            Interlocked.Decrement(ref running);
            return (index, worker);
        }, default)).ToArray();
        try
        {
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(parallelism, starts);
        }
        finally { release.TrySetResult(); }
        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(parallelism, peak);
        Assert.Equal(Enumerable.Range(0, 8), results.Select(item => item.index));
        Assert.All(results, item => Assert.InRange(item.worker, 1, parallelism));
    }

    [Fact]
    public async Task CancellationAndWorkerFailureReturnSlotsAfterCleanup()
    {
        var pool = new BoundedProbeWorkers<int>([1]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var activeCancellation = new CancellationTokenSource();
        var active = pool.RunAsync<int>(async (_, token) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); return 0; }
            finally { await cleanup.Task; }
        }, activeCancellation.Token);
        await started.Task;
        using var queuedCancellation = new CancellationTokenSource();
        var entered = false;
        var queued = pool.RunAsync((_, _) => { entered = true; return Task.FromResult(1); }, queuedCancellation.Token);
        queuedCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        activeCancellation.Cancel();
        var next = pool.RunAsync((worker, _) => Task.FromResult(worker), default);
        Assert.False(next.IsCompleted);
        Assert.False(entered);
        cleanup.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        Assert.Equal(1, await next.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.RunAsync<int>((_, _) => throw new InvalidOperationException(), default));
        Assert.Equal(1, await pool.RunAsync((worker, _) => Task.FromResult(worker), default));
    }
}
