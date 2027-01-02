using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using DiTunnel.Infrastructure.Xray;
using DiTunnel.Core.Profiles;
using DiTunnel.Core.Connection;
using Java.Interop;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiTunnel.Platform.Android;

[Service(
    Name = ServiceClassName,
    Exported = false,
    Process = ":vpn",
    Permission = global::Android.Manifest.Permission.BindVpnService,
    ForegroundServiceType = ForegroundService.TypeSpecialUse)]
[IntentFilter([global::Android.Net.VpnService.ServiceInterface])]
[MetaData(global::Android.Net.VpnService.ServiceMetaDataSupportsAlwaysOn, Value = "true")]
[Register(ServiceClassName)]
public sealed class DiTunnelVpnService : global::Android.Net.VpnService
{
    public const string ServiceClassName = "com.divintyinteractive.ditunnel.DiTunnelVpnService";
    public const string ActionStart = "com.divintyinteractive.ditunnel.action.START_VPN";
    public const string ActionStop = "com.divintyinteractive.ditunnel.action.STOP_VPN";
    public const string ActionRefreshNotification = "com.divintyinteractive.ditunnel.action.REFRESH_NOTIFICATION";
    public const string RecoveryProcessExtra = "vpn_recovery_pid";
    public const string RecoveryNetworkExtra = "vpn_recovery_network";
    private const string NotificationChannelId = "ditunnel_vpn";
    private const int NotificationId = 1107;
    private static readonly SemaphoreSlim lifecycle = new(1, 1);
    private ParcelFileDescriptor? tunnel;
    private static readonly AndroidXraySocketControllerState SocketState = new();
    private static readonly XrayDialerController SocketController = new();
    private AndroidSocketBindingTracker? socketTracker;
    private AndroidContextAdFilter? contextAdFilter;
    private AndroidXraySession? xraySession;
    private volatile bool xrayRunning;
    private volatile bool destroyed;
    private bool terminalReportSent;
    private string? stopRequest;
    private bool? xrayStopped;
    private AndroidAwgBridgeClient? amneziaRuntime;
    private Intent? startIntent;
    private CancellationTokenSource? starting;
    private volatile bool stopRequested;
    private int restarting;
    private long physicalNetworkHandle;
    private PhysicalNetworkMonitor? networkMonitor;
    private NetworkJourneyJournal? journey;
    private WakeRelay? wakeRelay;
    private SocketDiagnosticsReceiver? socketDiagnosticsReceiver;
    private readonly object networkEvaluationGate = new();
    private CancellationTokenSource? networkEvaluation;
    private bool OwnsRecovery => !stopRequested;
    private VpnStartupStage startupStage;
    private void Stage(VpnStartupStage stage)
    {
        startupStage = stage;
        AndroidVpnStartupDiagnostics.Record(this, stage);
    }

    public override void OnCreate()
    {
        base.OnCreate();
        try { journey = new(AndroidNetworkJourney.PathFor(this, service: true)); } catch { }
        AndroidVpnRuntimeState.SetStarting(this, OwnsRecovery);
        CreateNotificationChannel();
        wakeRelay = new WakeRelay(this);
        using var wakeFilter = new IntentFilter(Intent.ActionScreenOn);
        wakeFilter.AddAction(Intent.ActionUserPresent);
        wakeFilter.AddAction(PowerManager.ActionDeviceIdleModeChanged);
        socketDiagnosticsReceiver = new SocketDiagnosticsReceiver(this);
        using var socketFilter = new IntentFilter(AndroidVpnServiceBridge.ActionQuerySockets);
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) RegisterReceiver(socketDiagnosticsReceiver, socketFilter, ReceiverFlags.NotExported);
        else
#pragma warning disable CA1422
            RegisterReceiver(socketDiagnosticsReceiver, socketFilter);
#pragma warning restore CA1422
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) RegisterReceiver(wakeRelay, wakeFilter, ReceiverFlags.NotExported);
        else
#pragma warning disable CA1422
            RegisterReceiver(wakeRelay, wakeFilter);
