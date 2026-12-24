using Android.Content;
using Android.OS;
using DiTunnel.Infrastructure.Xray;
using DiTunnel.Core.Connection;
using System.Security.Cryptography;

namespace DiTunnel.Platform.Android;

// Bound Messenger IPC keeps credentials inside our UID. No broadcasts carry secrets.
// :vpn loads libXray only; :awg loads the AWG Go runtime only.
internal sealed class AndroidAwgBridgeClient : IDisposable, IAsyncDisposable
{
    internal const int StartMessage = 1, ProgressMessage = 2, ReadyMessage = 3, ErrorMessage = 4, ShutdownMessage = 5;
    private readonly Context context;
    private readonly AmneziaWgProfileConfiguration configuration;
    private readonly string endpoint;
    private readonly long networkHandle;
    private readonly string username = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly Action<VpnStartupStage> progress;
    private readonly bool probe;
    private readonly TaskCompletionSource<int> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Connection connection;
    private readonly ReplyHandler handler;
    private readonly Messenger replies;
    private bool bound;
    private volatile bool disposed;
    public event Action? Disconnected;
    public XrayProfileConfiguration? Proxy { get; private set; }
    public double HandshakeMilliseconds { get; private set; }
    private ProbeAwgTransportDiagnostics? transportDiagnostics;
    public ProbeHandshakeDiagnostics? Handshake => started.Task.IsCompletedSuccessfully ? new(true, HandshakeMilliseconds, transportDiagnostics) : null;

