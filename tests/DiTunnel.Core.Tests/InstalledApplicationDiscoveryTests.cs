using DiTunnel.Core.Connection;

namespace DiTunnel.Core.Tests;

public sealed class InstalledApplicationDiscoveryTests
{
    [Fact]
    public async Task ReopeningDiscoversNewAndRemovedApplications()
    {
        IReadOnlyList<InstalledApplication> applications = [new("com.example.old", "Old")];
        Task<IReadOnlyList<InstalledApplication>> Load() => InstalledApplicationDiscovery.LoadFreshAsync(() => applications);
        Assert.Equal("com.example.old", Assert.Single(await Load()).Id);
        applications = [new("com.example.new", "New")];
        Assert.Equal("com.example.new", Assert.Single(await Load()).Id);
    }

    [Fact]
    public async Task FailureDoesNotPoisonNextDiscovery()
    {
        var calls = 0;
        IReadOnlyList<InstalledApplication> Query() => ++calls == 1
            ? throw new InvalidOperationException("temporary failure")
            : [new("com.example.app", "App")];
        await Assert.ThrowsAsync<InvalidOperationException>(() => InstalledApplicationDiscovery.LoadFreshAsync(Query));
        Assert.Equal("com.example.app", Assert.Single(await InstalledApplicationDiscovery.LoadFreshAsync(Query)).Id);
    }

    [Fact]
    public async Task AlreadyCancelledDiscoveryDoesNotCallPackageQuery()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var called = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InstalledApplicationDiscovery.LoadFreshAsync(() => { called = true; return []; }, cts.Token));
        Assert.False(called);
    }
}
