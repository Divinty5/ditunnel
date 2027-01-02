using Android.Content;
using DiTunnel.Core;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;
using System.Text.Json;

namespace DiTunnel.Platform.Android;

internal static class AndroidVpnServiceBridge
{
    private const string ActionStarted = "com.divintyinteractive.ditunnel.status.STARTED";
    private const string ActionStartFailed = "com.divintyinteractive.ditunnel.status.START_FAILED";
    private const string ActionStopped = "com.divintyinteractive.ditunnel.status.STOPPED";
    private const string ActionRecovering = "com.divintyinteractive.ditunnel.status.RECOVERING";
    internal const string ActionQuerySockets = "com.divintyinteractive.ditunnel.status.QUERY_SOCKETS";
    private const string ActionSocketSnapshot = "com.divintyinteractive.ditunnel.status.SOCKET_SNAPSHOT";
    internal const string ExtraSocketRequest = "socket_request";
    private const string ExtraRequest = "request";
    private const string ExtraMessage = "message";
    private const string ExtraProbe = "probe";
    private static readonly object Sync = new();
    private static TaskCompletionSource<VpnStatus>? startCompletion;
    internal const string ExtraStopRequest = "stop_request";
    private const string ExtraXrayStopped = "xray_stopped";
    private const string ExtraStoppedPid = "stopped_pid";
    private static AndroidStopRequest? pendingStop;
    private static StatusReceiver? receiver;
    private static readonly Dictionary<string, TaskCompletionSource<(int Pid, ProbeSocketDiagnostics Snapshot)>> socketRequests = [];
    public static event EventHandler<VpnStatus>? StatusReceived;
    internal static event Action? ExternalStopReceived;

    public static bool Register(Context context)
    {
        lock (Sync)
        {
            if (receiver is not null) return true;
            receiver = new StatusReceiver();
            var filter = new IntentFilter();
            filter.AddAction(ActionStarted);
            filter.AddAction(ActionStartFailed);
            filter.AddAction(ActionStopped);
            filter.AddAction(ActionRecovering);
            filter.AddAction(ActionSocketSnapshot);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                context.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
            else
#pragma warning disable CA1422
                context.RegisterReceiver(receiver, filter);
#pragma warning restore CA1422
            return true;
        }
    }

    public static Intent CreateStartIntent(Context context, ImportedProfile profile, SplitTunnelPolicy policy, bool blockAds, bool ipv4Only = true, IReadOnlyList<string>? contextAdApplications = null)
    {
        var request = new ServiceRequest(profile, policy.Mode, policy.Domains.ToArray(), policy.Processes.ToArray(), blockAds, blockAds, ipv4Only, contextAdApplications?.ToArray());
        return new Intent(context, typeof(DiTunnelVpnService)).SetAction(DiTunnelVpnService.ActionStart)
            .PutExtra(ExtraRequest, JsonSerializer.Serialize(request, AndroidJsonContext.Default.ServiceRequest));
    }

    public static (ImportedProfile Profile, SplitTunnelPolicy SplitTunnelPolicy, bool BlockAds)? ReadRequest(Intent intent)
    {
        var json = intent.GetStringExtra(ExtraRequest);
        if (string.IsNullOrWhiteSpace(json)) return null;
        var request = JsonSerializer.Deserialize(json, AndroidJsonContext.Default.ServiceRequest);
        return request is null ? null : (request.Profile, new(request.Mode, request.Domains, request.Processes), request.BlockAds);
    }

    internal static Intent CreateStartIntent(Context context, ServiceRequest request) =>
        new Intent(context, typeof(DiTunnelVpnService)).SetAction(DiTunnelVpnService.ActionStart)
            .PutExtra(ExtraRequest, JsonSerializer.Serialize(request, AndroidJsonContext.Default.ServiceRequest));

    internal static ServiceRequest? RequestFromIntent(Intent intent)
    {
        var json = intent.GetStringExtra(ExtraRequest);
        return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize(json, AndroidJsonContext.Default.ServiceRequest);
    }

