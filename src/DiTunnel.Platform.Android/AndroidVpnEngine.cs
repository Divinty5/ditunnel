using Android.Content;
using ConnectivityManager = Android.Net.ConnectivityManager;
using NetCapability = Android.Net.NetCapability;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;

namespace DiTunnel.Platform.Android;

public sealed class AndroidVpnEngine : IProfileVpnEngine
{
    public const string KeepAliveAction = "com.divintyinteractive.ditunnel.control.HOLD_CONNECTION";
    private readonly Context context;
    private readonly IAndroidVpnPermissionRequester permissionRequester;
    private readonly Func<SplitTunnelPolicy> splitTunnelPolicy;
    private readonly Func<bool> blockAds;
    private readonly Func<bool> ipv4Only;
    private readonly Func<IReadOnlyList<string>> contextAdApplications;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly object connectionLock = new();
    private CancellationTokenSource? pendingConnection;
    private TaskCompletionSource? pendingCompletion;
    private readonly CancellationTokenSource lifetime = new();
    private readonly AndroidHealthMonitorTokens healthMonitor = new();
    private PhysicalNetworkCallback? networkCallback;
    private RuntimeNetworkCallback? runtimeNetworkCallback;
    private readonly AndroidNetworkRecoveryDiagnostics networkRecovery;
    private readonly NetworkJourneyJournal journey;
    private CancellationTokenSource? recoveryCancellation;
    private readonly object networkSignalLock = new();
    private TaskCompletionSource networkChanged = NewNetworkSignal();
    private ImportedProfile? activeProfile;
    private VpnStatus status;
    private bool disposed;
    private int explicitDisconnects;

    public AndroidVpnEngine(Context context, IAndroidVpnPermissionRequester permissionRequester, Func<SplitTunnelPolicy>? splitTunnelPolicy = null, Func<bool>? blockAds = null, Func<bool>? ipv4Only = null, Func<IReadOnlyList<string>>? contextAdApplications = null)
    {
        this.context = context.ApplicationContext
            ?? throw new InvalidOperationException("Android ApplicationContext недоступен.");
        this.permissionRequester = permissionRequester;
        this.splitTunnelPolicy = splitTunnelPolicy ?? (() => SplitTunnelPolicy.Default);
        this.blockAds = blockAds ?? (() => false);
        this.ipv4Only = ipv4Only ?? (() => true);
        this.contextAdApplications = contextAdApplications ?? (() => []);
        status = AndroidVpnRuntimeState.ReadStatus(this.context);
        activeProfile = AndroidVpnRuntimeState.ReadActiveProfile(this.context);
        AndroidVpnServiceBridge.Register(this.context);
        AndroidVpnServiceBridge.StatusReceived += OnServiceStatusReceived;
        AndroidVpnServiceBridge.ExternalStopReceived += OnExternalStopReceived;
        networkRecovery = new(this.context.GetSystemService(Context.ConnectivityService) as ConnectivityManager);
        journey = new(AndroidNetworkJourney.PathFor(this.context, service: false));
        journey.Status(status);
        RegisterNetworkMonitor();
        if (status.State == VpnConnectionState.Connected) StartHealthMonitor();
        else if (CanRecoverAfterSystemStop) _ = RecoverConnectionAsync();
    }

