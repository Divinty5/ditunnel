using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;
using DiTunnel.Infrastructure.Xray;
using DiTunnel.Platform.Windows.Network;

namespace DiTunnel.Platform.Windows;

public sealed class WindowsVpnEngine : IProfileVpnEngine
{
    private readonly Func<SplitTunnelPolicy> splitTunnelPolicy;
    private readonly Func<ConnectionPolicy> connectionPolicy;
    private readonly Func<bool> blockAds;
    private readonly WindowsKillSwitchController killSwitch;
    private readonly SemaphoreSlim gate = new(1, 1);
    private WindowsTunnelHost? host;
    private Task? monitor;
    private string? sessionDirectory;
    private bool stopping;
    private bool cleanupFailed;
    private double? delayMilliseconds;
    internal sealed class ReconnectTarget(ImportedProfile profile, IPAddress? address)
    {
        internal ImportedProfile Profile { get; } = profile;
        internal IPAddress? Address { get; } = address;

        // A retained firewall may prevent fresh DNS resolution. Never substitute
        // the failed server's address for a different or edited profile.
        internal IPAddress? AddressFor(ImportedProfile next) =>
            Profile.Kind == next.Kind && Profile.Content == next.Content ? Address : null;
    }

    private volatile ReconnectTarget? reconnectTarget;
    private CancellationTokenSource reconnectCancellation = new();
    private readonly SemaphoreSlim physicalNetworkAvailable = new(0, 1);
    private int exhaustedRecoveryArmed;
    private bool connectionAttemptRunning;
    private ConnectionAttemptHistory? attemptHistory;
    private int connectionAttempt;
    public VpnStatus Status { get; private set; } = VpnStatus.Disconnected;
    public event EventHandler<VpnStatus>? StatusChanged;
    public WindowsVpnEngine(Func<SplitTunnelPolicy>? splitTunnelPolicy = null, Func<ConnectionPolicy>? connectionPolicy = null, WindowsKillSwitchController? killSwitch = null, Func<bool>? blockAds = null)
    {
        this.splitTunnelPolicy = splitTunnelPolicy ?? (() => SplitTunnelPolicy.Default);
        this.connectionPolicy = connectionPolicy ?? (() => ConnectionPolicy.Default);
        this.killSwitch = killSwitch ?? new WindowsKillSwitchController();
        this.blockAds = blockAds ?? (() => false);
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
    }
    public bool RequiresAdministrator => !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    public bool IsNetworkProtectionActive => killSwitch.Status.State == NetworkProtectionState.Active;