#pragma warning restore CA1422
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionRefreshNotification)
        {
            CreateNotificationChannel();
            if (xrayRunning) UpdateNotification(amneziaRuntime is not null ? "Туннель VPN запущен · AmneziaWG" : "Туннель VPN запущен");
            else if (starting is not null && !stopRequested) UpdateNotification("Восстанавливаем VPN…");
            else { stopRequested = true; StopSelf(); }
            return OwnsRecovery ? StartCommandResult.Sticky : StartCommandResult.NotSticky;
        }
        StartInForeground();
        if (intent?.Action == ActionStop)
        {
            stopRequest ??= intent.GetStringExtra(AndroidVpnServiceBridge.ExtraStopRequest);
            stopRequested = true;
            StopNetworkMonitor();
            starting?.Cancel();
            _ = StopTunnelAsync(stopService: true);
            return StartCommandResult.NotSticky;
        }

        if (intent?.Action == ActionStart || intent is null || intent.Action == global::Android.Net.VpnService.ServiceInterface)
        {
            stopRequested = false;
            startIntent = intent;
            _ = StartTunnelAsync();
            return OwnsRecovery ? StartCommandResult.Sticky : StartCommandResult.NotSticky;
        }
        stopRequested = true;
        StopSelf();
        return StartCommandResult.NotSticky;
    }

    public override void OnRevoke()
    {
        stopRequested = true;
        StopNetworkMonitor();
        starting?.Cancel();
        _ = StopTunnelAsync(stopService: true);
        base.OnRevoke();
    }

    public override void OnDestroy()
    {
        destroyed = true;
        if (socketDiagnosticsReceiver is not null)
        {
            try { UnregisterReceiver(socketDiagnosticsReceiver); } catch { }
            socketDiagnosticsReceiver.Dispose(); socketDiagnosticsReceiver = null;
        }
        if (wakeRelay is not null) { try { UnregisterReceiver(wakeRelay); } catch { } wakeRelay.Dispose(); wakeRelay = null; }
        starting?.Cancel();
        StopNetworkMonitor();
        StopForeground(StopForegroundFlags.Remove);
        _ = FinishDestroyAsync();
        base.OnDestroy();
    }

    private async Task FinishDestroyAsync()
    {
        // OnRevoke can trigger destruction while Run/Stop is still using the TUN.
        await lifecycle.WaitAsync();
        try
        {
            if (terminalReportSent) return;
            await CloseTunnelAsync();
            if (OwnsRecovery)
            {
                AndroidVpnRuntimeState.SetRecovering(this);
                AndroidVpnServiceBridge.PublishRecovering(this);
            }
            else
            {
                AndroidVpnRuntimeState.Clear(this);
                terminalReportSent = true;
                AndroidVpnServiceBridge.PublishStopped(this, TerminateVpnProcess, stopRequest, xrayStopped);
            }
        }
        finally { lifecycle.Release(); }
    }

    private async Task StartTunnelAsync()
    {
        await lifecycle.WaitAsync();
        var startupWatch = System.Diagnostics.Stopwatch.StartNew();
        var manualRequest = startIntent?.Action == ActionStart;
        try
        {
            if (destroyed || terminalReportSent) return;
            if (xrayRunning || amneziaRuntime is not null)
            {
                AndroidVpnServiceBridge.PublishStarted(this, amneziaRuntime?.Handshake);
                return;
            }
            Stage(VpnStartupStage.Profile);
            var persisted = startIntent is null ? null : AndroidVpnServiceBridge.RequestFromIntent(startIntent);
            persisted ??= await Task.Run(() => new AndroidVpnResumeStore(this).Load());
            startIntent = null;
            var saved = persisted ?? throw new InvalidOperationException("Сначала подключите VPN вручную, чтобы сохранить профиль для постоянного VPN.");
            if (stopRequested || destroyed) throw new System.OperationCanceledException();
            var request = (Profile: saved.Profile, SplitTunnelPolicy: new DiTunnel.Core.Connection.SplitTunnelPolicy(saved.Mode, saved.Domains, saved.Processes),
                saved.BlockAds, saved.Ipv4Only, saved.ContextAdApplications);
            SubscriptionAccess.EnsureAvailable(request.Profile);
            starting?.Dispose();
            starting = new CancellationTokenSource();
            // Validate before replacing the saved request. Recovery must use the latest
            // selected profile, including its current routing and ad-blocking settings.
            if (AmneziaWgProfileConverter.IsAmneziaWg(request.Profile))
                _ = AmneziaWgProfileConverter.Convert(request.Profile).TunnelDnsServers();
            else _ = XrayProfileConverter.Convert(request.Profile);
            await Task.Run(() => new AndroidVpnResumeStore(this).Save(saved), starting.Token);
            if (OwnsRecovery && PhysicalNetwork() is null)
            {
                AndroidVpnRuntimeState.SetRecovering(this);
                AndroidVpnServiceBridge.PublishRecovering(this);
                while (PhysicalNetwork() is null) await Task.Delay(1000, starting.Token);
            }
            starting.Token.ThrowIfCancellationRequested();
            var physicalNetwork = PhysicalNetwork()
                ?? throw new InvalidOperationException("Нет доступной физической сети.");
            // Claim the process-wide native callback before creating any new transport/TUN.
            // Retain explicit socket protection and physical-network binding.
            var networkHandle = physicalNetwork.NetworkHandle;
            socketTracker = SocketState.Open(Protect,
                descriptor => AndroidPhysicalNetwork.BindSocket(networkHandle, descriptor),
                () => global::LibXray.LibXray.RegisterDialerController(SocketController),
                () => global::LibXray.LibXray.RegisterListenerController(SocketController));
            xrayStopped = null;
            Stage(VpnStartupStage.Profile);
            var isAmneziaWg = AmneziaWgProfileConverter.IsAmneziaWg(request.Profile);
            var profileConfiguration = isAmneziaWg
                ? await StartAmneziaWgAsync(request.Profile, physicalNetwork, starting.Token)
                : XrayProfileConverter.Convert(request.Profile);
            profileConfiguration = profileConfiguration.WithIpv4Only(request.Ipv4Only);
            starting.Token.ThrowIfCancellationRequested();
            if (!isAmneziaWg) Stage(VpnStartupStage.Endpoint);
            var addresses = profileConfiguration.IsLocalProxy ? [IPAddress.Loopback]
                : await AndroidPhysicalNetwork.ResolveAsync(physicalNetwork, profileConfiguration.ServerHost, starting.Token);
            var serverAddress = addresses
                .Where(address => !request.Ipv4Only || address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .OrderBy(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1)
                .FirstOrDefault()
                ?? throw new InvalidOperationException("Не удалось определить IP-адрес VPN-сервера.");

            var awgConfiguration = isAmneziaWg ? AmneziaWgProfileConverter.Convert(request.Profile) : null;
            var supportsIpv4 = profileConfiguration.SupportsIpv4;
            var supportsIpv6 = profileConfiguration.SupportsIpv6;
            IReadOnlyList<string> dnsServers = XrayProfileConfiguration.DnsServersFor(request.Ipv4Only, awgConfiguration?.TunnelDnsServers() ?? ["1.1.1.1", "2606:4700:4700::1111"]);
            starting.Token.ThrowIfCancellationRequested();
            Stage(VpnStartupStage.Tun);
            var builder = new Builder(this)
                .SetSession("Di-Tunnel")
                .SetMtu(1400)
                .SetBlocking(true);
            // Advertising an unsupported family makes browsers attempt connections that
            // the AWG netstack cannot carry. Android blocks omitted families by default;
            // do not allow them to escape through the physical network.
            if (supportsIpv4) builder.AddAddress("172.19.0.1", 30).AddRoute("0.0.0.0", 0);
            if (supportsIpv6) builder.AddAddress("fd00:19::1", 126).AddRoute("::", 0);
            foreach (var dns in dnsServers) builder.AddDnsServer(dns);
            ApplyApplicationRules(builder, request.SplitTunnelPolicy, PackageName);
            tunnel = builder.Establish()
                ?? throw new InvalidOperationException("Android не создал TUN-интерфейс.");
            if (!SetUnderlyingNetworks([physicalNetwork]))
                throw new AndroidProbeException("TUN", "Connection");
            physicalNetworkHandle = physicalNetwork.NetworkHandle;
            AndroidNetworkJourney.Bind(journey, this, physicalNetwork);

            var xrayPolicy = PolicyForXray(request.SplitTunnelPolicy);
            var assetDirectory = request.BlockAds ? EnsureXrayAssets() : null;
            var contextAdUids = request.BlockAds && OperatingSystem.IsAndroidVersionAtLeast(30)
                ? AndroidContextAdFilter.TryRegister(this, request.ContextAdApplications ?? [], out contextAdFilter) : [];
            var sourceConfiguration = profileConfiguration.Build(serverAddress.ToString(), tun: true, splitTunnel: xrayPolicy,
                blockAds: request.BlockAds, dnsServers: dnsServers, contextAdUids: contextAdUids);
            var configuration = CreateAndroidConfiguration(sourceConfiguration, tunnel.Fd, assetDirectory);
            starting.Token.ThrowIfCancellationRequested();
            Stage(VpnStartupStage.Xray);
            xraySession = new AndroidXraySession(XrayRuntime, () => global::LibXray.LibXray.ResetDNS());
            await xraySession.StartAsync(() => global::LibXray.LibXray.SetDNS(SocketController, "1.1.1.1:53"),
                configuration, starting.Token);
            xrayRunning = true;
            starting.Token.ThrowIfCancellationRequested();
            Stage(VpnStartupStage.Connected);
            await Task.Run(() => new AndroidVpnResumeStore(this).Save(saved), starting.Token);
            starting.Token.ThrowIfCancellationRequested();
            StartNetworkMonitor();
            AndroidVpnRuntimeState.SetConnected(this, request.Profile, OwnsRecovery);
            UpdateNotification(isAmneziaWg ? "Туннель VPN запущен · AmneziaWG" : "Туннель VPN запущен");
            AndroidVpnServiceBridge.PublishStarted(this, amneziaRuntime?.Handshake);
        }
        catch (Exception error)
        {
            AndroidVpnRuntimeState.Clear(this);
            var handshake = amneziaRuntime?.Handshake;
            StopNetworkMonitor();
            await CloseTunnelAsync();
            if (destroyed) return;
            StopForeground(StopForegroundFlags.Remove);
            var failure = error is SubscriptionExhaustedException ? null
                : AndroidProbePolicy.StartupFailure(error, startupStage.ToString(), startupWatch.Elapsed.TotalMilliseconds);
            if (failure is not null) failure = ProbePolicy.WithAwgHandshake(failure, handshake);
            var message = failure is null ? SubscriptionAccess.ExhaustedMessage
                : $"Не удалось запустить Android VPN. {failure.Message}";
            if (error is not SubscriptionExhaustedException && !manualRequest && OwnsRecovery && PersistedRequestAvailable()) _ = RestartForRecoveryAsync();
            else
            {
                var wasStopping = stopRequested;
                stopRequested = true;
                terminalReportSent = true;
                StopSelf();
                if (wasStopping) AndroidVpnServiceBridge.PublishStopped(this, TerminateVpnProcess, stopRequest, xrayStopped);
                else AndroidVpnServiceBridge.PublishStartFailed(this, message, failure, TerminateVpnProcess);
            }
        }
        finally
        {
            lifecycle.Release();
        }
    }

    private bool PersistedRequestAvailable()
    {
        try { return new AndroidVpnResumeStore(this).Load() is not null; }
        catch { return false; }
    }

    private global::Android.Net.Network? PhysicalNetwork() => GetSystemService(ConnectivityService) is global::Android.Net.ConnectivityManager manager
        ? AndroidXrayProbeRunner.FindPhysicalNetwork(manager, physicalNetworkHandle) : null;

    private void StartNetworkMonitor()
    {
        if (!OwnsRecovery || networkMonitor is not null) return;
        var manager = (global::Android.Net.ConnectivityManager)GetSystemService(ConnectivityService)!;
        networkMonitor = new PhysicalNetworkMonitor(ScheduleNetworkEvaluation, journey);
        using var builder = new global::Android.Net.NetworkRequest.Builder();
        manager.RegisterNetworkCallback(builder.AddCapability(global::Android.Net.NetCapability.Internet)!
            .AddCapability(global::Android.Net.NetCapability.NotVpn)!.Build()!, networkMonitor);
    }

    private void ScheduleNetworkEvaluation()
    {
        lock (networkEvaluationGate)
        {
            if (!OwnsRecovery) return;
            networkEvaluation?.Cancel();
            networkEvaluation?.Dispose();
            networkEvaluation = new CancellationTokenSource();
            _ = EvaluateNetworkAsync(networkEvaluation.Token);
        }
    }

    private async Task EvaluateNetworkAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(300, token);
            if (!OwnsRecovery || !xrayRunning) return;
            var boundNetwork = physicalNetworkHandle;
            if (PhysicalNetwork()?.NetworkHandle == boundNetwork) return;
            try { journey?.Recovery(); } catch { }
            // Existing QUIC/UDP sockets remain bound to the old network. Updating
            // Android's VPN metadata cannot migrate them; recreate the native session.
            await RestartForRecoveryAsync(boundNetwork);
        }
        catch (System.OperationCanceledException) { }
        catch (Java.Lang.Exception error) { global::Android.Util.Log.Warn("DiTunnelVpn", error.GetType().Name); }
    }

    private async Task RestartForRecoveryAsync(long boundNetwork = 0)
    {
        var tunnelFailed = boundNetwork == 0;
        if (!OwnsRecovery || (tunnelFailed && Interlocked.Exchange(ref restarting, 1) != 0)) return;
        // Keep this foreground process alive while offline. Killing it here relied on
        // vendor Sticky restart scheduling and could leave recovery waiting forever.
        // The independent foreground controller waits for physical network callbacks,
        // sends STOP, and starts a fresh native process without an Activity.
        try
        {
            // A live tunnel stays published until the controller accepts the handover.
            if (tunnelFailed)
            {
                AndroidVpnRuntimeState.SetRecovering(this);
                AndroidVpnServiceBridge.PublishRecovering(this);
                UpdateNotification("Восстанавливаем VPN…");
            }
            StartForegroundService(new Intent().SetComponent(new ComponentName(PackageName!,
                "com.divintyinteractive.ditunnel.VpnControlService"))
                .SetAction("com.divintyinteractive.ditunnel.control.RECOVER")
                .PutExtra(RecoveryProcessExtra, global::Android.OS.Process.MyPid())
                .PutExtra(RecoveryNetworkExtra, boundNetwork));
        }
        catch
        {
            if (tunnelFailed) Interlocked.Exchange(ref restarting, 0);
            await Task.Delay(2000);
            if (!OwnsRecovery) return;
            if (tunnelFailed) _ = RestartForRecoveryAsync();
            else ScheduleNetworkEvaluation();
        }
    }

    private void StopNetworkMonitor()
    {
        lock (networkEvaluationGate)
        {
            networkEvaluation?.Cancel();
            networkEvaluation?.Dispose();
            networkEvaluation = null;
        }
        if (networkMonitor is not null && GetSystemService(ConnectivityService) is global::Android.Net.ConnectivityManager manager)
        {
            try { manager.UnregisterNetworkCallback(networkMonitor); } catch (Java.Lang.IllegalArgumentException) { }
            networkMonitor.Dispose();
        }
        networkMonitor = null;
    }

    private sealed class PhysicalNetworkMonitor(Action changed, NetworkJourneyJournal? journey) : global::Android.Net.ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(global::Android.Net.Network network) => changed();
        public override void OnLost(global::Android.Net.Network network)
        {
            try { journey?.Lost(network.NetworkHandle); } catch { }
            changed();
        }
        public override void OnCapabilitiesChanged(global::Android.Net.Network network, global::Android.Net.NetworkCapabilities capabilities)
        {
            AndroidNetworkJourney.Observe(journey, network, capabilities);
            changed();
        }
    }

    private sealed class WakeRelay(DiTunnelVpnService service) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            // Wake the controls process without an Activity, including after its eviction.
            service.SendBroadcast(new Intent().SetClassName(service.PackageName!, "com.divintyinteractive.ditunnel.VpnStatusReceiver"));
            service.ScheduleNetworkEvaluation();
        }
    }

    private async Task<XrayProfileConfiguration> StartAmneziaWgAsync(DiTunnel.Core.Profiles.ImportedProfile profile,
        global::Android.Net.Network network, CancellationToken cancellationToken)
    {
        Stage(VpnStartupStage.Endpoint);
        var configuration = AmneziaWgProfileConverter.Convert(profile);
        var endpoint = IPAddress.TryParse(configuration.ServerHost, out var ip) ? ip : null;
        if (endpoint is null)
        {
            // Physical-network DNS may block. Never hold Android's main service thread
            // during a widget/tile command, and leave time for the handshake/start bridge.
            try
            {
                endpoint = await Task.Run(() => (network.GetAllByName(configuration.ServerHost) ?? [])
                    .Select(address => IPAddress.Parse(address.HostAddress!))
                    .OrderBy(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault(), cancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
            }
            catch (TimeoutException) { throw new InvalidOperationException("Не удалось определить IP-адрес VPN-сервера."); }
        }
        if (endpoint is null) throw new InvalidOperationException("Не удалось определить IP-адрес VPN-сервера.");
        cancellationToken.ThrowIfCancellationRequested();
        Stage(VpnStartupStage.AwgTransport);
        amneziaRuntime = new AndroidAwgBridgeClient(this, configuration, endpoint.ToString(), network.NetworkHandle, Stage);
        amneziaRuntime.Disconnected += () =>
        {
            if (stopRequested) return;
            starting?.Cancel();
            if (!xrayRunning) return; // StartAsync will report the failed startup to its caller.
            AndroidVpnRuntimeState.Clear(this);
            if (OwnsRecovery) _ = RestartForRecoveryAsync();
            else
            {
                StopSelf();
                AndroidVpnServiceBridge.PublishStartFailed(this, "Служебный процесс AmneziaWG завершился.", delivered: TerminateVpnProcess);
            }
        };
        return await amneziaRuntime.StartAsync(cancellationToken);
    }

    private static void ApplyApplicationRules(Builder builder, DiTunnel.Core.Connection.SplitTunnelPolicy policy, string? ownPackageName)
    {
        if (policy.Mode == DiTunnel.Core.Connection.SplitTunnelMode.ProxyAll) return;
        var packageNames = policy.Processes.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToList();
        if (packageNames.Count == 0) return;
        // With an allow-list Android otherwise routes Di-Tunnel itself outside the VPN. libXray
        // still calls ProtectFd for its outbound sockets and treats Android's `false` as fatal.
        // Include the service package so ProtectFd can explicitly move those sockets outside TUN.
        if (policy.Mode == DiTunnel.Core.Connection.SplitTunnelMode.ProxySelected && !string.IsNullOrWhiteSpace(ownPackageName))
            packageNames.Add(ownPackageName);
        foreach (var packageName in packageNames.Distinct(StringComparer.Ordinal))
        {
            try
            {
                if (policy.Mode == DiTunnel.Core.Connection.SplitTunnelMode.BypassSelected)
                    builder.AddDisallowedApplication(packageName);
                else
                    builder.AddAllowedApplication(packageName);
            }
            catch (PackageManager.NameNotFoundException) { }
        }
    }

    private static DiTunnel.Core.Connection.SplitTunnelPolicy PolicyForXray(DiTunnel.Core.Connection.SplitTunnelPolicy policy)
    {
        // Android's allow-list already limits TUN to the selected applications. Those packets
        // must then use Xray's proxy by default; package names cannot be matched as desktop
        // process names inside a TUN inbound.
        if (policy.Mode == DiTunnel.Core.Connection.SplitTunnelMode.ProxySelected && policy.Processes.Count > 0)
            return DiTunnel.Core.Connection.SplitTunnelPolicy.Default;
        return new(policy.Mode, policy.Domains, []);
    }

    private async Task StopTunnelAsync(bool stopService)
    {
        await lifecycle.WaitAsync();
        try
        {
            if (terminalReportSent) return;
            await CloseTunnelAsync();
            AndroidVpnRuntimeState.Clear(this);
            StopForeground(StopForegroundFlags.Remove);
            terminalReportSent = true;
            if (stopService) StopSelf();
            // The UI normally retires this Go runtime after STOPPED. A notification
            // stop can outlive the UI. Retire it after ordered delivery in that case too.
            AndroidVpnServiceBridge.PublishStopped(this, TerminateVpnProcess, stopRequest, xrayStopped);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    private void StartInForeground()
    {
        var notification = BuildNotification("VPN готовится к запуску");

        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
        else
            StartForeground(NotificationId, notification);
    }

    private Notification.Action CreateStopAction()
    {
        // The control process owns START, verification and the entire retry loop.
        // Stopping only the isolated VPN service leaves that loop free to retry.
        var stopIntent = new Intent().SetComponent(new ComponentName(PackageName!,
            "com.divintyinteractive.ditunnel.VpnControlService")).SetAction(AndroidControlActions.Disconnect);
        var stopPendingIntent = PendingIntent.GetForegroundService(
            this,
            0,
            stopIntent,
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)
            ?? throw new InvalidOperationException("Android не создал действие отключения VPN.");
        return new Notification.Action.Builder(
                Icon.CreateWithResource(this, Resource.Drawable.ic_vpn_status),
                AndroidLocalization.T("Отключить"),
                stopPendingIntent)
            .Build();
    }

    private Notification BuildNotification(string text)
    {
        var builder = new Notification.Builder(this, NotificationChannelId)
            .SetSmallIcon(Resource.Drawable.ic_vpn_status)
            .SetContentTitle("Di-Tunnel")
            .SetContentText(AndroidLocalization.T(text))
            .SetOngoing(true)
            .SetCategory(Notification.CategoryService);
        builder.AddAction(CreateStopAction());
        return builder.Build();
    }

    private void UpdateNotification(string text)
    {
        var manager = GetSystemService(NotificationService) as NotificationManager;
        manager?.Notify(NotificationId, BuildNotification(text));
    }

    private async Task CloseTunnelAsync()
    {
        xrayRunning = false;
        var clean = true;
        try
        {
            if (xraySession is not null)
            {
                clean = false;
                await xraySession.DisposeAsync();
                xrayStopped = xraySession.StopSucceeded;
                clean = xraySession.CleanupSucceeded;
            }
        }
        finally
        {
            xraySession = null;
            if (clean) clean = AndroidContextAdFilter.TryUnregister(contextAdFilter);
            contextAdFilter = null;
            if (socketTracker is { } tracker) SocketState.Close(tracker, clean);
            socketTracker = null;
        }
        var awg = amneziaRuntime;
        amneziaRuntime = null;
        try { if (awg is not null) await awg.DisposeAsync(); }
        finally
        {
            using var descriptor = tunnel;
            tunnel = null;
            descriptor?.Close();
        }
    }

    private static void TerminateVpnProcess() => global::Android.OS.Process.KillProcess(global::Android.OS.Process.MyPid());

    private string EnsureXrayAssets()
    {
        var directory = Path.Combine(FilesDir?.AbsolutePath ?? throw new InvalidOperationException("Каталог приложения Android недоступен."), "xray-assets");
        Directory.CreateDirectory(directory);
        foreach (var name in new[] { "geoip.dat", "geosite.dat" })
        {
            var destination = Path.Combine(directory, name);
            if (File.Exists(destination) && new FileInfo(destination).Length > 0) continue;
            using var source = Assets?.Open(name) ?? throw new InvalidOperationException($"Ресурс Xray {name} отсутствует.");
            using var target = File.Create(destination);
            source.CopyTo(target);
        }
        return directory;
    }

    private static string CreateAndroidConfiguration(string source, int tunFileDescriptor, string? assetDirectory)
    {
        var root = JsonNode.Parse(source)?.AsObject()
            ?? throw new FormatException("Xray вернул пустую конфигурацию.");
        var environment = new JsonObject
        {
            ["xray.tun.fd"] = tunFileDescriptor.ToString(CultureInfo.InvariantCulture)
        };
        if (assetDirectory is not null) environment["xray.location.asset"] = assetDirectory;
        root["env"] = environment;
        var settings = root["inbounds"]?[0]?["settings"]?.AsObject()
            ?? throw new FormatException("В конфигурации Xray отсутствует TUN inbound.");
        settings["name"] = "DiTunnel";
        settings.Remove("autoOutboundsInterface");
        return root.ToJsonString();
    }

    private static readonly LibXrayInvocation XrayRuntime = new(global::LibXray.LibXray.Invoke);

    private void CreateNotificationChannel()
    {
        var manager = GetSystemService(NotificationService) as NotificationManager
            ?? throw new InvalidOperationException("Android NotificationManager недоступен.");
        var channel = new NotificationChannel(
            NotificationChannelId,
            AndroidLocalization.T("VPN-подключение"),
            NotificationImportance.Low)
        {
            Description = AndroidLocalization.T("Состояние VPN и безопасное отключение Di-Tunnel")
        };
        manager.CreateNotificationChannel(channel);
    }

    private sealed class SocketDiagnosticsReceiver(DiTunnelVpnService service) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.GetStringExtra(AndroidVpnServiceBridge.ExtraSocketRequest) is { } request && service.socketTracker is { } tracker)
                AndroidVpnServiceBridge.PublishSocketDiagnostics(service, request, tracker.Snapshot());
        }
    }

    private sealed class XrayDialerController : Java.Lang.Object, global::LibXray.IDialerController
    {
        public bool ProtectFd(long fileDescriptor) => SocketState.ProtectFd(fileDescriptor);
    }
}