    public VpnStatus Status => AndroidVpnStatePolicy.Reconcile(status, AndroidVpnRuntimeState.ReadStatus(context),
        pendingConnection is not null || recoveryCancellation is not null || status.State == VpnConnectionState.Disconnecting);
    public void RefreshRuntimeState()
    {
        var observed = Status;
        if (observed.State != status.State)
        {
            if (observed.State == VpnConnectionState.Connected) activeProfile = AndroidVpnRuntimeState.ReadActiveProfile(context);
            SetStatus(observed);
            if (observed.State == VpnConnectionState.Connected) StartHealthMonitor();
        }
    }
    public ImportedProfile? ActiveProfile => activeProfile;
    public bool CanRecoverAfterSystemStop => !disposed && Volatile.Read(ref explicitDisconnects) == 0 && pendingConnection is null
        && AndroidVpnRuntimeState.ServiceOwnsRecovery(context) && !AndroidVpnRuntimeState.IsVpnProcessAlive(context);
    public bool RequiresAdministrator => false;
    public bool IsNetworkProtectionActive => AndroidVpnRuntimeState.IsVpnProcessRunning(context);
    public bool ManagesTunnelHealth => true;
    public string NetworkRecoveryReport => networkRecovery.Report;
    public bool HasNetworkJourneyDiagnostics => true;
    public string NetworkJourneyReport => journey.Report(AndroidNetworkJourney.PathFor(context, service: true), 48);
    public event EventHandler<VpnStatus>? StatusChanged;
    // Owned by the foreground control service, independently of an Activity. A fresh
    // native process is started explicitly; Sticky restart is only the OS fallback.
    public async Task RecoverConnectionAsync(int requestedProcessId = 0, long boundNetwork = 0)
    {
        // A handover can arrive while the current session is still being verified,
        // including verification at the end of a previous handover.
        Task operation;
        lock (connectionLock)
            operation = (recoveryCancellation is null ? pendingCompletion?.Task : recoveryTask) ?? Task.CompletedTask;
        await operation;
        RefreshRuntimeState();
        if (!AndroidVpnRuntimeState.ServiceOwnsRecovery(context) || status.State == VpnConnectionState.Disconnecting) return;
        if (boundNetwork == 0 && status.State == VpnConnectionState.Connected) return;
        if (!RecoveryRequestIsCurrent(requestedProcessId, boundNetwork)) return;
        using var permission = global::Android.Net.VpnService.Prepare(context);
        if (permission is not null)
        {
            SetStatus(new(VpnConnectionState.Error, "Откройте Di-Tunnel и подтвердите разрешение на VPN."));
            return;
        }
        if (AndroidVpnRuntimeState.ReadActiveProfile(context) is not { } profile) return;
        activeProfile = profile;
        BeginRecovery(requestedProcessId, boundNetwork);
        var recovery = recoveryTask;
        if (recovery is not null) await recovery;
    }

    private bool RecoveryRequestIsCurrent(int requestedProcessId, long boundNetwork)
    {
        if (requestedProcessId != 0 && (AndroidVpnRuntimeState.ProcessId(context) != requestedProcessId ||
            !AndroidVpnRuntimeState.ServiceOwnsRecovery(context))) return false;
        if (boundNetwork == 0) return true;
        try
        {
            return context.GetSystemService(Context.ConnectivityService) is ConnectivityManager manager &&
                AndroidXrayProbeRunner.FindPhysicalNetwork(manager, boundNetwork)?.NetworkHandle != boundNetwork;
        }
        catch (Java.Lang.Exception) { return false; }
    }
    private Task? recoveryTask;
    public void RefreshNotification()
    {
        if (status.State == VpnConnectionState.Connected)
            context.StartService(new Intent(context, typeof(DiTunnelVpnService)).SetAction(DiTunnelVpnService.ActionRefreshNotification));
    }

    public async Task ConnectAsync(ImportedProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        SubscriptionAccess.EnsureAvailable(profile);
        AndroidSplitTunnelPolicy.Validate(splitTunnelPolicy());
        CancelRecovery();
        await lifecycle.WaitAsync(cancellationToken);
        using var operation = BeginConnection(cancellationToken);
        cancellationToken = operation.Token;
        try
        {
            if (status.State is not (VpnConnectionState.Disconnected or VpnConnectionState.Error))
                throw new InvalidOperationException("VPN уже подключается или подключён.");
            networkRecovery.Interrupt();
            SetStatus(new(VpnConnectionState.Connecting, "Запрашиваем разрешение Android на VPN…"));
            var networkCheck = System.Diagnostics.Stopwatch.StartNew();
            if (!await HasAvailablePhysicalNetworkAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                const string message = "Нет подключения к интернету. Включите Wi-Fi или мобильную сеть и повторите подключение.";
                var failure = ProbePolicy.NetworkUnavailable("VPN", networkCheck.Elapsed.TotalMilliseconds, "Android");
                activeProfile = profile;
                SetStatus(new(VpnConnectionState.Error, message, Probe: failure));
                throw new ProbeFailureException("Сеть", "Offline", message) { Diagnostics = failure.Diagnostics };
            }
            await ConnectWithRetriesAsync(profile, cancellationToken, recovering: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            activeProfile = null;
            SetStatus(VpnStatus.Disconnected);
            throw;
        }
        catch (Exception error)
        {
            StopHealthMonitor();
            SetConnectionFailure(profile, error, cancellationToken);
            throw;
        }
        finally { EndConnection(operation); lifecycle.Release(); }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref explicitDisconnects);
        try
        {
            // Cancellation must precede the lifecycle wait: START owns that semaphore.
            lock (connectionLock) pendingConnection?.Cancel();
            CancelRecovery();
            StopHealthMonitor();
            await lifecycle.WaitAsync(cancellationToken);
            try
            {
                if (status.State == VpnConnectionState.Disconnected && !AndroidVpnRuntimeState.IsVpnProcessAlive(context)) return;
                var observe = status.State == VpnConnectionState.Connected;
                if (observe) networkRecovery.Begin(networkCallback?.SingleAvailableNetworkHandle);
                SetStatus(new(VpnConnectionState.Disconnecting, "Останавливаем VPN…"));
                StopHealthMonitor();
                var stopped = false;
                try { await StopCoreAsync(cancellationToken, observe); stopped = true; }
                finally { if (observe) networkRecovery.StopFinished(stopped); }
                activeProfile = null;
                SetStatus(new(VpnConnectionState.Disconnected, "VPN отключён."));
            }
            finally { lifecycle.Release(); }
        }
        finally { Interlocked.Decrement(ref explicitDisconnects); }
    }

