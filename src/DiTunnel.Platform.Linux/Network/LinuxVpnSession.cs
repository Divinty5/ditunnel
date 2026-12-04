using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;
using DiTunnel.Infrastructure.Xray;

namespace DiTunnel.Platform.Linux.Network;

public interface ILinuxVpnSession : IAsyncDisposable
{
    Task StartAsync(ImportedProfile profile, CancellationToken token);
    Task WaitForExitAsync(CancellationToken token);
    bool IsProtectionActive => false;
    string StartupStage => "TUN";
    Task StartAsync(ImportedProfile profile, LinuxVpnPolicy policy, CancellationToken token) => StartAsync(profile, token);
    Task ReleaseProtectionAsync() => Task.CompletedTask;
    Task PrepareAsync(ImportedProfile profile, LinuxVpnPolicy policy, CancellationToken token) => Task.CompletedTask;
    Task<ServerProbeResult?> ProbeProfileAsync(ServerProbeMode mode, CancellationToken token) => Task.FromResult<ServerProbeResult?>(null);
    Task<ServerProbeResult> VerifyStartupAsync(CancellationToken token) => Task.FromResult(ProbePolicy.ActiveTunnelDeferred("Linux"));
    Task<ServerProbeResult> ProbeActiveTunnelAsync(CancellationToken token) =>
        Task.FromResult(ProbePolicy.ActiveTunnelDeferred("Linux"));
}

[SupportedOSPlatform("linux")]
public sealed class LinuxVpnSession(string runtimeDirectory, string stateDirectory, ILinuxNetworkCommands commands, LinuxEndpointResolver? endpoints = null) : ILinuxVpnSession
{
    private string owner = Guid.NewGuid().ToString("N");
    private readonly LinuxEndpointResolver endpoints = endpoints ?? new();
    private LinuxRouteLease? routes;
    private XrayProcessManager? xray;
    private LinuxRuntimeServerProbe.AwgLease? bridge;
    private string? directory;
    private bool journalWritten;
    private LinuxKillSwitch? protection;
    private Func<CancellationToken, Task<ServerProbeResult>>? probeTunnel;
    public bool IsProtectionActive => protection?.Active == true;
    public string StartupStage { get; private set; } = "Профиль";
    private string Journal => Path.Combine(stateDirectory, "vpn-owner.json");

    public Task StartAsync(ImportedProfile profile, CancellationToken token) => StartAsync(profile, LinuxVpnPolicy.Default, token);
    public async Task PrepareAsync(ImportedProfile profile, LinuxVpnPolicy policy, CancellationToken token)
    {
        policy.Validate();
        _ = await endpoints.ResolveAsync(profile, policy.Ipv4Only, token).ConfigureAwait(false);
    }

