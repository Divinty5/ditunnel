using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class NativeRuntimeWarmupTests
{
    [Fact]
    public async Task ConcurrentCallersWaitForPlatformInitializationAndRunItOnce()
    {
        var warmup = new NativeRuntimeWarmup();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var errors = new List<string>();
        var first = Task.Run(() => warmup.Run(() =>
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        }, null, (stage, _) => errors.Add(stage)));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var second = Task.Run(() => warmup.Run(() => Interlocked.Increment(ref calls), null,
            (stage, _) => errors.Add(stage)));
        try { Assert.False(second.IsCompleted); }
        finally { release.Set(); }
        await Task.WhenAll(first, second);
        Assert.Equal(1, calls);
        Assert.Empty(errors);
    }

    [Fact]
    public void OptionalFailureDoesNotPreventLaterRendererInitialization()
    {
        var warmup = new NativeRuntimeWarmup();
        var failures = new List<string>();
        var rendered = 0;
        warmup.Run(() => throw new InvalidOperationException("private detail"), null,
            (stage, _) => failures.Add(stage));
        warmup.Run(() => throw new Exception("must not run twice"), () => rendered++,
            (stage, _) => failures.Add(stage));
        warmup.Run(() => { }, () => rendered++, (stage, _) => failures.Add(stage));
        Assert.Equal(["Platform"], failures);
        Assert.Equal(1, rendered);
    }
}
