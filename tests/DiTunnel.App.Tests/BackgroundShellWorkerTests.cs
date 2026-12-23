using DiTunnel.App;

namespace DiTunnel.App.Tests;

public class BackgroundShellWorkerTests
{
    [Fact]
    public async Task Repeated_signals_coalesce_while_shell_is_blocked()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var worker = new BackgroundShellWorker(async _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                await release.Task;
            }
            else second.TrySetResult();
        }, () => { }, TimeSpan.FromMinutes(1));

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 100; i++) worker.Signal();
            Assert.Equal(1, Volatile.Read(ref calls));
            release.SetResult();
            await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, Volatile.Read(ref calls));
        }
        finally
        {
            release.TrySetResult();
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Stop_does_not_wait_for_blocked_shell_and_cleanup_is_serialized()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        var cleaned = false;
        var worker = new BackgroundShellWorker(async _ =>
        {
            entered.SetResult();
            await release.Task;
            finished = true;
        }, () => { Assert.True(finished); cleaned = true; }, TimeSpan.FromMinutes(1));

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Task.Run(worker.Stop).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(worker.Completion.IsCompleted);
            Assert.False(cleaned);
            worker.Signal();
        }
        finally
        {
            release.TrySetResult();
            worker.Stop();
            await worker.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(cleaned);
    }
}