    public async Task SwitchAsync(ImportedProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        SubscriptionAccess.EnsureAvailable(profile);
        AndroidSplitTunnelPolicy.Validate(splitTunnelPolicy());
        CancelRecovery();
        await lifecycle.WaitAsync(cancellationToken);
        using var operation = BeginConnection(cancellationToken);
        cancellationToken = operation.Token;
        try
        {
            networkRecovery.Interrupt();
            SetStatus(new(VpnConnectionState.Reconnecting, $"Останавливаем текущий туннель перед переключением на {profile.DisplayName}…"));
            StopHealthMonitor();
            await StopCoreAsync(cancellationToken);
            SetStatus(new(VpnConnectionState.Reconnecting, $"Запускаем Android VPN для сервера {profile.DisplayName}…"));
            await ConnectWithRetriesAsync(profile, cancellationToken, recovering: true);
        }
        catch (Exception error)
        {
            // Manual switches have no recovery loop to transition a failed start out of
            // Reconnecting. Otherwise the tile/widgets would stay busy indefinitely.
            StopHealthMonitor();
            SetConnectionFailure(profile, error, cancellationToken);
            throw;
        }
        finally { EndConnection(operation); lifecycle.Release(); }
    }

    private CancellationTokenSource BeginConnection(CancellationToken token)
    {
        var operation = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        lock (connectionLock)
        {
            pendingConnection = operation;
            pendingCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return operation;
    }
    private void EndConnection(CancellationTokenSource operation)
    {
        TaskCompletionSource? completed = null;
        lock (connectionLock)
            if (ReferenceEquals(pendingConnection, operation))
            {
                pendingConnection = null;
                completed = pendingCompletion;
                pendingCompletion = null;
            }
        completed?.TrySetResult();
    }

    public Task WaitForConnectionOperationAsync()
    {
        lock (connectionLock) return pendingCompletion?.Task ?? Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        CancelRecovery();
        lifetime.Cancel();
        if (status.State != VpnConnectionState.Disconnected)
            await DisconnectAsync(CancellationToken.None);
        UnregisterNetworkMonitor();
        networkRecovery.Dispose();
        AndroidVpnServiceBridge.StatusReceived -= OnServiceStatusReceived;
        AndroidVpnServiceBridge.ExternalStopReceived -= OnExternalStopReceived;
        lifetime.Dispose();
        lifecycle.Dispose();
    }

    private async Task ConnectWithRetriesAsync(ImportedProfile profile, CancellationToken token, bool recovering)
    {
        // A retry can spend minutes between native VPN sessions. Keep the existing
        // foreground controller alive until EndConnection, also for Activity starts.
        context.StartForegroundService(new Intent().SetComponent(new ComponentName(context.PackageName!,
            "com.divintyinteractive.ditunnel.VpnControlService")).SetAction(KeepAliveAction));
        StopHealthMonitor();
        var history = new AndroidConnectionAttemptHistory();
        var cleanup = new AndroidAttemptCleanup(() => StopCoreAsync(CancellationToken.None));
        try
        {
            await AndroidConnectionAttempts.RunAsync(
                (attempt, cancellation) => ConnectCoreAsync(profile, cancellation, recovering, attempt, history, cleanup),
                async (schedule, lastError, cancellation) =>
                {
                    await WaitForAvailablePhysicalNetworkAsync(cancellation);
                    if (!recovering && schedule.Attempt == 1) return;
                    var delay = schedule.Attempt == 1 ? TimeSpan.Zero : schedule.Delay;
                    SetStatus(new(recovering ? VpnConnectionState.Reconnecting : VpnConnectionState.Connecting,
                        $"Подключаем VPN, попытка {schedule.Attempt} из {ConnectionAttempts.MaximumAttempts}…"));
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation);
                    await WaitForAvailablePhysicalNetworkAsync(cancellation);
                }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            StopHealthMonitor();
            // Cancellation can arrive just after the final successful native start.
            try { await cleanup.StopAsync(); } catch { }
            throw;
        }
    }

    private async Task ConnectCoreAsync(ImportedProfile profile, CancellationToken cancellationToken, bool recovering, int attempt,
        AndroidConnectionAttemptHistory history, AndroidAttemptCleanup cleanup)
    {
        SubscriptionAccess.EnsureAvailable(profile);
        if (!await permissionRequester.RequestAsync(cancellationToken))
        {
            SetStatus(new(VpnConnectionState.Disconnected, "Разрешение на VPN не предоставлено."));
            return;
        }

        SetStatus(new(recovering ? VpnConnectionState.Reconnecting : VpnConnectionState.Connecting,
            recovering ? $"Запускаем новый туннель через {profile.DisplayName}…" : "Запускаем Android VPN…"));
        var completion = AndroidVpnServiceBridge.ExpectStart();
        var startupWatch = System.Diagnostics.Stopwatch.StartNew();
        AndroidVpnStartupDiagnostics.Record(context, VpnStartupStage.Service);
        ProbeHandshakeDiagnostics? handshake = null;
        try
        {
            cleanup.Starting();
            context.StartForegroundService(AndroidVpnServiceBridge.CreateStartIntent(context, profile, splitTunnelPolicy(), blockAds(), ipv4Only(), contextAdApplications()));
            VpnStatus started;
            try { started = await completion.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken); }
            catch (TimeoutException)
            {
                throw new TimeoutException($"{AndroidLocalization.T("Android VPN не подтвердил запуск за 30 секунд.")} ({AndroidVpnStartupDiagnostics.Read(context)})");
            }
            if (started.State != VpnConnectionState.Connected)
            {
                var message = started.Message ?? "Не удалось запустить Android VPN.";
                if (started.Probe is { Diagnostics: { } diagnostics } failure)
                    throw new AndroidVpnStartupException(message, failure, diagnostics);
                throw new AndroidProbeException("Xray", "Runtime");
            }
            activeProfile = profile;
            handshake = started.Probe?.Diagnostics?.AwgHandshake;
            var connectedAt = DateTimeOffset.UtcNow;
            SetStatus(new(recovering ? VpnConnectionState.Reconnecting : VpnConnectionState.Connecting,
                "Туннель Android VPN запущен. Проверяем HTTPS через VPN…",
                connectedAt));
            var check = ProbePolicy.WithProfileContext(await new AndroidServerProbe(context).ProbeActiveTunnelAsync(cancellationToken), profile);
            if (await AndroidVpnServiceBridge.ReadSocketDiagnosticsAsync(context, cancellationToken) is { } sockets)
                check = ProbePolicy.WithSocketDiagnostics(check, sockets);
            cancellationToken.ThrowIfCancellationRequested();
            check = history.Record(ProbePolicy.WithAwgHandshake(check, handshake), attempt);
            AndroidConnectionAttempts.RequireVerified(check);
            SetStatus(new(VpnConnectionState.Connected,
                AndroidProbePolicy.TunnelMessage(check), connectedAt, check.Milliseconds, check));
            StartHealthMonitor();
        }
        catch (Exception error)
        {
            StopHealthMonitor();
            // The outer cancellation handler owns STOP for a cancelled start.
            // A second STOP would start another :vpn process just to tear it down.
            cancellationToken.ThrowIfCancellationRequested();
            try { await cleanup.StopAsync(); } catch { }
            cancellationToken.ThrowIfCancellationRequested();
            var failure = error is AndroidVpnStartupException startup ? startup.Result
                : AndroidProbePolicy.StartupFailure(error, "Служба VPN", startupWatch.Elapsed.TotalMilliseconds);
            failure = ProbePolicy.WithProfileContext(history.Record(ProbePolicy.WithAwgHandshake(failure, handshake), attempt), profile);
            activeProfile = profile;
            // Publish every completed attempt, rather than retaining an old green
            // latency in the profile list until all ten attempts have failed.
            SetStatus(new(VpnConnectionState.Reconnecting, failure.Message, Probe: failure));
            throw new AndroidVpnStartupException(failure.Message, failure, failure.Diagnostics!);
        }
    }

