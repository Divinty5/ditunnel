using Android.Content;
using Android.Net;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;
using DiTunnel.Infrastructure.Xray;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace DiTunnel.Platform.Android;

internal static class AndroidXrayProbeRunner
{
    private static readonly SemaphoreSlim RuntimeGate = new(1, 1);
    // Xray's controller registry is process-wide. Register once and retain the
    // object because Go DNS may keep an in-flight callback even after ResetDNS.
    private static readonly BoundSocketController DnsController = new();
    private static bool controllerRegistered;
    private static readonly LibXrayInvocation Runtime = new(global::LibXray.LibXray.Invoke);

    public static async Task<ServerProbeResult> MeasureAsync(Context context, ImportedProfile profile, CancellationToken cancellationToken)
    {
        await RuntimeGate.WaitAsync(cancellationToken);
        try { return await MeasureProfileAsync(context, profile, cancellationToken); }
        finally { RuntimeGate.Release(); }
    }

    private static async Task<ServerProbeResult> MeasureProfileAsync(Context context, ImportedProfile profile, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var stage = "Профиль";
        ConnectivityManager? manager = null;
        var configuringDns = false;
        var startingXray = false;
        SocketBinding? binding = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var configuration = XrayProfileConverter.Convert(profile);
            stage = "Служба проверки";
            manager = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
            var network = manager is null ? null : FindPhysicalNetwork(manager);
            if (manager is null) throw new AndroidProbeException(stage, "Runtime");
            if (network is null) return ProbePolicy.NetworkUnavailable("HTTPS", watch.Elapsed.TotalMilliseconds, "Android");

            stage = "DNS сервера";
            var address = (await AndroidPhysicalNetwork.ResolveAsync(network, configuration.ServerHost, cancellationToken))[0].ToString();
            cancellationToken.ThrowIfCancellationRequested();

            stage = "Служба проверки";
            if (!controllerRegistered)
            {
                global::LibXray.LibXray.RegisterDialerController(DnsController);
                controllerRegistered = true;
            }
            // A probe never establishes TUN. If this app already owns VPN permission,
            // protect its test sockets as well, so they cannot re-enter an active VPN.
            var service = context as VpnService;
            using var permission = service is null ? null : VpnService.Prepare(service);
            binding = new(network.NetworkHandle, permission is null ? service : null);
            DnsController.Binding = binding;

            stage = "Xray";
            budget.CancelAfter(AndroidProbePolicy.XrayProfileBudget);
            var item = new AndroidProbeOutbound(configuration, address, ReserveLoopbackPort());
            // Bind outbound and resolver sockets exactly as in the VPN service.
            // The loopback SOCKS listener and HTTP client keep their local routing.
            configuringDns = true;
            global::LibXray.LibXray.SetDNS(DnsController, "1.1.1.1:53");
            startingXray = true;
            if (!Runtime.Run(AndroidProbeBatchConfiguration.Build([item])))
                throw new AndroidProbeException(stage, "Runtime");

            await SocksTcpProbe.WaitForListenerAsync(item.Port, item.Credentials, () => true, budget.Token);
            stage = "HTTPS";
            using var handler = new SocketsHttpHandler
            {
                Proxy = item.Credentials.CreateProxy(item.Port), UseProxy = true, AllowAutoRedirect = false
            };
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var result = await AndroidProbePolicy.CheckHttpClientAsync(http, budget.Token);
            result = result with { Diagnostics = result.Diagnostics! with { DurationMilliseconds = watch.Elapsed.TotalMilliseconds } };
            result = ProbePolicy.WithSocketDiagnostics(result, binding.Tracker.Snapshot());
            if (result.Milliseconds is null && IsOffline(manager))
                return ProbePolicy.NetworkUnavailable("HTTPS", watch.Elapsed.TotalMilliseconds, "Android");
            return AndroidProbePolicy.ActiveTunnelResult(result);
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsOffline(manager))
                return ProbePolicy.NetworkUnavailable("HTTPS", watch.Elapsed.TotalMilliseconds, "Android");
            var failure = AndroidProbePolicy.Failure(budget.IsCancellationRequested ? new TimeoutException() : error,
                stage, "HTTPS", watch.Elapsed.TotalMilliseconds);
            if (binding is not null) failure = ProbePolicy.WithSocketDiagnostics(failure, binding.Tracker.Snapshot());
            return stage is "Служба проверки" or "Xray" || failure.Diagnostics?.ErrorType is "Internal" or "Runtime"
                ? failure with { IsDeferred = true } : failure;
        }
        finally
        {
            if (startingXray)
                try { _ = Runtime.Stop(); } catch { }
            if (configuringDns)
                try { global::LibXray.LibXray.ResetDNS(); } catch { }
            DnsController.Binding = null;
        }
    }

    private static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static bool IsOffline(ConnectivityManager? manager)
    {
        try { return manager is not null && FindPhysicalNetwork(manager) is null; }
        catch (Java.Lang.Exception) { return false; }
    }

    public static Network? FindPhysicalNetwork(ConnectivityManager manager, long currentNetworkHandle = 0)
    {
#pragma warning disable CA1422
        var active = manager.ActiveNetwork;
        return PhysicalNetworkSelection.Select(manager.GetAllNetworks().Select(candidate =>
        {
            var capabilities = manager.GetNetworkCapabilities(candidate);
            return new PhysicalNetworkCandidate<Network>(candidate,
                capabilities?.HasCapability(NetCapability.NotVpn) == true,
                capabilities?.HasCapability(NetCapability.Internet) == true,
                capabilities?.HasCapability(NetCapability.Validated) == true,
                candidate.Equals(active),
                capabilities?.HasTransport(TransportType.Wifi) == true,
                candidate.NetworkHandle == currentNetworkHandle,
                capabilities?.HasCapability(NetCapability.CaptivePortal) == true);
        }));
#pragma warning restore CA1422
    }

    private sealed class BoundSocketController : Java.Lang.Object, global::LibXray.IDialerController
    {
        internal volatile SocketBinding? Binding;
        public bool ProtectFd(long fileDescriptor)
        {
            var binding = Binding;
            return binding?.Tracker.ProtectFd(fileDescriptor) == true;
        }
    }

    private sealed record SocketBinding(long NetworkHandle, VpnService? Service)
    {
        internal AndroidSocketBindingTracker Tracker { get; } = new(Service is null ? null : Service.Protect,
            descriptor => AndroidPhysicalNetwork.BindSocket(NetworkHandle, descriptor));
    }
}