    public static Task<VpnStatus> ExpectStart() { lock (Sync) return (startCompletion = NewCompletion()).Task; }
    internal static async Task<bool?> RequestStopAsync(Context context, CancellationToken token)
    {
        var request = new AndroidStopRequest();
        lock (Sync) pendingStop = request;
        try
        {
            using var intent = new Intent(context, typeof(DiTunnelVpnService)).SetAction(DiTunnelVpnService.ActionStop)
                .PutExtra(ExtraStopRequest, request.Id);
            context.StartService(intent);
            return await request.Reply.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally { lock (Sync) if (pendingStop == request) pendingStop = null; }
    }
    internal static async Task<ProbeSocketDiagnostics?> ReadSocketDiagnosticsAsync(Context context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!AndroidVpnRuntimeState.IsVpnProcessAlive(context)) return null;
        var pid = AndroidVpnRuntimeState.ProcessId(context);
        var request = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<(int, ProbeSocketDiagnostics)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Sync) socketRequests.Add(request, completion);
        try
        {
            using var intent = new Intent(ActionQuerySockets).SetPackage(context.PackageName).PutExtra(ExtraSocketRequest, request);
            context.SendBroadcast(intent); // Query an existing session; never start a service to read statistics.
            var response = await completion.Task.WaitAsync(TimeSpan.FromSeconds(1), token);
            return response.Item1 == pid && AndroidVpnRuntimeState.ProcessId(context) == pid ? response.Item2 : null;
        }
        catch (TimeoutException) { return null; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { token.ThrowIfCancellationRequested(); return null; }
        finally { lock (Sync) socketRequests.Remove(request); }
    }

    internal static void PublishSocketDiagnostics(Context context, string request, ProbeSocketDiagnostics snapshot)
    {
        using var intent = new Intent(ActionSocketSnapshot).SetPackage(context.PackageName)
            .PutExtra(ExtraSocketRequest, request).PutExtra("pid", global::Android.OS.Process.MyPid())
            .PutExtra("protect_attempts", snapshot.ProtectionAttempts).PutExtra("protect_failures", snapshot.ProtectionFailures)
            .PutExtra("bind_attempts", snapshot.BindingAttempts).PutExtra("bind_failures", snapshot.BindingFailures);
        context.SendBroadcast(intent);
    }
    public static void PublishStarted(Context context, ProbeHandshakeDiagnostics? handshake = null) => Publish(context, ActionStarted,
        "Туннель Android VPN запущен; работоспособность ещё не подтверждена.", handshake is null ? null
            : ProbePolicy.WithAwgHandshake(ProbePolicy.ActiveTunnelDeferred("Android"), handshake));
    public static void PublishStartFailed(Context context, string message, ServerProbeResult? failure = null, Action? delivered = null)
        => Publish(context, ActionStartFailed, message, failure, delivered);
    public static void PublishStopped(Context context, Action delivered, string? request, bool? xrayStopped) =>
        Publish(context, ActionStopped, "VPN отключён.", delivered: delivered, stopRequest: request, xrayStopped: xrayStopped);
    public static void PublishRecovering(Context context) => Publish(context, ActionRecovering, "Восстанавливаем VPN…");

    private static TaskCompletionSource<VpnStatus> NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Publish(Context context, string action, string message, ServerProbeResult? failure = null,
        Action? delivered = null, string? stopRequest = null, bool? xrayStopped = null)
    {
        using var intent = new Intent(action).SetPackage(context.PackageName).PutExtra(ExtraMessage, message);
        if (stopRequest is not null) intent.PutExtra(ExtraStopRequest, stopRequest);
        if (action == ActionStopped) intent.PutExtra(ExtraStoppedPid, global::Android.OS.Process.MyPid());
        if (xrayStopped is { } stopped) intent.PutExtra(ExtraXrayStopped, stopped);
        if (failure is not null) intent.PutExtra(ExtraProbe, JsonSerializer.Serialize(failure, DiTunnelJsonContext.Default.ServerProbeResult));
        // A sender may exit only after all receivers processed the reply. A fixed
        // delay after SendBroadcast can lose the real startup error on a busy phone.
        if (delivered is null) context.SendBroadcast(intent);
        else context.SendOrderedBroadcast(intent, null, new DeliveryReceiver(delivered), null, global::Android.App.Result.Ok, null, null);
        context.SendBroadcast(new Intent(action).SetClassName(context.PackageName!, "com.divintyinteractive.ditunnel.VpnStatusReceiver"));
    }