    private void SetConnectionFailure(ImportedProfile profile, Exception error, CancellationToken cancellationToken)
    {
        var exhausted = error as AndroidConnectionAttemptsExhaustedException;
        var lastError = exhausted?.LastError ?? error;
        var failure = cancellationToken.IsCancellationRequested ? null : (lastError as AndroidVpnStartupException)?.Result;
        if (!cancellationToken.IsCancellationRequested && failure is null && lastError is ProbeFailureException { Diagnostics: { } details })
            failure = ProbePolicy.Failure(lastError, details.Stage, details.Method, details.DurationMilliseconds);
        if (failure is not null) failure = ProbePolicy.WithProfileContext(failure, profile);
        activeProfile = cancellationToken.IsCancellationRequested ? null : profile;
        var message = error is InvalidOperationException or NotSupportedException or FormatException or TimeoutException
            ? error.Message : "Не удалось запустить Android VPN.";
        if (exhausted is not null) message = exhausted.Message + (failure is null ? "" : " " + failure.Message);
        else if (failure is not null) message = "Не удалось запустить Android VPN. " + failure.Message;
        SetStatus(cancellationToken.IsCancellationRequested ? VpnStatus.Disconnected
            : new(VpnConnectionState.Error, message, Probe: failure));
    }

    private async Task<bool> StopCoreAsync(CancellationToken cancellationToken, bool observe = false)
    {
        try { return await StopNativeSessionAsync(cancellationToken, observe); }
        finally
        {
            // STOP may time out after a native crash. Clear the recovery owner even
            // then, or a later widget refresh can resurrect an exhausted operation.
            AndroidVpnRuntimeState.Clear(context);
        }
    }