    public async Task StartAsync(ImportedProfile profile, LinuxVpnPolicy policy, CancellationToken token)
    {
        policy.Validate();
        if (policy.Mode != SplitTunnelMode.ProxyAll && policy.Processes.Length > 0 && !LinuxXrayProcessSupport.IsAvailable(runtimeDirectory))
            throw new NotSupportedException("Для правил приложений нужен обновлённый Linux runtime Di-Tunnel.");
        if (File.Exists(Journal))
        {
            // Only a validated, root-owned KS journal can be adopted for a protected
            // reconnect. Preflight below still rejects any leftover routes or links.
            var bytes = await File.ReadAllBytesAsync(Journal, token).ConfigureAwait(false);
            if (bytes.Length > 1024) throw new InvalidOperationException("Некорректный журнал владения.");
            var data = JsonNode.Parse(bytes)!;
            var previous = (string?)data["owner"];
            if ((int?)data["version"] != 2 || (bool?)data["killSwitch"] != true || previous is null || !Guid.TryParseExact(previous, "N", out _))
                throw new InvalidOperationException("Необходимо восстановить предыдущую сессию.");
            owner = previous;
            protection = new(commands as ILinuxFirewallCommands ?? throw new InvalidOperationException(), owner);
            if (!await protection.ExistsAsync(token)) throw new InvalidOperationException("Необходимо восстановить предыдущую сессию.");
            journalWritten = true;
        }
        var runtime = new LinuxRuntimeServerProbe(runtimeDirectory, stateDirectory);
        var executable = runtime.VerifyRuntime("xray");
        var awg = AmneziaWgProfileConverter.IsAmneziaWg(profile) ? AmneziaWgProfileConverter.Convert(profile) : null;
        var converted = awg is null ? XrayProfileConverter.Convert(profile) : null;
        StartupStage = "DNS сервера";
        var address = await endpoints.ResolveAsync(profile, policy.Ipv4Only, token, protectedRetry: protection is not null).ConfigureAwait(false);
        StartupStage = "Проверка маршрутов";
        var name = "dtn" + owner[..10];
        routes = new(commands, name, owner);
        await routes.PreflightAsync(token).ConfigureAwait(false);
        if (!journalWritten && File.Exists(Journal)) throw new InvalidOperationException("Необходимо восстановить предыдущую сессию.");
        // Write intent before the first mutation. This journal contains no endpoint or credentials.
        token.ThrowIfCancellationRequested();
        var temporaryJournal = Path.Combine(stateDirectory, "vpn-owner-" + owner + ".tmp");
        try
        {
            if (!journalWritten)
            {
                await LinuxRuntimeServerProbe.WritePrivateAsync(temporaryJournal, new JsonObject { ["version"] = 2, ["owner"] = owner, ["killSwitch"] = policy.KillSwitch }.ToJsonString(), CancellationToken.None).ConfigureAwait(false);
                File.Move(temporaryJournal, Journal, overwrite: false);
                journalWritten = true;
            }
        }
        finally { File.Delete(temporaryJournal); }
        directory = Path.Combine(stateDirectory, "vpn-" + owner);
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        StartupStage = "Kill switch";
        if (policy.KillSwitch || protection is not null)
        {
            protection = new(commands as ILinuxFirewallCommands ?? throw new InvalidOperationException("nftables недоступен."), owner);
            await protection.ActivateAsync(name, address, awg?.ServerPort ?? converted!.ServerPort,
                awg is not null ? KillSwitchTransportProtocol.Udp : converted!.ServerTransport, policy.AllowLan, token);
        }
        StartupStage = awg is null ? "Xray" : "AmneziaWG";
        bridge = awg is null ? null : await runtime.StartAwgAsync(awg, address, directory, token, LinuxRouteLease.Mark).ConfigureAwait(false);
        StartupStage = "Xray";
        var configuration = (bridge?.Proxy ?? converted!).WithIpv4Only(policy.Ipv4Only);
        var dns = XrayProfileConfiguration.DnsServersFor(policy.Ipv4Only, awg?.DnsServers ?? new[] { "1.1.1.1", "1.0.0.1" });
        var config = BuildConfiguration(configuration, address, name, dns, policy);
        var path = Path.Combine(directory, "xray.json");
        await LinuxRuntimeServerProbe.WritePrivateAsync(path, config, token).ConfigureAwait(false);
        xray = new(new XrayOptions { ExecutablePath = executable, WorkingDirectory = runtimeDirectory,
            ValidateConfigurationBeforeStart = false, ProcessLifetimeFactory = static process => new LinuxProcessLifetime(process) });
        // Xray's '-test' opens TUN; never run it as a read-only validation.
        var reason = XrayStartupReason.Unknown;
        xray.LogReceived += entry => { var value = XrayStartupFailure.Classify(entry.Message); if (value != XrayStartupReason.Unknown) reason = value; };
        try { await xray.StartAsync(path, token).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested && reason != XrayStartupReason.Unknown) { throw new XrayStartupException(reason); }
        StartupStage = "TUN";
        await routes.ClaimLinkAsync(token).ConfigureAwait(false);
        StartupStage = "Маршруты и DNS";
        await routes.ActivateAsync(dns, token).ConfigureAwait(false);
        StartupStage = "Работа VPN";
        if (!xray.IsRunning || bridge is { IsRunning: false }) throw new InvalidOperationException("Ядро VPN завершилось.");
        // Disabling KS during a settings handoff takes effect only after the new
        // tunnel is ready. Failures before this point retain the old protection.
        if (!policy.KillSwitch && protection is not null)
        {
            await protection.ReleaseAsync(token).ConfigureAwait(false);
            var data = new JsonObject { ["version"] = 2, ["owner"] = owner, ["killSwitch"] = false };
            await LinuxRuntimeServerProbe.WritePrivateAsync(temporaryJournal, data.ToJsonString(), CancellationToken.None).ConfigureAwait(false);
            File.Move(temporaryJournal, Journal, overwrite: true);
        }
        probeTunnel = cancellation => DesktopTunnelProbe.CheckAsync("Linux", policy.Split,
            configuration.SupportsIpv4, configuration.SupportsIpv6,
            !policy.Ipv4Only || configuration.IsLocalProxy || policy.Mode == SplitTunnelMode.ProxySelected ? dns : [],
            target => !target.Equals(address), socket => BindTunnelSocket(socket, name), cancellation);
    }

