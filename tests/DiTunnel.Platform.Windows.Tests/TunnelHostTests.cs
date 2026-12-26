using System.Net;
using System.Text.Json.Nodes;
using DiTunnel.Core.Connection;
using DiTunnel.Platform.Windows.Network;

namespace DiTunnel.Platform.Windows.Tests;

public sealed class TunnelHostTests
{
    [Theory]
    [InlineData(SplitTunnelMode.ProxyAll)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    public async Task ActiveHttpsDefersWhenNeitherControlTargetCanUseTheVpn(SplitTunnelMode mode)
    {
        await using var fixture = new Fixture(mode: mode);
        using var host = fixture.Start();
        await ReadUntilAsync(host, "CONNECTED");
        var result = await host.ProbeActiveAsync(default);
        Assert.True(result.IsDeferred);
        Assert.Equal(("HTTPS", "TUN", "Unconfirmed", false), (result.Diagnostics!.Method,
            result.Diagnostics.Stage, result.Diagnostics.ErrorType, result.Diagnostics.ProfileConfirmed));
        host.RequestStop();
        Assert.Contains("STOPPED", await DrainAsync(host));
    }

    [Theory]
    [InlineData(SplitTunnelMode.BypassSelected)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    public async Task DomainZonesConnectWithoutInitialAddresses(SplitTunnelMode mode)
    {
        await using var fixture = new Fixture(mode: mode, selectedAddresses: false, domains: ["ru", "xn--p1ai"]);
        using var host = fixture.Start();
        await ReadUntilAsync(host, "CONNECTED");
        Assert.Contains(fixture.Network.Table, route => route.Prefix == "0.0.0.0/1");
        Assert.Empty(fixture.Network.ResolvedNames);
        host.RequestStop();
        Assert.Contains("STOPPED", await DrainAsync(host));
        Assert.Empty(fixture.Network.Table);
    }

    [Fact]
    public async Task DomainZonesAddRoutesForActualCachedHostsOnly()
    {
        await using var fixture = new Fixture(mode: SplitTunnelMode.BypassSelected, selectedAddresses: false, domains: ["ru", "xn--p1ai"]);
        fixture.Network.CachedDomains = ["asuproject.ru", "пример.рф", "example.org", "notru"];
        using var host = fixture.Start();
        await ReadUntilAsync(host, "SPLIT_ADDRESS_203.0.113.20");
        Assert.Equal(["asuproject.ru", "xn--e1afmkfd.xn--p1ai"], fixture.Network.ResolvedNames);
        Assert.Contains(fixture.Network.Table, route => route.Prefix == "203.0.113.20/32" && route.InterfaceIndex == 2);
        host.RequestStop();
        Assert.Contains("STOPPED", await DrainAsync(host));
        Assert.Empty(fixture.Network.Table);
    }
    [Fact]
    public async Task AdapterDnsFallbackReportsReadyAndUsesTheTunnelIdentity()
    {
        await using var fixture = new Fixture();
        fixture.Network.UseAdapterDns = true;
        using var host = fixture.Start();
        var events = new List<string>();
        while (await host.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) is { } line)
        {
            events.Add(line);
            if (line == "CONNECTED") break;
        }
        Assert.Contains("CONNECTED", events);
        Assert.Contains("DNS_INTERFACE_READY", events);
        Assert.Equal(42u, fixture.Network.DnsIndex);
        Assert.Equal(fixture.Options.Name, fixture.Network.DnsName);
        host.RequestStop();
        Assert.Contains("STOPPED", await DrainAsync(host));
        Assert.Equal(1, fixture.Network.CleanupCount);
    }

    [Fact]
    public async Task AdapterDnsVerificationFailureReportsItsCodeAndRollsBack()
    {
        await using var fixture = new Fixture();
        fixture.Network.DnsException = new DnsPolicyException("ADAPTER_VERIFY");
        using var host = fixture.Start();
        var events = await DrainAsync(host);
        Assert.Contains("ERROR_DNS_ADAPTER_VERIFY", events);
        Assert.Contains("ERROR_STAGE_DNS_RULE", events);
        Assert.DoesNotContain("CONNECTED", events);
        Assert.Contains("STOPPED", events);
        Assert.Empty(fixture.Network.Table);
        Assert.Equal(1, fixture.Network.CleanupCount);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplicationSelectionCapturesAllTrafficAndReleasesRoutes(bool withDomains)
    {
        await using var fixture = new Fixture(mode: SplitTunnelMode.ProxySelected, applications: true, selectedAddresses: withDomains);
        using var host = fixture.Start();
        await ReadUntilAsync(host, "CONNECTED");
        Assert.Contains(fixture.Network.Table, route => route.Prefix == "0.0.0.0/1");
        Assert.Contains(fixture.Network.Table, route => route.Prefix == "::/1");
        host.RequestStop();
        Assert.Contains("STOPPED", await DrainAsync(host));
        Assert.Empty(fixture.Network.Table);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BlockedTrafficOrWrongRouteRefusesConnectedStateAndRollsBack(bool blocked)
    {
        await using var fixture = new Fixture();
        fixture.Network.ProbeException = blocked
            ? new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AccessDenied)
            : new TunnelRouteException();
        var borrowed = new NetworkRoute("198.51.100.7/32", 2, "192.0.2.1");
        fixture.Network.Table.Add(borrowed);
        using var host = fixture.Start();
        var events = await DrainAsync(host);
        Assert.Contains(blocked ? "ERROR_NETWORK_ACCESS_DENIED" : "ERROR_PROBE_ROUTE", events);
        Assert.Contains("ERROR_STAGE_PROBE", events);
        Assert.DoesNotContain("CONNECTED", events);
        Assert.DoesNotContain("PROBE_WARNING", events);
        Assert.Contains("STOPPED", events);
        Assert.Equal(1, host.ExitCode);
        Assert.Equal([borrowed], fixture.Network.Table);
        Assert.Equal(1, fixture.Network.CleanupCount);
        Assert.True(fixture.Core.Stopped);
    }

    [Fact]
    public async Task ControlEndpointTimeoutKeepsWarningWithoutLoggingExceptionSecrets()
    {
        await using var fixture = new Fixture();
        fixture.Network.ProbeException = new TimeoutException("private profile credentials");
        using var host = fixture.Start();
        var events = new List<string>();
        while (await host.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) is { } line)
        {
            events.Add(line);
            if (line == "CONNECTED") break;
        }
        Assert.Contains("PROBE_WARNING", events);
        Assert.Contains("PROBE_EXCEPTION_TimeoutException", events);
        Assert.Contains("CONNECTED", events);
        Assert.DoesNotContain(events, line => line.Contains("private profile credentials"));
        host.RequestStop();
        Assert.Contains("STOPPED", await DrainAsync(host));
    }

    [Fact]
    public async Task RoutesWaitForWfpAndBorrowedRoutesSurviveDisconnect()
    {
        await using var fixture = new Fixture(protection: true);
        var borrowed = new NetworkRoute("192.0.2.11/32", 2, "192.0.2.1");
        fixture.Network.Table.Add(borrowed);
        using var host = fixture.Start();
        await ReadUntilAsync(host, "TUNNEL_INTERFACE_42");
        Assert.Single(fixture.Network.Table);
        Assert.Equal(borrowed, fixture.Network.Table.Single());
        await WindowsVpnEngine.PublishKillSwitchReadyAsync(fixture.Options.ProtectionReady!);
        Assert.False(File.Exists(fixture.Options.ProtectionReady + ".tmp"));
        await ReadUntilAsync(host, "CONNECTED");
        Assert.Contains(fixture.Network.Table, r => r.Prefix == "0.0.0.0/1");
        Assert.Contains(fixture.Network.Table, r => r.Prefix == "8000::/1");
        host.RequestStop();
        Assert.Contains("STOPPED", await DrainAsync(host));
        Assert.Equal([borrowed], fixture.Network.Table);
        Assert.True(fixture.Core.Stopped);
        Assert.False(File.Exists(fixture.Options.Config));
    }

    [Theory]
    [InlineData("DNS_RULE")]
    [InlineData("DNS_CACHE")]
    [InlineData("ADDRESSES")]
    [InlineData("ROUTES")]
    public async Task PartialStartupIsRolledBackAndReportsTheFailingStage(string stage)
    {
        await using var fixture = new Fixture();
        fixture.Network.FailingStage = stage;
        using var host = fixture.Start();
        var events = await DrainAsync(host);
        Assert.Contains("ERROR_STAGE_" + stage, events);
        Assert.Contains("STOPPED", events);
        Assert.Empty(fixture.Network.Table);
        Assert.Equal(1, fixture.Network.CleanupCount);
        Assert.True(fixture.Core.Stopped);
    }

    [Fact]
    public async Task CorporateDnsPrecheckRefusalDoesNotStartACoreOrDeletePolicies()
    {
        await using var fixture = new Fixture();
        fixture.Network.FailingStage = "PRECHECK";
        using var host = fixture.Start();
        var events = await DrainAsync(host);
        Assert.Contains("ERROR_DNS_POLICY", events);
        Assert.Equal(0, fixture.CoreStarts);
        Assert.Equal(0, fixture.Network.CleanupCount);
        Assert.Empty(fixture.Network.Table);
    }

    [Fact]
    public async Task DnsPrecheckFailureReportsOperationAndNumericCodeWithoutExceptionSecrets()
    {
        await using var fixture = new Fixture();
        fixture.Network.PrecheckException = new System.Runtime.InteropServices.COMException(
            "private profile credentials", unchecked((int)0x80041003));
        using var host = fixture.Start();
        var events = await DrainAsync(host);
        Assert.Contains("ERROR_PRECHECK_DNS", events);
        Assert.Contains("ERROR_EXCEPTION_COMException", events);
        Assert.Contains("ERROR_HRESULT_80041003", events);
        Assert.DoesNotContain(events, message => message.Contains("private profile credentials", StringComparison.Ordinal));
        Assert.Contains("STOPPED", events);
        Assert.Equal(0, fixture.CoreStarts);
        Assert.Equal(0, fixture.Network.CleanupCount);
    }

    [Fact]
    public async Task CancellationWhileWaitingForWfpRollsBackPhysicalServerRoute()
    {
        await using var fixture = new Fixture(protection: true);
        using var host = fixture.Start();
        await ReadUntilAsync(host, "TUNNEL_INTERFACE_42");
        host.RequestStop();
        var events = await DrainAsync(host);
        Assert.Contains("CANCELLED", events);
        Assert.Contains("STOPPED", events);
        Assert.Empty(fixture.Network.Table);
        Assert.True(fixture.Core.Stopped);
    }

    [Theory]
    [InlineData(2u, "192.0.2.1", "192.0.2.6")]
    [InlineData(2u, "192.0.2.2", "192.0.2.5")]
    [InlineData(3u, "192.0.2.1", "192.0.2.5")]
    public async Task UplinkChangePreservesProtectionAcrossRollback(uint interfaceIndex, string gateway, string address)
    {
        await using var fixture = new Fixture(protection: true);
        await File.WriteAllTextAsync(fixture.Options.ProtectionReady!, "READY");
        using var host = fixture.Start();
        await ReadUntilAsync(host, "CONNECTED");
        fixture.Network.Uplink = new(interfaceIndex, gateway, address);
        var events = await DrainAsync(host);
        Assert.Contains("ERROR_NETWORK_CHANGED", events);
        Assert.Contains("STOPPED", events);
        Assert.Equal("READY", await File.ReadAllTextAsync(Path.Combine(fixture.Directory, "preserve-kill-switch")));
        Assert.Empty(fixture.Network.Table);
    }

    [Fact]
    public async Task FailedPhysicalRouteRemovalDoesNotClaimSuccessfulCleanup()
    {
        await using var fixture = new Fixture();
        using var host = fixture.Start();
        await ReadUntilAsync(host, "CONNECTED");
        fixture.Network.FailRemoval = true;
        host.RequestStop();
        var events = await DrainAsync(host);
        Assert.Contains("ERROR_CLEANUP", events);
        Assert.DoesNotContain("STOPPED", events);
        Assert.True(fixture.Core.Stopped);
    }

    [Theory]
    [InlineData(SplitTunnelMode.ProxyAll)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    [InlineData(SplitTunnelMode.BypassSelected)]
    public async Task PrivateDnsIsAlwaysRoutedThroughTheTunnel(SplitTunnelMode mode)
    {
        await using var fixture = new Fixture(mode: mode);
        using var host = fixture.Start();
        await ReadUntilAsync(host, "CONNECTED");
        Assert.Contains(fixture.Network.Table, r => r.Prefix == "10.20.30.1/32" && r.InterfaceIndex == 42);
        Assert.Equal(["10.20.30.1"], fixture.Network.DnsServers!);
        if (mode == SplitTunnelMode.ProxySelected) Assert.DoesNotContain(fixture.Network.Table, r => r.Prefix == "0.0.0.0/1");
        host.RequestStop();
        await DrainAsync(host);
    }

    [Fact]
    public async Task AmneziaHopKeepsLoopbackWhileDirectOutboundBindsToPhysicalAddress()
    {
        await using var fixture = new Fixture(amnezia: true);
        using var host = fixture.Start();
        await ReadUntilAsync(host, "CONNECTED");
        var config = JsonNode.Parse(await File.ReadAllTextAsync(fixture.Options.Config))!;
        var proxy = config["outbounds"]![0]!;
        Assert.Null(proxy["sendThrough"]);
        Assert.Equal(24567, (int)proxy["settings"]!["servers"]![0]!["port"]!);
        Assert.Equal("192.0.2.5", (string?)config["outbounds"]![1]!["sendThrough"]);
        var awg = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Directory, "amneziawg.json")))!;
        Assert.Equal("192.0.2.5", (string?)awg["sourceAddress"]);
        Assert.Equal(2, (int)awg["sourceInterface"]!);
        host.RequestStop();
        Assert.Contains("STOPPED", await DrainAsync(host));
        Assert.False(File.Exists(Path.Combine(fixture.Directory, "amneziawg.json")));
    }

    private static async Task ReadUntilAsync(WindowsTunnelHost host, string expected)
    {
        var events = new List<string>();
        while (await host.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) is { } line)
        {
            events.Add(line);
            if (line == expected) return;
        }
        Assert.Fail("Missing event: " + expected + "; " + string.Join(", ", events));
    }

    [Theory]
    [InlineData(SplitTunnelMode.ProxyAll)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    [InlineData(SplitTunnelMode.BypassSelected)]
    public async Task Ipv4OnlyAwgDoesNotAdvertiseIpv6ButStillInterceptsIt(SplitTunnelMode mode)
    {
        await using var fixture = new Fixture(amnezia: true, ipv6: false, mode: mode);
        using var host = fixture.Start();
        await ReadUntilAsync(host, "CONNECTED");
        Assert.Equal(new[] { "172.31.255.1" }, fixture.Network.Addresses);
        Assert.Contains(fixture.Network.Table, route => route.Prefix == "::/1" && route.InterfaceIndex == 42);
        Assert.Contains(fixture.Network.Table, route => route.Prefix == "8000::/1" && route.InterfaceIndex == 42);
        host.RequestStop();
        await DrainAsync(host);
        Assert.Empty(fixture.Network.Table);
    }
    [Fact]
    public async Task OtherVpnKeepsItsDnsAndPreexistingRoutes()
    {
        await using var fixture = new Fixture();
        fixture.Network.HasOtherVpn = true;
        fixture.Network.PrecheckException = new InvalidOperationException("Corporate default DNS is not ours");
        var corporate = new NetworkRoute("10.0.0.0/8", 71, "0.0.0.0");
        fixture.Network.Table.Add(corporate);
        using var host = fixture.Start();
        await ReadUntilAsync(host, "CONNECTED");
        Assert.Null(fixture.Network.DnsServers);
        Assert.Contains(corporate, fixture.Network.Table);
        host.RequestStop();
        await DrainAsync(host);
        Assert.Equal(corporate, Assert.Single(fixture.Network.Table));
    }

    [Fact]
    public async Task StartingOpenVpnAfterDiTunnelReleasesOnlyOurDns()
    {
        await using var fixture = new Fixture();
        using var host = fixture.Start();
        await ReadUntilAsync(host, "CONNECTED");
        Assert.NotNull(fixture.Network.DnsServers);
        fixture.Network.HasOtherVpn = true;
        await ReadUntilAsync(host, "CORPORATE_DNS_PRESERVED");
        Assert.Equal(1, fixture.Network.CleanupCount);
        Assert.DoesNotContain(fixture.Network.Table, route => route.Prefix == "10.20.30.1/32" && route.InterfaceIndex == 42);
        host.RequestStop();
        await DrainAsync(host);
    }

    [Fact]
    public async Task SelectedDestinationInsideCorporateRouteDoesNotGetAnOverridingHostRoute()
    {
        await using var fixture = new Fixture(mode: SplitTunnelMode.BypassSelected);
        fixture.Network.HasOtherVpn = true;
        fixture.Network.CorporateDestination = true;
        using var host = fixture.Start();
        await ReadUntilAsync(host, "CONNECTED");
        Assert.DoesNotContain(fixture.Network.Table, route => route.Prefix == "203.0.113.20/32");
        host.RequestStop();
        await DrainAsync(host);
    }

    [Fact]
    public async Task RotatingDirectDomainSnapshotRevokesBeforeRouteRemovalAndGrantsAfterInstall()
    {
        await using var fixture = new Fixture(protection: true, mode: SplitTunnelMode.BypassSelected,
            domains: ["203.0.113.20", "example.org"]);
        var rotating = IPAddress.Parse("203.0.113.21");
        fixture.Network.Resolve = _ => [Volatile.Read(ref rotating)];
        var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<(string[] Permitted, string[] Routes)>();
        using var host = fixture.Start((snapshot, _) =>
        {
            var permitted = snapshot.Select(a => a.ToString()).Order().ToArray();
            var routes = fixture.Network.Table.Select(r => r.Prefix).ToArray();
            calls.Add((permitted, routes));
            if (permitted.Contains("203.0.113.21")) initial.TrySetResult();
            if (permitted.Contains("203.0.113.22")) updated.TrySetResult();
            return Task.CompletedTask;
        });
        await ReadUntilAsync(host, "TUNNEL_INTERFACE_42");
        await WindowsVpnEngine.PublishKillSwitchReadyAsync(fixture.Options.ProtectionReady!);
        await initial.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Volatile.Write(ref rotating, IPAddress.Parse("203.0.113.22"));
        await updated.Task.WaitAsync(TimeSpan.FromSeconds(8));
        host.RequestStop();
        await DrainAsync(host);
        Assert.Contains(calls, call => call.Permitted.SequenceEqual(new[] { "203.0.113.20" }) && call.Routes.Contains("203.0.113.21/32"));
        Assert.Contains(calls, call => call.Permitted.SequenceEqual(new[] { "203.0.113.20", "203.0.113.22" }) &&
            call.Routes.Contains("203.0.113.22/32") && !call.Routes.Contains("203.0.113.21/32"));
    }

    private static async Task<List<string>> DrainAsync(WindowsTunnelHost host)
    {
        var events = new List<string>();
        while (await host.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) is { } line) events.Add(line);
        await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        return events;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal string Directory { get; } = Path.Combine(Path.GetTempPath(), "DiTunnel-native-test-" + Guid.NewGuid().ToString("N"));
        internal FakeNetwork Network { get; } = new();
        internal FakeCore Core { get; } = new();
        internal TunnelHostOptions Options { get; }
        internal int CoreStarts;
        private WindowsTunnelHost? host;
        internal Fixture(bool protection = false, SplitTunnelMode mode = SplitTunnelMode.ProxyAll, bool amnezia = false, bool ipv6 = true, bool applications = false, bool selectedAddresses = true, string[]? domains = null)
        {
            System.IO.Directory.CreateDirectory(Directory);
            var config = Path.Combine(Directory, "config.json");
            File.WriteAllText(config, """{"inbounds":[{"tag":"tun","settings":{"autoOutboundsInterface":"auto"}}],"outbounds":[{"tag":"proxy","protocol":"socks","settings":{"servers":[{"address":"127.0.0.1","port":0}]}},{"tag":"direct"}]}""");
            File.WriteAllText(Path.Combine(Directory, "amneziawg.json"), "{}");
            Options = new("synthetic-xray", config, IPAddress.Parse("192.0.2.11"), "DiTunnel-test", mode,
                selectedAddresses ? [IPAddress.Parse("203.0.113.20")] : [], domains ?? [], protection ? Path.Combine(Directory, "kill-switch.ready") : null,
                amnezia ? "synthetic-awg" : null, ["10.20.30.1"], SupportsIpv6: ipv6, SplitProcesses: applications ? ["synthetic.exe"] : []);
        }
        internal WindowsTunnelHost Start(Func<IPAddress[], CancellationToken, Task>? synchronize = null) => host = new(Options, Network, (path, _) =>
        {
            Interlocked.Increment(ref CoreStarts);
            if (path == "synthetic-awg") File.WriteAllText(Path.Combine(Directory, "amneziawg.ready"), "24567");
            return Core;
        }, synchronize);
        public async ValueTask DisposeAsync()
        {
            if (host is { HasExited: false }) { host.RequestStop(); await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); host.Dispose(); }
            // Only the explicitly created fixture directory is removed.
            foreach (var path in System.IO.Directory.GetFiles(Directory)) File.Delete(path);
            System.IO.Directory.Delete(Directory);
        }
    }
    private sealed class FakeCore : ITunnelCore
    {
        public bool HasExited => false;
        public int ExitCode => 0;
        internal bool Stopped;
        public Task StopAsync() { Stopped = true; return Task.CompletedTask; }
    }
    private sealed class FakeNetwork : ITunnelNetwork
    {
        public bool HasOtherVpn { get; set; }
        internal bool CorporateDestination;
        public bool IsCorporateDestination(IPAddress address) => CorporateDestination;
        internal PhysicalUplink Uplink = new(2, "192.0.2.1", "192.0.2.5");
        internal readonly List<NetworkRoute> Table = [];
        internal string? FailingStage;
        internal Exception? PrecheckException;
        internal Exception? ProbeException;
        internal Exception? DnsException;
        internal bool UseAdapterDns;
        internal uint DnsIndex;
        internal string? DnsName;
        internal bool FailRemoval;
        internal int CleanupCount;
        internal string[]? DnsServers;
        internal List<string> Addresses { get; } = [];
        internal List<string> ResolvedNames { get; } = [];
        internal string[] CachedDomains = [];
        internal Func<string, IPAddress[]> Resolve = _ => [IPAddress.Parse("203.0.113.20")];
        public void PrecheckDns()
        {
            if (PrecheckException is not null) throw PrecheckException;
            if (FailingStage == "PRECHECK") throw new ForeignDnsPolicyException();
        }
        public PhysicalUplink FindUplink() => Uplink;
        public Task<IAsyncDisposable> AcquireServerRouteAsync(IPAddress address, PhysicalUplink uplink, CancellationToken token)
        {
            var route = new NetworkRoute(address + "/32", uplink.InterfaceIndex, uplink.NextHop);
            return Task.FromResult<IAsyncDisposable>(new FakeLease(this, AddRoute(route) ? route : null));
        }
        public IReadOnlyList<NetworkRoute> Routes() => Table;
        public bool AddRoute(NetworkRoute route)
        {
            if (FailingStage == "ROUTES" && route.InterfaceIndex == 42) throw new InvalidOperationException();
            if (Table.Contains(route)) return false;
            Table.Add(route); return true;
        }
        public void RemoveRoute(NetworkRoute route) { if (FailRemoval && route.InterfaceIndex == 2) throw new InvalidOperationException(); Table.Remove(route); }
        public uint FindTunnel(string name) => 42;
        public Task AddAddressAsync(uint index, string address, byte prefix, CancellationToken token)
        {
            if (FailingStage == "ADDRESSES") return Task.FromException(new InvalidOperationException());
            Addresses.Add(address);
            return Task.CompletedTask;
        }
        public void SetMetric(uint index, bool ipv6) { }
        public bool InstallDns(uint tunnelIndex, string tunnelName, string[] servers)
        {
            if (DnsException is not null) throw DnsException;
            if (FailingStage == "DNS_RULE") throw new InvalidOperationException();
            DnsServers = servers; DnsIndex = tunnelIndex; DnsName = tunnelName; return UseAdapterDns;
        }
        public void FlushDns() { if (FailingStage == "DNS_CACHE") throw new InvalidOperationException(); }
        public void CleanupDns() => CleanupCount++;
        public IReadOnlyList<string> CachedNames() => CachedDomains;
        public Task<IPAddress[]> ResolveAsync(string name, CancellationToken token)
        {
            ResolvedNames.Add(name);
            return Task.FromResult(Resolve(name));
        }
        public Task ProbeAsync(uint tunnelIndex, bool ipv6, CancellationToken token) => ProbeException is null ? Task.CompletedTask : Task.FromException(ProbeException);
        private sealed class FakeLease(FakeNetwork network, NetworkRoute? owned) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() { if (owned is not null) network.RemoveRoute(owned); return ValueTask.CompletedTask; }
        }
    }
}
