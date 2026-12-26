using DiTunnel.Infrastructure.Xray;

namespace DiTunnel.Infrastructure.Xray.Tests;

public sealed class ServerCountryLookupCacheTests
{
    [Fact]
    public async Task ReusesLookupAndEvictsLeastRecentlyUsedHost()
    {
        var calls = 0;
        var cache = new ServerCountryLookupCache(2);
        Task<string?> Lookup(string _) { calls++; return Task.FromResult<string?>("US"); }
        await cache.ResolveAsync("a", Lookup);
        await cache.ResolveAsync("A", Lookup);
        await cache.ResolveAsync("b", Lookup);
        await cache.ResolveAsync("c", Lookup);
        await cache.ResolveAsync("a", Lookup);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task NegativeResultExpiresAndCanceledWaiterDoesNotCancelSharedLookup()
    {
        var time = new Clock();
        var cache = new ServerCountryLookupCache(2, time);
        var calls = 0;
        Task<string?> Lookup(string _) => Task.FromResult<string?>(++calls == 1 ? null : "US");
        Assert.Null(await cache.ResolveAsync("a", Lookup));
        Assert.Null(await cache.ResolveAsync("a", Lookup));
        time.Now += TimeSpan.FromSeconds(31);
        Assert.Equal("US", await cache.ResolveAsync("a", Lookup));
        var blocked = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var first = cache.ResolveAsync("b", _ => blocked.Task, cancel.Token);
        var second = cache.ResolveAsync("b", _ => throw new InvalidOperationException());
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        blocked.SetResult("DE");
        Assert.Equal("DE", await second);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
