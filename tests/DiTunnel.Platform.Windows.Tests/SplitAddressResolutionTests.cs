using System.Net;
using System.Net.Sockets;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;

namespace DiTunnel.Platform.Windows.Tests;

public sealed class SplitAddressResolutionTests
{
    [Fact]
    public void RetainedProtectionDoesNotReuseAnotherProfilesEndpoint()
    {
        var failed = new ImportedProfile("Server", "AmneziaWG", "Endpoint = 192.0.2.1:51820");
        var cached = new WindowsVpnEngine.ReconnectTarget(failed, IPAddress.Parse("192.0.2.1"));
        var replacement = failed with { Content = "Endpoint = 203.0.113.2:51820" };
        Assert.Equal(cached.Address, cached.AddressFor(failed with { Name = "Renamed" }));
        Assert.Null(cached.AddressFor(replacement));
        Assert.Null(cached.AddressFor(failed with { Kind = "Other" }));
        var pending = new WindowsVpnEngine.ReconnectTarget(replacement, cached.AddressFor(replacement));
        Assert.Null(pending.AddressFor(replacement));
    }

    [Theory]
    [InlineData(SplitTunnelMode.BypassSelected)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    public async Task ProtectedSwitchReusesSplitAddressesAfterOldTunnelStopsAndOnRetry(SplitTunnelMode mode)
    {
        var address = IPAddress.Parse("203.0.113.20");
        var policy = new SplitTunnelPolicy(mode, ["org", "split.invalid"], []);
        var oldTunnelRunning = true;
        var queries = new List<string>();
        Task<IPAddress[]> Resolve(string name, CancellationToken token)
        {
            queries.Add(name);
            return oldTunnelRunning
                ? Task.FromResult(new[] { address, IPAddress.IPv6Loopback, address })
                : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.TimedOut));
        }

        var routes = new WindowsVpnEngine.SplitRoutePlan(policy, Resolve);
        var prepared = await routes.ResolveAsync(default);
        Assert.Equal([address], prepared.Addresses);
        if (mode == SplitTunnelMode.BypassSelected) Assert.Equal([address], prepared.DirectAddresses);
        else Assert.Empty(prepared.DirectAddresses);
        oldTunnelRunning = false;

        var attempts = 0;
        await ConnectionAttempts.RunAsync(async (attempt, token) =>
        {
            attempts++;
            var current = await routes.ResolveAsync(token);
            Assert.Equal(prepared.Addresses, current.Addresses);
            Assert.Equal(prepared.DirectAddresses, current.DirectAddresses);
            if (attempt == 1) throw new TimeoutException();
        }, (_, _, _) => Task.CompletedTask, default);
        Assert.Equal(2, attempts);
        Assert.Equal(["split.invalid"], queries);

        // A separate connection must not inherit the previous switch's permissions.
        var next = new WindowsVpnEngine.SplitRoutePlan(policy, Resolve);
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.ResolveAsync(default));
        Assert.Equal(2, queries.Count);
    }

    [Fact]
    public async Task PreparedSwitchStillHonorsCancellation()
    {
        var routes = new WindowsVpnEngine.SplitRoutePlan(
            new(SplitTunnelMode.BypassSelected, ["split.invalid"], []),
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("203.0.113.20") }));
        await routes.ResolveAsync(default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => routes.ResolveAsync(new CancellationToken(true)));
    }

    [Theory]
    [InlineData(SplitTunnelMode.BypassSelected)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    public async Task ZonesDoNotRequireAddressRecords(SplitTunnelMode mode)
    {
        var addresses = await WindowsVpnEngine.ResolveSplitAddressesAsync(new(mode, ["ru", "рф", "org"], []), default,
            (_, _) => throw new InvalidOperationException("A suffix must not be resolved as a host"));
        Assert.Empty(addresses);
    }

    [Fact]
    public async Task MixedRulesResolveOnlyHostsAndKeepUniqueIpv4Addresses()
    {
        var names = new List<string>();
        var ip = IPAddress.Parse("203.0.113.20");
        var addresses = await WindowsVpnEngine.ResolveSplitAddressesAsync(new(SplitTunnelMode.BypassSelected,
            ["ru", "рф", "пример.рф", "203.0.113.20"], []), default, (name, _) =>
            {
                names.Add(name);
                return Task.FromResult(new[] { ip, IPAddress.IPv6Loopback });
            });
        Assert.Equal(["xn--e1afmkfd.xn--p1ai", "203.0.113.20"], names);
        Assert.Equal([ip], addresses);
    }

    [Fact]
    public async Task UnresolvableHostsStillReportAnError()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => WindowsVpnEngine.ResolveSplitAddressesAsync(
            new(SplitTunnelMode.BypassSelected, ["missing.invalid"], []), default,
            (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound))));
    }

    [Fact]
    public async Task CancellationIsNotSwallowed()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WindowsVpnEngine.ResolveSplitAddressesAsync(
            new(SplitTunnelMode.BypassSelected, ["example.org"], []), cancellation.Token,
            (_, token) => Task.FromCanceled<IPAddress[]>(token)));
    }
}
