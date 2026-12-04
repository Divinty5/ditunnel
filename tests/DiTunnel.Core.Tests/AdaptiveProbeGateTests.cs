using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class AdaptiveProbeGateTests
{
    [Fact]
    public async Task PressureDrainsExistingHelpersBeforeStartingAnother()
    {
        var gate = new AdaptiveProbeGate(5);
        var limit = 3;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var count = 0;
        var active = release.Select(item => gate.RunAsync(() => Volatile.Read(ref limit), async _ =>
        { if (Interlocked.Increment(ref count) == 3) started.TrySetResult(); await item.Task; return 1; }, default)).ToArray();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Volatile.Write(ref limit, 1);
        var next = gate.RunAsync(() => Volatile.Read(ref limit), _ => Task.FromResult(2), default);
        Assert.False(next.IsCompleted);
        release[0].TrySetResult(); release[1].TrySetResult();
        await Task.WhenAll(active.Take(2));
        Assert.False(next.IsCompleted);
        release[2].TrySetResult();
        await Task.WhenAll(active);
        Assert.Equal(2, await next.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, gate.Running);
    }

    [Fact]
    public async Task CancellationKeepsSlotUntilCleanupAndQueuedCancellationDoesNotAcquireIt()
    {
        var gate = new AdaptiveProbeGate(5);
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = gate.RunAsync<int>(() => 1, async token =>
        { started.TrySetResult(); try { await Task.Delay(Timeout.Infinite, token); return 1; } finally { await cleanup.Task; } }, cancel.Token);
        await started.Task;
        using var queued = new CancellationTokenSource();
        var waiting = gate.RunAsync(() => 1, _ => Task.FromResult(3), queued.Token);
        queued.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        cancel.Cancel();
        Assert.Equal(1, gate.Running);
        cleanup.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        Assert.Equal(0, gate.Running);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.RunAsync<int>(() => 1, _ => throw new InvalidOperationException(), default));
        Assert.Equal(4, await gate.RunAsync(() => 1, _ => Task.FromResult(4), default));
    }
}