    public async Task<ServerProbeResult?> ProbeProfileAsync(ServerProbeMode mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var active = bridge;
        if (active is null) return null;
        var handshake = active.Handshake;
        var runtime = new LinuxRuntimeServerProbe(runtimeDirectory, stateDirectory).VerifyRuntime("xray");
        var result = await XrayServerProbe.ProbeAsync(active.Proxy, IPAddress.Loopback, runtime, token,
            useHttps: mode == ServerProbeMode.Https, tcpOnly: mode == ServerProbeMode.Fast,
            processLifetimeFactory: static process => new LinuxProcessLifetime(process), platform: "Linux").ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return DesktopAwgDiagnostics.Attach(result, handshake);
    }

    public Task<ServerProbeResult> VerifyStartupAsync(CancellationToken token) => ProbeActiveTunnelAsync(token);

    public async Task<ServerProbeResult> ProbeActiveTunnelAsync(CancellationToken token)
    {
        var active = bridge;
        var handshake = active is null ? null : await active.WaitHandshakeAsync(token).ConfigureAwait(false);
        if (routes is not { } lease || probeTunnel is not { } probe)
            return ProbePolicy.ActiveTunnelDeferred("Linux");
        try { await lease.VerifyLinkAsync(token).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested) { return ProbePolicy.ActiveTunnelDeferred("Linux"); }
        return DesktopAwgDiagnostics.Attach(await probe(token).ConfigureAwait(false), active?.Handshake, handshake);
    }

    private static void BindTunnelSocket(Socket socket, string name)
    {
        const int solSocket = 1, soBindToDevice = 25;
        socket.SetRawSocketOption(solSocket, soBindToDevice, Encoding.ASCII.GetBytes(name + "\0"));
        var source = socket.AddressFamily == AddressFamily.InterNetwork ? LinuxRouteLease.Ipv4Address : LinuxRouteLease.Ipv6Address;
        socket.Bind(new IPEndPoint(IPAddress.Parse(source), 0));
    }

