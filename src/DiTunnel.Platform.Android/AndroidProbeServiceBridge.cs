using Android.Content;
using Android.OS;
using DiTunnel.Core;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;
using System.Text.Json;

namespace DiTunnel.Platform.Android;

internal static class AndroidProbeServiceBridge
{
    internal const int Probe = 1, Result = 2, Ready = 3, Shutdown = 4;
    internal const string Payload = "payload";
    private sealed record Worker(Type ServiceType, string ProcessSuffix);
    private static readonly BoundedProbeWorkers<Worker> Workers = new([
        new(typeof(DiTunnelProbeService), ":probe"), new(typeof(DiTunnelProbeWorker2Service), ":probe2"),
        new(typeof(DiTunnelProbeWorker3Service), ":probe3"), new(typeof(DiTunnelProbeWorker4Service), ":probe4"),
        new(typeof(DiTunnelProbeWorker5Service), ":probe5")]);

    internal static Task<ServerProbeResult> ProbeAsync(Context context, ImportedProfile profile, CancellationToken cancellationToken)
        => Workers.RunAsync(async (worker, token) =>
        {
            try { return await ProbeCoreAsync(context, profile, worker, token); }
            catch (AndroidProbeException error) when (error.ErrorType == "ServiceStopped" && !token.IsCancellationRequested)
            {
                // Retry a transient IPC/process failure once, after its worker has exited.
                return await ProbeCoreAsync(context, profile, worker, token);
            }
        }, cancellationToken);