    public AndroidAwgBridgeClient(Context context, AmneziaWgProfileConfiguration configuration, string endpoint, long networkHandle,
        Action<VpnStartupStage> progress, bool probe = false)
    {
        this.context = context;
        this.configuration = configuration;
        this.endpoint = endpoint;
        this.networkHandle = networkHandle;
        this.progress = progress;
        this.probe = probe;
        connection = new Connection(this);
        handler = new ReplyHandler(this);
        replies = new Messenger(handler);
    }
    public async Task<XrayProfileConfiguration> StartAsync(CancellationToken cancellationToken)
    {
        bound = context.BindService(new Intent(context, probe ? typeof(DiTunnelAwgProbeService) : typeof(DiTunnelAwgService)), connection, Bind.AutoCreate);
        if (!bound) throw new InvalidOperationException("Не удалось запустить служебный процесс AmneziaWG.");
        var port = await started.Task.WaitAsync(cancellationToken);
        return Proxy = configuration.CreateProxyConfiguration(port, username, password);
    }
    internal async Task<ServerProbeResult> ProbeHttpsAsync(CancellationToken cancellationToken)
    {
        var port = await started.Task.WaitAsync(cancellationToken);
        using var handler = new SocketsHttpHandler
        {
            Proxy = new System.Net.WebProxy($"socks5://127.0.0.1:{port}") { Credentials = new System.Net.NetworkCredential(username, password) },
            UseProxy = true,
            AllowAutoRedirect = false
        };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        return ProbePolicy.WithAwgHandshake(await AndroidProbePolicy.CheckHttpClientAsync(http, cancellationToken), Handshake);
    }
    private void SendStart(IBinder binder)
    {
        if (disposed) return;
        try
        {
            using var target = new Messenger(binder);
            using var message = Message.Obtain(null, StartMessage) ?? throw new InvalidOperationException("Не удалось создать сообщение запуска AWG.");
            message.ReplyTo = replies;
            var data = new Bundle();
            data.PutString("configuration", configuration.BuildProxyRuntimeConfiguration(endpoint, username, password));
            data.PutString("endpoint", endpoint);
            data.PutLong("network", networkHandle);
            data.PutString("probe", configuration.HandshakeProbeAddress().ToString());
            message.Data = data;
            target.Send(message);
        }
        catch { started.TrySetException(new InvalidOperationException("Не удалось передать настройки служебному процессу AmneziaWG.")); }
    }
    private void LostService()
    {
        if (disposed) return;
        var ready = started.Task.IsCompletedSuccessfully;
        started.TrySetException(new InvalidOperationException("Служебный процесс AmneziaWG завершился."));
        if (ready) Disconnected?.Invoke();
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        FinishDispose();
    }
    private void FinishDispose()
    {
        try { if (connection.Binder is { } binder) _ = binder.UnlinkToDeath(connection, 0); } catch { }
        if (bound) { try { context.UnbindService(connection); } catch (ArgumentException) { } bound = false; }
        DiTunnelAwgService.TerminateOwnProcess(context, probe);
        handler.RemoveCallbacksAndMessages(null);
        replies.Dispose();
        // Android can already have a ServiceConnection/Handler callback queued
        // when UnbindService returns. Keep these callback peers valid until the
        // Java/.NET GC bridge releases them; late callbacks see disposed above.
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (connection.Binder is { } binder)
            {
                using var messenger = new Messenger(binder);
                using var stop = Message.Obtain(null, ShutdownMessage);
                if (stop is not null) messenger.Send(stop);
                try { await connection.Exited.Task.WaitAsync(TimeSpan.FromSeconds(2)); } catch (TimeoutException) { }
            }
        }
        catch (global::Java.Lang.Exception) { }
        catch (ObjectDisposedException) { }
        finally
        {
            FinishDispose();
        }
    }
    private sealed class Connection(AndroidAwgBridgeClient owner) : Java.Lang.Object, IServiceConnection, IBinderDeathRecipient
    {
        internal IBinder? Binder;
        internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnServiceConnected(ComponentName? name, IBinder? service)
        {
            if (owner.disposed) return;
            if (service is null) { owner.LostService(); return; }
            Binder = service;
            try { service.LinkToDeath(this, 0); owner.SendStart(service); }
            catch (RemoteException) { BinderDied(); }
        }
        public void BinderDied() { Exited.TrySetResult(); owner.LostService(); }
        public void OnServiceDisconnected(ComponentName? name) => BinderDied();
        public void OnBindingDied(ComponentName? name) => BinderDied();
        public void OnNullBinding(ComponentName? name) => owner.LostService();
    }
    private sealed class ReplyHandler(AndroidAwgBridgeClient owner) : Handler(Looper.MainLooper!)
    {
        public override void HandleMessage(Message message)
        {
            if (owner.disposed) return;
            var data = message.Data;
            if (data is null)
            {
                owner.started.TrySetException(new InvalidOperationException("Некорректный ответ служебного процесса AmneziaWG."));
                return;
            }
            var transport = data.ContainsKey("udpSent")
                ? new ProbeAwgTransportDiagnostics(data.GetLong("udpSent"), data.GetLong("udpReceived"), data.GetLong("udpSendErrors"), data.GetLong("udpSocketRenewals")) : null;
            if (message.What == ProgressMessage && Enum.TryParse<VpnStartupStage>(data.GetString("stage"), out var stage)) owner.progress(stage);
            else if (message.What == ReadyMessage && data.GetInt("port") is > 0 and <= 65535)
            {
                owner.HandshakeMilliseconds = data.GetDouble("delay");
                owner.transportDiagnostics = transport;
                owner.started.TrySetResult(data.GetInt("port"));
            }
            else if (message.What == ErrorMessage)
            {
                var phase = data.GetString("stage") switch
                {
                    nameof(VpnStartupStage.AwgTransport) => "Транспорт AWG",
                    nameof(VpnStartupStage.AwgHandshake) => "Handshake AWG",
                    _ => "AmneziaWG"
                };
                var kind = data.GetString("errorType") ?? "Runtime";
                var failure = ProbePolicy.Failure(new AndroidProbeException(phase, kind), phase, "Запуск VPN", data.GetDouble("delay"));
                if (phase == "Handshake AWG" || transport is not null) failure = ProbePolicy.WithAwgHandshake(failure, new(false, data.GetDouble("delay"), transport));
                owner.started.TrySetException(new AndroidProbeException(phase, kind) { Diagnostics = failure.Diagnostics });
            }
        }
    }
}