    private async Task<bool> StopNativeSessionAsync(CancellationToken cancellationToken, bool observe)
    {
        bool? xrayStopped;
        // RunningAppProcesses is deliberately incomplete on current Android versions and
        // some vendor firmwares. It must never be used as a condition for sending STOP:
        // otherwise the UI becomes disconnected while VpnService keeps its TUN descriptor.
        try
        {
            xrayStopped = await AndroidVpnServiceBridge.RequestStopAsync(context, cancellationToken);
            if (observe) networkRecovery.Acknowledge(true, xrayStopped);
        }
        catch (TimeoutException)
        {
            if (observe) networkRecovery.Acknowledge(false);
            // A blocked/crashed native runtime cannot acknowledge STOP. Terminating
            // our isolated process still closes all its sockets and TUN descriptors.
            AndroidVpnRuntimeState.TerminateVpnProcess(context);
            await Task.Delay(400, cancellationToken);
            return false;
        }
        catch
        {
            AndroidVpnRuntimeState.TerminateVpnProcess(context);
            throw;
        }
        // STOPPED has now been delivered to this process, so it is safe to terminate the
        // old isolated Go runtime without racing the acknowledgement broadcast.
        AndroidVpnRuntimeState.TerminateVpnProcess(context);
        // RunningAppProcesses is stale/incomplete on several vendor firmwares; polling it
        // added an unpredictable 2-5 seconds. SIGKILL plus a fixed teardown window is the
        // deterministic boundary before Android creates the fresh :vpn process.
        await Task.Delay(400, cancellationToken);
        return xrayStopped == true;
    }