    private static async Task<ServerProbeResult> ProbeCoreAsync(Context context, ImportedProfile profile, Worker worker, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Android may still dispatch a callback after UnbindService. Let the
        // Java/.NET bridge own callback peers, as for the AWG bridge.
        var handler = new ReplyHandler();
        using var replies = new Messenger(handler);
        var connection = new Connection(handler.Completion);
        using var intent = new Intent(context, worker.ServiceType);
        if (!context.BindService(intent, connection, Bind.AutoCreate)) throw Unavailable();
        var sent = false;
        var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            var binder = await connection.Binder.Task.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            using var target = new Messenger(binder);
            using var message = Message.Obtain(null, Probe) ?? throw Unavailable();
            using var data = new Bundle();
            data.PutString(Payload, JsonSerializer.Serialize(profile, DiTunnelJsonContext.Default.ImportedProfile));
            message.Data = data;
            message.ReplyTo = replies;
            try { target.Send(message); }
            catch (RemoteException) { throw ServiceStopped(); }
            sent = true;
            return await handler.Completion.Task.WaitAsync(AndroidProbePolicy.XrayReplyBudget, cancellationToken);
        }
        catch (AndroidProbeException error) when (error.ErrorType == "ServiceStopped")
        {
            var pid = handler.ProcessId.Task.IsCompletedSuccessfully ? handler.ProcessId.Task.Result : 0;
            var reason = ReadExitReason(context, pid, context.PackageName + worker.ProcessSuffix, startedAt);
            if (reason is "LowMemory" or "MemoryLimiter") AndroidAppDiagnostics.MemoryWarning(80);
            AppDiagnosticEvents.Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.WorkerExited,
                reason is "LowMemory" or "MemoryLimiter" ? "LowMemory" : "ServiceStopped", Stage: "Служба проверки"));
            var failure = AndroidProbePolicy.ServiceFailure(error, 0);
            throw new AndroidProbeException("Служба проверки", "ServiceStopped")
                { Diagnostics = failure.Diagnostics! with { ServiceExitReason = reason } };
        }
        finally
        {
            // Ask the bound worker to exit before unbinding, then await Binder death.
            // Unbind + /proc polling alone can let the next check bind a dying process.
            if (connection.Binder.Task.IsCompletedSuccessfully)
            {
                try
                {
                    using var target = new Messenger(connection.Binder.Task.Result);
                    using var shutdown = Message.Obtain(null, Shutdown);
                    if (shutdown is not null) target.Send(shutdown);
                    await connection.Exited.Task.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch { }
            }
            // A stopped Xray leaves process-wide Go callbacks/caches behind. A new
            // check must use a fresh :probe runtime, just as a new VPN session does.
            if (sent)
            {
                try
                {
                    var pid = await handler.ProcessId.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    var expectedName = context.PackageName + worker.ProcessSuffix;
                    bool IsProbeProcess()
                    {
                        if (pid <= 0 || pid == global::Android.OS.Process.MyPid()) return false;
                        try { return File.ReadAllText($"/proc/{pid}/cmdline").Split('\0')[0] == expectedName; }
                        catch { return false; }
                    }
                    if (IsProbeProcess()) global::Android.OS.Process.KillProcess(pid);
                    for (var attempt = 0; attempt < 20 && IsProbeProcess(); attempt++) await Task.Delay(25);
                }
                catch { /* OnDestroy also terminates this isolated helper. */ }
            }
            try
            {
                if (connection.Binder.Task.IsCompletedSuccessfully)
                    _ = connection.Binder.Task.Result.UnlinkToDeath(connection, 0);
            }
            catch { }
            connection.Close();
            handler.Close();
            try { context.UnbindService(connection); }
            catch (ArgumentException) { }
            handler.RemoveCallbacksAndMessages(null);
        }
    }

    private static AndroidProbeException Unavailable() => new("Служба проверки", "Runtime");
    private static AndroidProbeException ServiceStopped() => new("Служба проверки", "ServiceStopped");

    private static string? ReadExitReason(Context context, int pid, string processName, long startedAt)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30) || pid <= 0) return null;
        try
        {
            var manager = context.GetSystemService(Context.ActivityService) as global::Android.App.ActivityManager;
            using var info = manager?.GetHistoricalProcessExitReasons(context.PackageName, pid, 1)?.FirstOrDefault();
            return info is not null && info.ProcessName == processName && info.Timestamp >= startedAt
                ? AndroidProbeConcurrency.ExitReason(Convert.ToInt32(info.Reason)) : "Unknown";
        }
        catch { return "Unknown"; }
    }

    private sealed class Connection(TaskCompletionSource<ServerProbeResult> result) : Java.Lang.Object, IServiceConnection, IBinderDeathRecipient
    {
        private volatile bool closed;
        internal void Close() => closed = true;
        public TaskCompletionSource<IBinder> Binder { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnServiceConnected(ComponentName? name, IBinder? service)
        {
            if (closed) return;
            if (service is null) OnNullBinding(name);
            else
            {
                try { service.LinkToDeath(this, 0); Binder.TrySetResult(service); }
                catch (RemoteException) { LostService(); }
            }
        }

        public void OnServiceDisconnected(ComponentName? name) => LostService();
        public void OnBindingDied(ComponentName? name) => LostService();
        public void OnNullBinding(ComponentName? name) { if (!closed) Binder.TrySetException(Unavailable()); }
        public void BinderDied() => LostService();

        private void LostService()
        {
            if (closed) return;
            Exited.TrySetResult();
            if (!Binder.TrySetException(ServiceStopped()))
                _ = AndroidProbeConcurrency.FailAfterPendingReplyAsync(result, ServiceStopped(), Task.Delay(150));
        }
    }

    private sealed class ReplyHandler() : Handler(Looper.MainLooper!)
    {
        private volatile bool closed;
        internal void Close() => closed = true;
        public TaskCompletionSource<ServerProbeResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> ProcessId { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void HandleMessage(Message message)
        {
            if (closed) return;
            if (message.What == Ready) { ProcessId.TrySetResult(message.Arg1); return; }
            if (message.What != Result) return;
            try
            {
                var payload = message.Data?.GetString(Payload);
                var result = payload is null ? null : JsonSerializer.Deserialize(payload, DiTunnelJsonContext.Default.ServerProbeResult);
                if (result is null) throw Unavailable();
                Completion.TrySetResult(result);
            }
            catch (Exception error) { Completion.TrySetException(error); }
        }
    }
}