    private sealed class DeliveryReceiver(Action delivered) : BroadcastReceiver
    {
        private Action? completion = delivered;
        public override void OnReceive(Context? context, Intent? intent) => Interlocked.Exchange(ref completion, null)?.Invoke();
    }

    private static ServerProbeResult? ReadProbe(Intent intent)
    {
        if (intent.GetStringExtra(ExtraProbe) is not { } json) return null;
        try { return JsonSerializer.Deserialize(json, DiTunnelJsonContext.Default.ServerProbeResult); }
        catch (JsonException) { return null; }
    }

    private sealed class StatusReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action is not { } action) return;
            if (action == ActionSocketSnapshot)
            {
                if (intent.GetStringExtra(ExtraSocketRequest) is not { } request) return;
                lock (Sync)
                    if (socketRequests.TryGetValue(request, out var waiting))
                        waiting.TrySetResult((intent.GetIntExtra("pid", 0), new(intent.GetIntExtra("protect_attempts", 0),
                            intent.GetIntExtra("protect_failures", 0), intent.GetIntExtra("bind_attempts", 0), intent.GetIntExtra("bind_failures", 0))));
                return;
            }
            var message = intent.GetStringExtra(ExtraMessage);
            var failure = action is ActionStartFailed or ActionStarted ? ReadProbe(intent) : null;
            TaskCompletionSource<VpnStatus>? completion;
            VpnStatus status;
            var externalStop = false;
            lock (Sync)
            {
                if (action == ActionRecovering)
                {
                    completion = null;
                    status = new(VpnConnectionState.Reconnecting, message);
                }
                else if (action == ActionStopped)
                {
                    var id = intent.GetStringExtra(ExtraStopRequest);
                    if (id is not null && pendingStop?.Confirm(id, intent.HasExtra(ExtraXrayStopped)
                            ? intent.GetBooleanExtra(ExtraXrayStopped, false) : null) != true) return;
                    if (id is null)
                    {
                        if (context is null || !AndroidControlActions.IsCurrentExternalStop(id,
                                intent.GetIntExtra(ExtraStoppedPid, 0), AndroidVpnRuntimeState.ProcessId(context))) return;
                        externalStop = true;
                        // Do not leave an old native START completion that could
                        // be satisfied by a subsequent session.
                        completion = startCompletion;
                        startCompletion = null;
                    }
                    else completion = null;
                    status = new(VpnConnectionState.Disconnected, message);
                }
                else
                {
                    completion = startCompletion; startCompletion = null;
                    status = action == ActionStarted
                        ? new(VpnConnectionState.Connected, message, DateTimeOffset.UtcNow, Probe: failure)
                        // A result belongs to the waiting start request. An unsolicited report has no matching profile.
                        : completion is not null ? new(VpnConnectionState.Error, message, Probe: failure)
                        : new(VpnConnectionState.Error, failure?.Diagnostics is { } diagnostics
                            ? $"{message}\n{diagnostics.ToDisplayString()}" : message);
                }
            }
            if (externalStop) ExternalStopReceived?.Invoke();
            completion?.TrySetResult(status);
            StatusReceived?.Invoke(null, status);
        }
    }

    // StrictAdBlocking is retained for previously persisted VPN resume requests.
    internal sealed record ServiceRequest(ImportedProfile Profile, SplitTunnelMode Mode, string[] Domains, string[] Processes, bool BlockAds, bool StrictAdBlocking, bool Ipv4Only = true, string[]? ContextAdApplications = null);
}