    public static string BuildConfiguration(XrayProfileConfiguration configuration, IPAddress endpoint, string name, IReadOnlyList<string> dns, LinuxVpnPolicy? policy = null)
    {
        policy ??= LinuxVpnPolicy.Default;
        policy.Validate();
        configuration = configuration.WithIpv4Only(policy.Ipv4Only);
        dns = XrayProfileConfiguration.DnsServersFor(policy.Ipv4Only, dns);
        var config = JsonNode.Parse(configuration.Build(endpoint.ToString(), tun: true, tunnelName: name, dnsServers: dns,
            splitTunnel: policy.Split, blockAds: policy.BlockAds, strictAdBlocking: policy.StrictAds))!;
        config["inbounds"]![0]!["settings"]!.AsObject().Remove("autoOutboundsInterface");
        config["log"]!["loglevel"] = "none";
        if (policy.KillSwitch && policy.AllowLan)
        {
            var outbounds = config["outbounds"]!.AsArray();
            if (!outbounds.Any(value => (string?)value?["tag"] == "direct"))
                outbounds.Add(new JsonObject { ["tag"] = "direct", ["protocol"] = "freedom", ["settings"] = new JsonObject() });
            var lanRuleIndex = configuration.Ipv4Only ? 3 : !configuration.SupportsIpv4 || !configuration.SupportsIpv6 ? 1 : 0;
            config["routing"]!["rules"]!.AsArray().Insert(lanRuleIndex, new JsonObject
            {
                ["ip"] = new JsonArray("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "fc00::/7", "fe80::/10"),
                ["outboundTag"] = "direct"
            });
        }
        foreach (var outbound in config["outbounds"]!.AsArray().OfType<JsonObject>())
        {
            if (configuration.IsLocalProxy && (string?)outbound["tag"] == "proxy" || (string?)outbound["protocol"] == "blackhole") continue;
            var stream = outbound["streamSettings"] as JsonObject;
            if (stream is null) outbound["streamSettings"] = stream = new();
            var sockopt = stream["sockopt"] as JsonObject;
            if (sockopt is null) stream["sockopt"] = sockopt = new();
            sockopt["mark"] = (string?)outbound["protocol"] == "freedom" ? LinuxRouteLease.DirectMark : LinuxRouteLease.Mark;
        }
        // Force VPN DNS before user split rules, including a selected DNS server IP.
        if (!policy.Ipv4Only)
            config["routing"]!["rules"]!.AsArray().Insert(0, new JsonObject { ["ip"] = new JsonArray(dns.Select(value => (JsonNode?)value).ToArray()), ["outboundTag"] = "proxy" });
        if (!policy.Ipv4Only)
            config["routing"]!["rules"]!.AsArray().Insert(0, new JsonObject { ["network"] = "tcp,udp", ["port"] = "53", ["outboundTag"] = "proxy" });
        return config.ToJsonString();
    }

    public async Task WaitForExitAsync(CancellationToken token)
    {
        var ticks = 0;
        while (xray is { IsRunning: true } && bridge is not { IsRunning: false })
        {
            await Task.Delay(100, token).ConfigureAwait(false);
            if (protection is not null && ++ticks % 10 == 0 && !await protection.ExistsAsync(token))
                throw new InvalidOperationException("Правила kill switch исчезли.");
        }
        throw new InvalidOperationException("Ядро VPN неожиданно завершилось.");
    }

    public async ValueTask DisposeAsync()
    {
        var failures = new List<Exception>();
        async Task Attempt(Func<Task> action) { try { await action().ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); } }
        // Cleanup ignores the caller's cancellation and runs while TUN still exists.
        if (journalWritten && routes is not null) await Attempt(() => routes.RollbackAsync(CancellationToken.None));
        if (xray is not null) await Attempt(async () => { await xray.DisposeAsync().ConfigureAwait(false); xray = null; });
        if (bridge is not null) await Attempt(async () => { await bridge.DisposeAsync().ConfigureAwait(false); bridge = null; });
        if (directory is not null && Directory.Exists(directory)) await Attempt(() => { Directory.Delete(directory, true); return Task.CompletedTask; });
        if (failures.Count > 0) throw new AggregateException("Не удалось полностью очистить сессию VPN.", failures);
        if (journalWritten && !IsProtectionActive) { File.Delete(Journal); journalWritten = false; }
    }

    public async Task ReleaseProtectionAsync()
    {
        if (protection is not null) await protection.ReleaseAsync(CancellationToken.None);
        if (journalWritten) { File.Delete(Journal); journalWritten = false; }
    }

    public static async Task<bool> RecoverAsync(string stateDirectory, ILinuxNetworkCommands commands, CancellationToken token, bool releaseProtection = true)
    {
        var journal = Path.Combine(stateDirectory, "vpn-owner.json");
        if (!File.Exists(journal)) return false;
        var bytes = await File.ReadAllBytesAsync(journal, token).ConfigureAwait(false);
        if (bytes.Length > 1024) throw new InvalidOperationException("Некорректный журнал владения.");
        var data = JsonNode.Parse(bytes)!;
        var owner = (string?)data["owner"];
        if ((int?)data["version"] is not (1 or 2) || owner is null || !Guid.TryParseExact(owner, "N", out _)) throw new InvalidOperationException("Некорректный журнал владения.");
        LinuxKillSwitch? protection = (bool?)data["killSwitch"] == true
            ? new(commands as ILinuxFirewallCommands ?? throw new InvalidOperationException(), owner) : null;
        var routes = new LinuxRouteLease(commands, "dtn" + owner[..10], owner);
        await routes.RollbackAsync(token).ConfigureAwait(false);
        await routes.RemoveOwnedLinkAsync(token).ConfigureAwait(false);
        var directory = Path.Combine(stateDirectory, "vpn-" + owner);
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        if (protection is not null)
        {
            if (releaseProtection) await protection.ReleaseAsync(token);
            else if (await protection.ExistsAsync(token)) return true;
        }
        File.Delete(journal);
        return false;
    }
}