    private void StartHealthMonitor()
    {
        _ = WatchVpnProcessAsync(healthMonitor.Start(lifetime.Token));
        ScheduleNetworkEvaluation();
    }

    private async Task WatchVpnProcessAsync(CancellationToken token)
    {
        try
        {
            var health = new AndroidTunnelHealth();
            var nextCheck = AndroidConnectionAttempts.IsVerified(status.Probe ?? new(null, ""))
                ? DateTimeOffset.UtcNow.AddMinutes(1) : DateTimeOffset.UtcNow;
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(2000, token);
                if (status.State != VpnConnectionState.Connected) continue;
                if (!AndroidVpnRuntimeState.IsVpnProcessRunning(context)) { BeginRecovery(); return; }
                if (DateTimeOffset.UtcNow < nextCheck || activeProfile is not { } profile) continue;
                var connectedAt = status.ConnectedAt;
                var check = ProbePolicy.WithProfileContext(await new AndroidServerProbe(context).ProbeActiveTunnelAsync(token), profile);
                if (await AndroidVpnServiceBridge.ReadSocketDiagnosticsAsync(context, token) is { } sockets)
                    check = ProbePolicy.WithSocketDiagnostics(check, sockets);
                token.ThrowIfCancellationRequested();
                if (status.State != VpnConnectionState.Connected || status.ConnectedAt != connectedAt ||
                    activeProfile is not { } current || current.Content != profile.Content || current.SourceId != profile.SourceId) return;
                var recover = health.Observe(check);
                SetStatus(new(VpnConnectionState.Connected, AndroidProbePolicy.TunnelMessage(check),
                    connectedAt, check.Milliseconds, check));
                if (recover) { BeginRecovery(); return; }
                nextCheck = DateTimeOffset.UtcNow + (health.Failures == 1 ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(1));
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            // An unexpected probe/service failure must not silently kill monitoring.
            if (!token.IsCancellationRequested && status.State == VpnConnectionState.Connected) BeginRecovery();
        }
    }

    private void RegisterNetworkMonitor()
    {
        var manager = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
        if (manager is null || networkCallback is not null) return;
        var callback = new PhysicalNetworkCallback(ScheduleNetworkEvaluation, journey);
        networkCallback = callback;
        using var builder = new global::Android.Net.NetworkRequest.Builder()
            ?? throw new InvalidOperationException("Android не создал запрос наблюдения за сетью.");
        _ = builder.AddCapability(NetCapability.Internet);
        _ = builder.AddCapability(NetCapability.NotVpn);
        var request = builder.Build() ?? throw new InvalidOperationException("Android не создал запрос наблюдения за сетью.");
        manager.RegisterNetworkCallback(request, callback);
        runtimeNetworkCallback = new RuntimeNetworkCallback(ScheduleRuntimeRefresh, networkRecovery.ObserveVpn);
        using var vpnBuilder = new global::Android.Net.NetworkRequest.Builder();
        manager.RegisterNetworkCallback(vpnBuilder.RemoveCapability(NetCapability.NotVpn)!
            .AddTransportType(global::Android.Net.TransportType.Vpn)!.Build()!, runtimeNetworkCallback);
    }