    internal async Task<ServerProbeResult> ProbeActiveTunnelAsync(CancellationToken cancellationToken)
    {
        Task<ServerProbeResult> probe;
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Status.State != VpnConnectionState.Connected || host is not { HasExited: false })
                return ProbePolicy.ActiveTunnelDeferred("Windows");
            probe = host.ProbeActiveAsync(cancellationToken);
        }
        finally { gate.Release(); }
        return await probe;
    }

    internal async Task<ActiveAmneziaProbe?> AcquireActiveAmneziaProbeAsync(ImportedProfile profile, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        var leased = false;
        try
        {
            if (Status.State != VpnConnectionState.Connected || host is not { HasExited: false } ||
                sessionDirectory is null || reconnectTarget?.Profile.Content != profile.Content ||
                !AmneziaWgProfileConverter.IsAmneziaWg(profile)) return null;
            var port = int.Parse(await File.ReadAllTextAsync(Path.Combine(sessionDirectory, "amneziawg.ready"), cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
            using var config = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(sessionDirectory, "amneziawg.json"), cancellationToken));
            var proxy = AmneziaWgProfileConverter.Convert(profile).CreateProxyConfiguration(port,
                config.RootElement.GetProperty("username").GetString()!, config.RootElement.GetProperty("password").GetString()!);
            leased = true;
            return new(proxy, gate, host.Handshake);
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException or FormatException)
        {
            throw new InvalidOperationException("Активное ядро AmneziaWG восстанавливается. Повторите проверку.");
        }
        finally { if (!leased) gate.Release(); }
    }

    internal sealed class ActiveAmneziaProbe(XrayProfileConfiguration proxy, SemaphoreSlim gate, ProbeHandshakeDiagnostics? handshake) : IAsyncDisposable
    {
        internal XrayProfileConfiguration Proxy { get; } = proxy;
        internal ProbeHandshakeDiagnostics? Handshake { get; } = handshake;
        private int disposed;
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) gate.Release();
            return ValueTask.CompletedTask;
        }
    }

    public async Task ConnectAsync(ImportedProfile profile, CancellationToken cancellationToken = default)
    {
        SubscriptionAccess.EnsureAvailable(profile);
        await ValidateOperationAsync(profile, cancellationToken);
        CancelReconnect();
        var preserveProtection = connectionPolicy().Normalize().KillSwitchEnabled && IsNetworkProtectionActive;
        var knownAddress = preserveProtection ? reconnectTarget?.AddressFor(profile) : null;
        reconnectTarget = new(profile, knownAddress);
        await ConnectWithAttemptsAsync(profile, cancellationToken, preserveProtection, knownAddress);
    }

    public async Task SwitchAsync(ImportedProfile profile, CancellationToken cancellationToken = default)
    {
        SubscriptionAccess.EnsureAvailable(profile);
        await ValidateOperationAsync(profile, cancellationToken);
        if (!connectionPolicy().Normalize().KillSwitchEnabled || !IsNetworkProtectionActive)
        {
            await DisconnectAsync(cancellationToken);
            await ConnectAsync(profile, cancellationToken);
            return;
        }
        if (host is null)
        {
            // After a failed attempt there is no tunnel to tear down. Explicit
            // Disconnect would also remove the retained blocking filters.
            await ConnectAsync(profile, cancellationToken);
            return;
        }

        CancelReconnect();
        IPAddress transitionAddress;
        SplitRoutePlan transitionRoutes;
        await gate.WaitAsync(cancellationToken);
        try
        {
            var configuration = ConvertProfile(profile).WithIpv4Only(connectionPolicy().Ipv4Only);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var address = (await Dns.GetHostAddressesAsync(configuration.ServerHost, timeout.Token)).FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork)
                ?? throw new NotSupportedException("Для сервера пока требуется IPv4-адрес.");
            transitionAddress = address;
            transitionRoutes = new SplitRoutePlan(splitTunnelPolicy());
            var policy = transitionRoutes.Policy;
            await transitionRoutes.ResolveAsync(timeout.Token);
            // No direct exceptions during the transition: the new host grants
            // them only after installing current routes on its own interface.
            var protection = KillSwitchConfiguration.Create([address], configuration.ServerPort, configuration.ServerTransport, connectionPolicy().Normalize().AllowLocalNetwork);
            if (policy.Mode != SplitTunnelMode.ProxyAll && policy.Processes.Count > 0)
                protection = protection with { DirectProxyApplicationPath = WindowsRuntime.Find() };
            var preservePath = Path.Combine(sessionDirectory!, "preserve-kill-switch");
            await File.WriteAllTextAsync(preservePath, "READY", timeout.Token);
            try { await killSwitch.PrepareTransitionAsync(protection, timeout.Token); }
            catch
            {
                try { File.Delete(preservePath); } catch (IOException) { }
                throw;
            }
            await StopCoreAsync();
        }
        finally { gate.Release(); }

        reconnectTarget = new(profile, transitionAddress);
        // A failed replacement must preserve already armed protection. Explicit
        // Disconnect (including the UI cancel command) owns filter removal.
        await ConnectWithAttemptsAsync(profile, cancellationToken, preserveKillSwitch: true, transitionAddress, transitionRoutes);
    }

    private async Task ConnectWithAttemptsAsync(ImportedProfile profile, CancellationToken token, bool preserveKillSwitch,
        IPAddress? knownServerAddress = null, SplitRoutePlan? transitionRoutes = null)
    {
        using var intent = CancellationTokenSource.CreateLinkedTokenSource(token, reconnectCancellation.Token);
        var history = new ConnectionAttemptHistory();
        connectionAttemptRunning = true;
        attemptHistory = history;
        try
        {
            await ConnectionAttempts.RunAsync(async (attempt, cancellation) =>
            {
                connectionAttempt = attempt;
                await ConnectCoreAsync(profile, cancellation, preserveKillSwitch || IsNetworkProtectionActive, knownServerAddress, transitionRoutes);
            }, async (schedule, error, cancellation) =>
            {
                Publish(VpnConnectionState.Connecting, $"Подключаем VPN, попытка {schedule.Attempt} из {ConnectionAttempts.MaximumAttempts}…");
                await WaitForPhysicalNetworkAsync(cancellation);
                if (schedule.Attempt > 1) await Task.Delay(schedule.Delay, cancellation);
            }, intent.Token);
        }
        catch (Exception error) when (!intent.IsCancellationRequested)
        {
            var result = error is ProbeFailureException { Diagnostics: { } d }
                ? new ServerProbeResult(null, ProbePolicy.ShortFailure(d.ErrorType, d.Stage), Diagnostics: d)
                : history.Record(ProbePolicy.Failure(error, "Служба VPN", "Запуск VPN", 0, "Windows"), Math.Max(1, connectionAttempt));
            Publish(VpnConnectionState.Error, error is ConnectionAttemptsExhaustedException ? error.Message : result.Message, result);
            throw;
        }
        finally { connectionAttemptRunning = false; attemptHistory = null; }
    }

    private static string StageLogPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiTunnel", "last-network.log");

    private async Task ConnectCoreAsync(ImportedProfile profile, CancellationToken cancellationToken, bool preserveKillSwitch,
        IPAddress? knownServerAddress, SplitRoutePlan? transitionRoutes, bool recoveryAttempt = false)
    {
        await gate.WaitAsync(cancellationToken);
        var attemptWatch = Stopwatch.StartNew();
        var logStarted = false;
        try
        {
            if (host is { HasExited: true }) await StopCoreAsync();
            if (host is not null) throw new InvalidOperationException("Сначала отключите активный туннель.");
            if (RequiresAdministrator) throw new InvalidOperationException("Закройте Di-Tunnel и запустите его от имени администратора. Права нужны для TUN-адаптера, маршрутов и DNS.");
            // Clear deterministic stale objects left by an earlier crash before DNS/profile probing.
            if (!preserveKillSwitch) await killSwitch.DeactivateAsync(cancellationToken);
            var awg = AmneziaWgProfileConverter.IsAmneziaWg(profile) ? AmneziaWgProfileConverter.Convert(profile) : null;
            var configuration = ConvertProfile(profile).WithIpv4Only(connectionPolicy().Ipv4Only);
            var connection = connectionPolicy().Normalize();
            var routes = transitionRoutes ?? new SplitRoutePlan(splitTunnelPolicy());
            var policy = routes.Policy;
            if (policy.Mode == SplitTunnelMode.ProxySelected && policy.Domains.Count == 0 && policy.Processes.Count == 0)
                throw new InvalidOperationException("Для режима «Только выбранные через VPN» добавьте хотя бы один домен или приложение.");
            var runtime = WindowsRuntime.Find();
            Publish(VpnConnectionState.Connecting, awg is null ? "Запускаем Xray и настраиваем системный туннель…" : "Запускаем AmneziaWG и настраиваем системный туннель…");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(75));
            var address = knownServerAddress ?? (await Dns.GetHostAddressesAsync(configuration.ServerHost, timeout.Token)).FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork)
                ?? throw new NotSupportedException("Для сервера пока требуется IPv4-адрес.");
            reconnectTarget = new(profile, address);
            var (splitAddresses, _) = await routes.ResolveAsync(timeout.Token);
            sessionDirectory = WindowsRuntime.CreateSession();
            var configPath = Path.Combine(sessionDirectory, "config.json");
            var killSwitchReadyPath = Path.Combine(sessionDirectory, "kill-switch.ready");
            if (preserveKillSwitch || connection.KillSwitchEnabled)
                await File.WriteAllTextAsync(Path.Combine(sessionDirectory, "preserve-kill-switch"), "READY", timeout.Token);
            var tunnelName = $"DiTunnel-{Guid.NewGuid():N}"[..17];
            delayMilliseconds = null;
            Publish(VpnConnectionState.Connecting, "Запускаем сетевой модуль Windows…");
            if (awg is not null)
            {
                var credentials = WindowsAmneziaWgRuntime.CreateCredentials();
                var readyPath = Path.Combine(sessionDirectory, "amneziawg.ready");
                await File.WriteAllTextAsync(Path.Combine(sessionDirectory, "amneziawg.json"), awg.BuildRuntimeConfiguration(address.ToString(), credentials.Username, credentials.Password, readyPath), timeout.Token);
                configuration = awg.CreateProxyConfiguration(0, credentials.Username, credentials.Password);
            }
            configuration = configuration.WithIpv4Only(connection.Ipv4Only);
            var dnsServers = XrayProfileConfiguration.DnsServersFor(connection.Ipv4Only, awg?.TunnelDnsServers().ToArray() ?? ["1.1.1.1", "1.0.0.1"]);
            await File.WriteAllTextAsync(configPath, configuration.Build(address.ToString(), true, splitTunnel: policy, tunnelName: tunnelName, blockAds: blockAds(), dnsServers: dnsServers), timeout.Token);
            // On Windows, `xray run -test` initializes the TUN inbound and therefore creates a
            // short-lived Wintun adapter. Starting the real host immediately afterwards can race
            // that adapter's removal. The SOCKS probe above already validates the profile and
            // outbound; let the single network host create and own the TUN adapter.
            var splitDomains = policy.Domains.Where(domain => !string.IsNullOrWhiteSpace(domain)).Select(SplitTunnelPolicy.NormalizeDomain).Where(domain => domain.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            stopping = false;
            cleanupFailed = false;
            var protectionGeneration = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<IPAddress[], CancellationToken, Task>? synchronizeDirect = connection.KillSwitchEnabled && policy.Mode == SplitTunnelMode.BypassSelected
                ? async (snapshot, token) => await killSwitch.ReplaceDirectAddressesAsync(snapshot, await protectionGeneration.Task.WaitAsync(token), token)
                : null;
            host = new WindowsTunnelHost(new(runtime, configPath, address, tunnelName, policy.Mode, splitAddresses,
                splitDomains, connection.KillSwitchEnabled ? killSwitchReadyPath : null,
                awg is null ? null : WindowsAmneziaWgRuntime.Find(), dnsServers,
                configuration.SupportsIpv4, configuration.SupportsIpv6, policy.Processes), replaceDirectAddresses: synchronizeDirect);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var protection = connection.KillSwitchEnabled ? KillSwitchConfiguration.Create([address], configuration.ServerPort, configuration.ServerTransport, connection.AllowLocalNetwork) : null;
            if (protection is not null && policy.Mode != SplitTunnelMode.ProxyAll && policy.Processes.Count > 0)
                protection = protection with { DirectProxyApplicationPath = runtime };
            monitor = MonitorAsync(host, ready, protection, killSwitchReadyPath, protectionGeneration);
            logStarted = true;
            await ready.Task.WaitAsync(timeout.Token);
            var handshake = await host.WaitHandshakeAsync(timeout.Token);
            var verified = DesktopAwgDiagnostics.Attach(await host.ProbeActiveAsync(timeout.Token), null, handshake);
            if (!verified.IsDeferred) ConnectionAttempts.RequireVerified(verified);
            verified = attemptHistory?.Record(verified, connectionAttempt) ?? verified;
            delayMilliseconds = verified.Milliseconds;
            await AppendDiagnosticAsync(StageLogPath, verified.Diagnostics?.ProfileConfirmed == true ? "PROBE_RESULT_CONFIRMED" : "PROBE_RESULT_UNCONFIRMED");
            try { File.Delete(Path.Combine(sessionDirectory!, "preserve-kill-switch")); } catch (IOException) { }
            Publish(VpnConnectionState.Connected, verified.Diagnostics?.ProfileConfirmed == true ? "VPN подключён." : "Туннель запущен. Проверка через туннель недоступна.", verified);
        }
        catch (Exception error)
        {
            var result = ProbePolicy.Failure(error, error is ProbeFailureException known ? known.Stage : "Служба VPN", "HTTPS",
                (error as ProbeFailureException)?.Diagnostics?.DurationMilliseconds ?? attemptWatch.Elapsed.TotalMilliseconds, "Windows");
            result = attemptHistory?.Record(result, connectionAttempt) ?? result;
            await StopCoreAsync();
            var cancelled = error is OperationCanceledException && cancellationToken.IsCancellationRequested;
            if (logStarted) await AppendDiagnosticAsync(StageLogPath, "PROBE_RESULT_" + (cancelled ? "CANCELLED" : result.Diagnostics?.ErrorType switch
            {
                "Timeout" => "TIMEOUT", "Tls" => "TLS", "Dns" => "DNS", "Connection" => "CONNECTION",
                "Offline" => "OFFLINE", "ControlService" => "CONTROL_SERVICE", "Runtime" => "RUNTIME",
                "ServiceStopped" => "SERVICE_STOPPED", "Configuration" => "CONFIGURATION", "Permission" => "PERMISSION",
                _ => "OTHER"
            }));
            var recovering = recoveryAttempt && !cancelled;
            Publish(cancelled ? VpnConnectionState.Disconnected : recovering ? VpnConnectionState.Reconnecting : VpnConnectionState.Error,
                cancelled ? "Подключение отменено."
                : recovering ? (IsNetworkProtectionActive
                    ? "Попытка восстановления не удалась. Kill switch сохраняет блокировку…"
                    : "Сеть ещё недоступна. Ожидаем следующую попытку восстановления…")
                : result?.Message ?? (error is InvalidOperationException or NotSupportedException or FormatException or TimeoutException ? error.Message
                : "Подключение не установлено. Проверьте профиль и доступность сервера."), result);
            if (!cancelled) throw new ProbeFailureException(result!.Diagnostics!.Stage, result.Diagnostics.ErrorType) { Diagnostics = result.Diagnostics };
            throw;
        }
        finally { gate.Release(); }
    }

    private static XrayProfileConfiguration ConvertProfile(ImportedProfile profile) => AmneziaWgProfileConverter.IsAmneziaWg(profile)
        ? AmneziaWgProfileConverter.Convert(profile).CreateProxyConfiguration(0, "pending", "pending")
        : XrayProfileConverter.Convert(profile);

    private async Task ValidateOperationAsync(ImportedProfile profile, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        try { await ValidateProfileAsync(profile, token); }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            var result = new ConnectionAttemptHistory().Record(ProbePolicy.Failure(error,
                AmneziaWgProfileConverter.IsAmneziaWg(profile) ? "AmneziaWG" : "Профиль", "Запуск VPN", watch.Elapsed.TotalMilliseconds, "Windows"), 1);
            if (host is null) Publish(VpnConnectionState.Error, result.Message, result);
            throw new ProbeFailureException(result.Diagnostics!.Stage, result.Diagnostics.ErrorType, result.Message) { Diagnostics = result.Diagnostics };
        }
    }

    private static async Task ValidateProfileAsync(ImportedProfile profile, CancellationToken cancellationToken)
    {
        if (AmneziaWgProfileConverter.IsAmneziaWg(profile))
            await WindowsAmneziaWgRuntime.ValidateAsync(AmneziaWgProfileConverter.Convert(profile), cancellationToken);
        else _ = XrayProfileConverter.Convert(profile);
    }

    // A protected switch resolves its rules while the old tunnel still provides DNS.
    // Only that switch and its sequential retries share this plan, including an empty result.
    internal sealed class SplitRoutePlan(SplitTunnelPolicy policy, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        private IPAddress[]? addresses;
        internal SplitTunnelPolicy Policy { get; } = policy;

        internal async Task<(IPAddress[] Addresses, IPAddress[] DirectAddresses)> ResolveAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            addresses ??= await ResolveSplitAddressesAsync(Policy, token, resolve);
            return (addresses, Policy.Mode == SplitTunnelMode.BypassSelected ? addresses : []);
        }
    }

    internal static async Task<IPAddress[]> ResolveSplitAddressesAsync(SplitTunnelPolicy policy, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        if (policy.Mode == SplitTunnelMode.ProxyAll) return [];
        resolve ??= (domain, token) => Dns.GetHostAddressesAsync(domain, token);
        var addresses = new List<IPAddress>();
        var hosts = policy.Domains.Where(domain => !string.IsNullOrWhiteSpace(domain)).Select(SplitTunnelPolicy.NormalizeDomain)
            .Where(domain => domain.Length > 0 && !SplitTunnelPolicy.IsTopLevelDomain(domain)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // A domain zone is a suffix rule, not a host with an A record. Its actual
        // hosts are handled by Xray and the tunnel host's DNS-cache route updates.
        foreach (var domain in hosts)
        {
            try { addresses.AddRange((await resolve(domain, cancellationToken)).Where(ip => ip.AddressFamily == AddressFamily.InterNetwork)); }
            catch (SocketException) { }
        }
        if (hosts.Length > 0 && addresses.Count == 0)
            throw new InvalidOperationException("Не удалось получить адреса выбранных доменов. Проверьте написание и интернет-соединение.");
        return addresses.Distinct().ToArray();
    }

    internal static async Task PublishKillSwitchReadyAsync(string path)
    {
        // The tunnel host polls for existence. Publish only after closing the writer.
        var staged = path + ".tmp";
        try
        {
            await File.WriteAllTextAsync(staged, "READY").ConfigureAwait(false);
            File.Move(staged, path);
        }
        finally
        {
            try { File.Delete(staged); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task MonitorAsync(WindowsTunnelHost process, TaskCompletionSource ready, KillSwitchConfiguration? protection, string killSwitchReadyPath, TaskCompletionSource<long> protectionGeneration)
    {
        var connectionWatch = System.Diagnostics.Stopwatch.StartNew();
        string? line;
        string? error = null;
        var xrayReason = XrayStartupReason.Unknown;
        var rollbackConfirmed = false;
        var probeWarning = false;
        var wasConnected = false;
        var recoveryReason = VpnRecoveryReason.None;
        var logPath = StageLogPath;
        try
        {
            var archive = Path.Combine(Path.GetDirectoryName(logPath)!, "logs");
            Directory.CreateDirectory(archive);
            foreach (var old in Directory.GetFiles(archive, "network-*.log").Select(path => new FileInfo(path)).OrderByDescending(file => file.LastWriteTimeUtc).Select((file, index) => (file, index)))
                if (old.file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-3) || old.index >= 30) old.file.Delete();
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 0 && File.GetLastWriteTimeUtc(logPath) >= DateTime.UtcNow.AddDays(-3))
                File.Copy(logPath, Path.Combine(archive, $"network-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log"));
            await File.WriteAllTextAsync(logPath, "");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        while ((line = await process.ReadLineAsync()) is not null)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(line, "^(STAGE_[A-Z_]+|DNS_(INTERFACE|NRPT)_READY|TUNNEL_INTERFACE_[0-9]+|PHYSICAL_INTERFACE_[0-9]+|SPLIT_ADDRESS_[0-9a-fA-F:.]+|ERROR_[A-Za-z0-9_-]+|TAKEOVER_OTHER_VPN|CORPORATE_DNS_PRESERVED|PROBE_WARNING|PROBE_EXCEPTION_[A-Za-z0-9_]+|PROBE_SOCKET_[0-9]+|CONNECTED|STOPPED|CANCELLED)$"))
                await AppendDiagnosticAsync(logPath, line);
            if (protection is not null && line.StartsWith("TUNNEL_INTERFACE_", StringComparison.Ordinal) && uint.TryParse(line[17..], out var interfaceIndex))
            {
                try
                {
                    await killSwitch.ActivateAsync(protection, interfaceIndex);
                    protectionGeneration.TrySetResult(killSwitch.DirectAddressGeneration);
                    await PublishKillSwitchReadyAsync(killSwitchReadyPath);
                    await AppendDiagnosticAsync(logPath, "KILL_SWITCH_ACTIVE");
                    Publish(VpnConnectionState.Connecting, "Kill switch активен. Настраиваем маршруты…");
                }
                catch (Exception activationError)
                {
                    error = $"Не удалось включить kill switch: {activationError.Message}";
                    ready.TrySetException(xrayReason != XrayStartupReason.Unknown ? new XrayStartupException(xrayReason) : new InvalidOperationException(error, activationError));
                    host?.RequestStop();
                }
            }
            // The host updates the full direct-address set synchronously around
            // route changes. SPLIT_ADDRESS events now serve diagnostics only.
            if (line.StartsWith("STAGE_", StringComparison.Ordinal))
            {
                var message = line switch
                {
                    "STAGE_PRECHECK" => "Проверяем маршруты и настройки Windows…",
                    "STAGE_XRAY" => "Создаём TUN-адаптер (до 20 секунд)…",
                    "STAGE_AMNEZIAWG" => "Запускаем ядро AmneziaWG…",
                    "STAGE_ADDRESSES" => "Назначаем адреса TUN-адаптеру…",
                    "STAGE_ROUTES" => "Настраиваем маршруты IPv4 и IPv6…",
                    "STAGE_DNS_RULE" => "Создаём правило DNS для туннеля…",
                    "STAGE_DNS_CACHE" => "Обновляем кэш DNS…",
                    "STAGE_PROBE" => "Проверяем интернет через TUN (до 15 секунд)…",
                    "STAGE_CLEANUP" => "Восстанавливаем маршруты и DNS…",
                    _ => "Выполняем сетевую операцию…"
                };
                Publish(line == "STAGE_CLEANUP" ? VpnConnectionState.Disconnecting : VpnConnectionState.Connecting, message);
            }
            if (line.StartsWith("ERROR_STAGE_", StringComparison.Ordinal))
                error ??= $"Сбой настройки Windows на этапе {line[12..]}. Маршруты будут восстановлены.";
            if (line.StartsWith("ERROR_DNS_", StringComparison.Ordinal) && line != "ERROR_DNS_POLICY")
                error = "Windows не подтвердила установку DNS-правила Di-Tunnel.";
            if (line.StartsWith("ERROR_NATIVE_", StringComparison.Ordinal)) error += $" Код Windows: {line[13..]}.";
            if (line.StartsWith("ERROR_HRESULT_", StringComparison.Ordinal)) error += $" HRESULT Windows: 0x{line[14..]}.";
            if (line.StartsWith("ERROR_XRAY_REASON_", StringComparison.Ordinal) && int.TryParse(line[18..], out var code) && Enum.IsDefined(typeof(XrayStartupReason), code))
                xrayReason = (XrayStartupReason)code;
            if (line.StartsWith("ERROR_XRAY_EXIT_", StringComparison.Ordinal)) error = $"Xray-core завершился во время работы туннеля. Код: {line[16..]}.";
            if (line.StartsWith("ERROR_AWG_EXIT_", StringComparison.Ordinal))
            {
                error = "Ядро AmneziaWG завершилось во время работы туннеля.";
                recoveryReason = VpnRecoveryReason.TunnelProcessExited;
            }
            switch (line)
            {
                case "ERROR_PRECHECK_DNS": error = "Не удалось выполнить проверку DNS Windows."; break;
                case "ERROR_PRECHECK_UPLINK": error = "Не удалось определить физическое подключение к интернету."; break;
                case "ERROR_PRECHECK_SERVER_ROUTE": error = "Не удалось подготовить физический маршрут к VPN-серверу."; break;
                case "ERROR_PRECHECK_OUTBOUND": error = "Не удалось подготовить исходящее соединение VPN."; break;
                case "TAKEOVER_OTHER_VPN": Publish(VpnConnectionState.Connecting, "Обнаружен другой VPN. Переключаем маршруты на Di-Tunnel…"); break;
                case "CORPORATE_DNS_PRESERVED": break;
                case "PROBE_WARNING": probeWarning = true; break;
                case "STOPPED": rollbackConfirmed = true; break;
                case "CONNECTED":
                    wasConnected = true;

                    var connectionReport = new ProbeDiagnostics("TCP через TUN", "TUN", probeWarning ? "Unconfirmed" : "None",
                        // A TCP acknowledgement through a local TUN stack is not
                        // authenticated application traffic through the profile.
                        connectionWatch.Elapsed.TotalMilliseconds, false, ProbePolicy.VersionFor("Windows"), Platform: "Windows");
                    Publish(VpnConnectionState.Connecting, (probeWarning ? "Туннель запущен. Проверка не пройдена." : "Туннель запущен.")
                        + "\n" + connectionReport.ToDisplayString());
                    ready.TrySetResult();
                    break;
                case "ERROR_DNS_POLICY": error = new ForeignDnsPolicyException().Message; break;
                case "ERROR_DNS_CLEANUP_PENDING": error = "Windows ещё применяет удаление DNS-правила Di-Tunnel. Повторите подключение через несколько секунд."; break;
                case "ERROR_VPN_TAKEOVER": error = "Другой VPN блокирует прямой маршрут к серверу. Отключите в нём kill switch или режим блокировки соединений вне VPN."; break;
                case "ERROR_NETWORK_ACCESS_DENIED": error = "Windows блокирует трафик через Di-Tunnel (код 10013). Проверьте kill switch другого VPN и правила сетевой защиты. Подключение отменено; маршруты будут восстановлены."; break;
                case "ERROR_PROBE_ROUTE": error = "Контрольный маршрут проходит вне Di-Tunnel. Подключение отменено; маршруты будут восстановлены."; break;
                case "ERROR_NO_PHYSICAL_UPSTREAM": error = "Не найден активный физический интернет-интерфейс для переключения с другого VPN."; break;
                case "ERROR_NETWORK_CHANGED": recoveryReason = VpnRecoveryReason.NetworkChanged; error = ProbePolicy.NetworkChangedMessage; break;
                case "ERROR_CLEANUP": cleanupFailed = true; error = "Не удалось полностью восстановить сеть. Запустите scripts/Repair-DiTunnelNetwork.ps1 от администратора."; break;
                case "ERROR_TUN": error ??= "Не удалось настроить TUN или проверить соединение с сервером."; break;
            }
        }
        await process.WaitForExitAsync();
        await AppendDiagnosticAsync(logPath, $"EXIT_{process.ExitCode}");
        if (!rollbackConfirmed)
        {
            if (recoveryReason != VpnRecoveryReason.None && IsNetworkProtectionActive)
            {
                cleanupFailed = false;
                error = "Физическая сеть потеряна. Kill switch сохраняет блокировку; ожидаем автоматического восстановления VPN.";
            }
            else
            {
                cleanupFailed = true;
                error = "Сетевой модуль не подтвердил восстановление сети. Проверьте адаптер DiTunnel; может потребоваться перезагрузка Windows.";
            }
        }
        var preserveKillSwitch = File.Exists(Path.Combine(Path.GetDirectoryName(killSwitchReadyPath)!, "preserve-kill-switch"))
            || (wasConnected && !stopping && connectionPolicy().Normalize().KillSwitchEnabled);
        if (rollbackConfirmed && !preserveKillSwitch)
        {
            try
            {
                await killSwitch.DeactivateAsync();
                await AppendDiagnosticAsync(logPath, "KILL_SWITCH_INACTIVE");
            }
            catch (Exception deactivateError)
            {
                cleanupFailed = true;
                error = $"Не удалось удалить правила kill switch: {deactivateError.Message}";
            }
        }
        ready.TrySetException(xrayReason != XrayStartupReason.Unknown ? new XrayStartupException(xrayReason) : new InvalidOperationException(error ?? "Сетевой модуль завершился до подключения."));
        if (wasConnected && !stopping && recoveryReason != VpnRecoveryReason.None)
            Publish(VpnConnectionState.Reconnecting, error ?? ProbePolicy.NetworkChangedMessage);
        else if (error is not null || !stopping)
            Publish(VpnConnectionState.Error, error ?? "Туннель завершился. Подключитесь заново.");
        else Publish(VpnConnectionState.Disconnected, "VPN отключён. Сетевой модуль подтвердил восстановление сети.");
        if (wasConnected && !stopping && !connectionAttemptRunning && (!cleanupFailed || recoveryReason != VpnRecoveryReason.None))
        {
            if (recoveryReason == VpnRecoveryReason.None && error?.StartsWith("Xray-core завершился", StringComparison.Ordinal) == true)
                recoveryReason = VpnRecoveryReason.TunnelProcessExited;
            QueueReconnect(recoveryReason);
        }
    }

    private void QueueReconnect(VpnRecoveryReason reason)
    {
        var target = reconnectTarget;
        if (reason == VpnRecoveryReason.None || target is null || connectionAttemptRunning) return;
        var profile = target.Profile;
        var token = reconnectCancellation.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await WaitForPhysicalNetworkAsync(token);
                await ConnectWithAttemptsAsync(profile, token, connectionPolicy().Normalize().KillSwitchEnabled && IsNetworkProtectionActive, target.Address);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (ConnectionAttemptsExhaustedException) { ArmRecoveryAfterNetworkReturns(profile, reason); }
            catch { /* The current failure was published by the bounded cycle. */ }
        }, CancellationToken.None);
    }

    private void ArmRecoveryAfterNetworkReturns(ImportedProfile profile, VpnRecoveryReason reason)
    {
        if (reason is not (VpnRecoveryReason.NetworkChanged or VpnRecoveryReason.NetworkLost)
            || Interlocked.Exchange(ref exhaustedRecoveryArmed, 1) != 0) return;
        var token = reconnectCancellation.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (physicalNetworkAvailable.Wait(0)) { }
                await physicalNetworkAvailable.WaitAsync(token);
                while (!HasPhysicalNetwork()) await physicalNetworkAvailable.WaitAsync(token);
                await Task.Delay(TimeSpan.FromMilliseconds(150), token);
                Interlocked.Exchange(ref exhaustedRecoveryArmed, 0);
                await ConnectWithAttemptsAsync(profile, token,
                    preserveKillSwitch: connectionPolicy().Normalize().KillSwitchEnabled && IsNetworkProtectionActive,
                    knownServerAddress: reconnectTarget?.AddressFor(profile));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch
            {
                Interlocked.Exchange(ref exhaustedRecoveryArmed, 0);
                QueueReconnect(reason);
            }
        }, CancellationToken.None);
    }

    private void OnNetworkChanged(object? sender, EventArgs args)
    {
        if (!HasPhysicalNetwork() || physicalNetworkAvailable.CurrentCount != 0) return;
        try { physicalNetworkAvailable.Release(); }
        catch (Exception error) when (error is ObjectDisposedException or SemaphoreFullException) { }
    }

    private async Task WaitForPhysicalNetworkAsync(CancellationToken cancellationToken)
    {
        while (!HasPhysicalNetwork()) await physicalNetworkAvailable.WaitAsync(cancellationToken);
        // Let Windows finish assigning the gateway/address announced by NetworkChange.
        await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
    }

    private bool HasPhysicalNetwork()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(network =>
                network.OperationalStatus == OperationalStatus.Up
                && network.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                && network.GetIPProperties().GatewayAddresses.Any(gateway =>
                    gateway.Address.AddressFamily == AddressFamily.InterNetwork
                    && !gateway.Address.Equals(IPAddress.Any)));
        }
        catch (NetworkInformationException) { return false; }
    }

    private void CancelReconnect()
    {
        reconnectCancellation.Cancel();
        reconnectCancellation.Dispose();
        reconnectCancellation = new CancellationTokenSource();
        Interlocked.Exchange(ref exhaustedRecoveryArmed, 0);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        CancelReconnect();
        reconnectTarget = null;
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (host is not null) Publish(VpnConnectionState.Disconnecting, "Восстанавливаем маршруты и DNS…");
            await StopCoreAsync();
            await killSwitch.DeactivateAsync(CancellationToken.None);
            if (cleanupFailed) throw new InvalidOperationException("Не удалось полностью восстановить сеть. Запустите scripts/Repair-DiTunnelNetwork.ps1 от администратора.");
            Publish(VpnConnectionState.Disconnected, "VPN отключён. Маршруты и DNS освобождены.");
        }
        finally { gate.Release(); }
    }
    private async Task StopCoreAsync()
    {
        stopping = true;
        if (host is not null)
        {
            if (!host.HasExited)
            {
                host.RequestStop();
            }
            if (monitor is not null)
            {
                try { await monitor.WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (TimeoutException)
                {
                    Publish(VpnConnectionState.Error, "Восстановление сети продолжается в фоне. Окно можно закрыть.");
                    throw new TimeoutException("Сетевой модуль ещё восстанавливает сеть. Окно можно закрыть; дождитесь завершения очистки перед новым подключением.");
                }
            }
            host.Dispose(); host = null; monitor = null;
        }
        if (sessionDirectory is not null)
        {
            var config = Path.Combine(sessionDirectory, "config.json");
            foreach (var file in new[] { "amneziawg.json", "amneziawg.ready", "amneziawg.ready.tmp", "amneziawg.ready.status", "amneziawg.ready.status.tmp" })
            {
                var path = Path.Combine(sessionDirectory, file);
                if (File.Exists(path)) File.Delete(path);
            }
            if (File.Exists(config + ".stop")) File.Delete(config + ".stop");
            var preserve = Path.Combine(sessionDirectory, "preserve-kill-switch");
            if (File.Exists(preserve)) File.Delete(preserve);
            if (File.Exists(config)) File.Delete(config);
            if (Directory.Exists(sessionDirectory)) Directory.Delete(sessionDirectory);
            sessionDirectory = null;
        }
    }
    private void Publish(VpnConnectionState state, string message, ServerProbeResult? result = null)
    {
        Status = new(state, message, state == VpnConnectionState.Connected ? DateTimeOffset.UtcNow : null,
            state == VpnConnectionState.Connected ? delayMilliseconds : null, result);
        StatusChanged?.Invoke(this, Status);
    }
    private static async Task AppendDiagnosticAsync(string path, string message)
    {
        try { await File.AppendAllTextAsync(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    public ValueTask DisposeAsync() => DisposeAsync(preserveProtection: false);

    internal async ValueTask DisposeAsync(bool preserveProtection)
    {
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        try
        {
            if (preserveProtection && IsNetworkProtectionActive)
            {
                CancelReconnect();
                await gate.WaitAsync();
                try
                {
                    if (sessionDirectory is not null)
                        await File.WriteAllTextAsync(Path.Combine(sessionDirectory, "preserve-kill-switch"), "READY");
                    await StopCoreAsync();
                }
                finally { gate.Release(); }
            }
            else await DisconnectAsync();
        }
        catch (TimeoutException)
        {
            // This engine lives in the independent broker. Exiting it would close the job
            // and stop the cores before a slow rollback finishes, so keep waiting here.
            if (monitor is not null) await monitor;
            if (!preserveProtection) await DisconnectAsync();
        }
        if (!preserveProtection || !IsNetworkProtectionActive) await killSwitch.DisposeAsync();
        reconnectCancellation.Dispose();
        physicalNetworkAvailable.Dispose();
        gate.Dispose();
    }
}