    private void ScheduleRuntimeRefresh()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, lifetime.Token);
                if (disposed) return;
                RefreshRuntimeState();
                if (CanRecoverAfterSystemStop) await RecoverConnectionAsync();
            }
            catch (OperationCanceledException) { }
            catch { /* The next network/wake event retries; never report a cached Connected state. */ }
        });
    }

    private void StopHealthMonitor() => healthMonitor.Stop();

    private void UnregisterNetworkMonitor()
    {
        if (runtimeNetworkCallback is not null && context.GetSystemService(Context.ConnectivityService) is ConnectivityManager runtimeManager)
        {
            try { runtimeManager.UnregisterNetworkCallback(runtimeNetworkCallback); } catch (ArgumentException) { }
            runtimeNetworkCallback.Dispose();
            runtimeNetworkCallback = null;
        }
        if (networkCallback is not null && context.GetSystemService(Context.ConnectivityService) is ConnectivityManager manager)
        {
            try { manager.UnregisterNetworkCallback(networkCallback); } catch (ArgumentException) { }
        }
        networkCallback?.Dispose();
        networkCallback = null;
    }

    private void ScheduleNetworkEvaluation()
    {
        lock (networkSignalLock)
        {
            var previous = networkChanged;
            networkChanged = NewNetworkSignal();
            previous.TrySetResult();
        }
        if (healthMonitor.ScheduleEvaluation() is { } token)
            _ = EvaluateNetworkAfterChangeAsync(token);
    }

    private async Task EvaluateNetworkAfterChangeAsync(CancellationToken cancellationToken)
    {
        try
        {
            // ConnectivityManager callbacks are already the authoritative event source.
            // Keep only a short settling window for capability handover instead of the
            // previous three-second polling-style delay.
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            if (!HasAvailablePhysicalNetwork() && !AndroidVpnRuntimeState.ServiceOwnsRecovery(context)) BeginRecovery();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private bool HasAvailablePhysicalNetwork()
    {
        return networkCallback?.HasAvailableNetwork == true;
    }

    private async Task<bool> HasAvailablePhysicalNetworkAsync(CancellationToken cancellationToken)
    {
        if (HasAvailablePhysicalNetwork()) return true;
        Task signal;
        lock (networkSignalLock) signal = networkChanged.Task;
        try { await signal.WaitAsync(TimeSpan.FromMilliseconds(350), cancellationToken); }
        catch (TimeoutException) { }
        // onAvailable is followed by onCapabilitiesChanged; allow that ordered callback
        // to update the set before judging a manual connection attempt.
        if (!HasAvailablePhysicalNetwork()) await Task.Delay(50, cancellationToken);
        return HasAvailablePhysicalNetwork();
    }

    private void BeginRecovery(int requestedProcessId = 0, long boundNetwork = 0)
    {
        lock (connectionLock)
        {
            var profile = activeProfile;
            if (profile is null || recoveryCancellation is not null || pendingConnection is not null || disposed || Volatile.Read(ref explicitDisconnects) != 0) return;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            recoveryCancellation = cancellation;
            recoveryTask = RecoverAndClearAsync(profile, requestedProcessId, boundNetwork, cancellation);
        }
    }

    private async Task RecoverAndClearAsync(ImportedProfile profile, int requestedProcessId, long boundNetwork, CancellationTokenSource cancellation)
    {
        try { await RecoverAsync(profile, requestedProcessId, boundNetwork, cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) { SetConnectionFailure(profile, error, cancellation.Token); }
        finally
        {
            lock (connectionLock)
            {
                if (ReferenceEquals(recoveryCancellation, cancellation)) recoveryCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private async Task RecoverAsync(ImportedProfile profile, int requestedProcessId, long boundNetwork, CancellationToken cancellationToken)
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!RecoveryRequestIsCurrent(requestedProcessId, boundNetwork)) return;
            using var operation = BeginConnection(cancellationToken);
            try
            {
                StopHealthMonitor();
                if (boundNetwork != 0)
                    SetStatus(new(VpnConnectionState.Reconnecting, ProbePolicy.NetworkChangedMessage));
                try { await StopCoreAsync(CancellationToken.None); } catch { AndroidVpnRuntimeState.TerminateVpnProcess(context); }
                await ConnectWithRetriesAsync(profile, operation.Token, recovering: true);
            }
            finally { EndConnection(operation); }
        }
        finally { lifecycle.Release(); }
    }

    private async Task WaitForAvailablePhysicalNetworkAsync(CancellationToken cancellationToken)
    {
        while (!HasAvailablePhysicalNetwork())
        {
            SetStatus(new(VpnConnectionState.Reconnecting, "Нет подключения к интернету. Ожидаем восстановление сети…"));
            Task signal;
            lock (networkSignalLock) signal = networkChanged.Task;
            if (HasAvailablePhysicalNetwork()) return;
            await signal.WaitAsync(cancellationToken);
        }
    }

    private static TaskCompletionSource NewNetworkSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void CancelRecovery()
    {
        lock (connectionLock)
        {
            recoveryCancellation?.Cancel();
            recoveryCancellation = null;
        }
    }

    private void OnExternalStopReceived()
    {
        // OS permission revocation or a legacy notification stop bypassed the
        // controller. Cancel its whole operation, not just the native attempt.
        lock (connectionLock) pendingConnection?.Cancel();
        CancelRecovery();
        StopHealthMonitor();
        activeProfile = null;
    }

    private void OnServiceStatusReceived(object? sender, VpnStatus value)
    {
        if (pendingConnection is not null || status.State is VpnConnectionState.Connecting or VpnConnectionState.Disconnecting) return;
        if (!AndroidVpnStatePolicy.ShouldAcceptServiceReport(value.State, AndroidVpnRuntimeState.ReadStatus(context).State)) return;
        if (value.State == VpnConnectionState.Connected)
        {
            if (status.State == VpnConnectionState.Connected) return;
            activeProfile = AndroidVpnRuntimeState.ReadActiveProfile(context) ?? activeProfile;
            SetStatus(value);
            StartHealthMonitor();
            return;
        }
        if (value.State == VpnConnectionState.Error && activeProfile is not null && !AndroidVpnRuntimeState.ServiceOwnsRecovery(context))
        {
            BeginRecovery();
            return;
        }
        if (value.State == VpnConnectionState.Disconnected)
        {
            CancelRecovery();
            StopHealthMonitor();
            activeProfile = null;
            // Notification STOP and permission revocation do not pass through StopCore.
            // STOPPED has reached this process; release the old Go runtime here as well.
            AndroidVpnRuntimeState.TerminateVpnProcess(context);
        }
        SetStatus(value);
    }

    private void SetStatus(VpnStatus value)
    {
        AndroidAppDiagnostics.Record(AppDiagnosticEventKind.VpnStateChanged, value.State.ToString());
        try { journey.Status(value); } catch { }
        if (value.Probe is { Milliseconds: null, Diagnostics: { } diagnostics } && diagnostics.ErrorType != "None")
            AppDiagnosticEvents.Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.WorkerExited, diagnostics.ErrorType,
                Stage: diagnostics.Stage, DurationMilliseconds: (long)diagnostics.DurationMilliseconds));
        status = value;
        StatusChanged?.Invoke(this, value);
    }

    private sealed class PhysicalNetworkCallback(Action changed, NetworkJourneyJournal journey) : ConnectivityManager.NetworkCallback
    {
        private readonly object gate = new();
        private readonly HashSet<long> availableNetworks = [];

        public bool HasAvailableNetwork
        {
            get { lock (gate) return availableNetworks.Count > 0; }
        }
        public long? SingleAvailableNetworkHandle
        {
            get { lock (gate) return availableNetworks.Count == 1 ? availableNetworks.Single() : null; }
        }

        public override void OnAvailable(global::Android.Net.Network network)
        {
            // On Android 8+ the ordered capabilities callback follows immediately and
            // is the authoritative source for network availability.
            changed();
        }

        public override void OnLost(global::Android.Net.Network network)
        {
            lock (gate) availableNetworks.Remove(network.NetworkHandle);
            try { journey.Lost(network.NetworkHandle); } catch { }
            changed();
        }

        public override void OnCapabilitiesChanged(global::Android.Net.Network network, global::Android.Net.NetworkCapabilities capabilities)
        {
            AndroidNetworkJourney.Observe(journey, network, capabilities);
            var available = PhysicalNetworkSelection.CanUse(
                capabilities.HasCapability(NetCapability.NotVpn),
                capabilities.HasCapability(NetCapability.Internet),
                capabilities.HasCapability(NetCapability.CaptivePortal));
            lock (gate)
            {
                if (available) availableNetworks.Add(network.NetworkHandle);
                else availableNetworks.Remove(network.NetworkHandle);
            }
            changed();
        }
    }

    private sealed class RuntimeNetworkCallback(Action changed, Action<bool> observeVpn) : ConnectivityManager.NetworkCallback
    {
        private readonly object gate = new();
        private readonly HashSet<long> vpnNetworks = [];
        public override void OnAvailable(global::Android.Net.Network network)
        {
            lock (gate) { vpnNetworks.Add(network.NetworkHandle); observeVpn(vpnNetworks.Count > 0); }
            changed();
        }
        public override void OnLost(global::Android.Net.Network network)
        {
            lock (gate) { vpnNetworks.Remove(network.NetworkHandle); observeVpn(vpnNetworks.Count > 0); }
            changed();
        }
        public override void OnCapabilitiesChanged(global::Android.Net.Network network, global::Android.Net.NetworkCapabilities capabilities) => changed();
    }
}
