using System.Net;
using System.Net.Sockets;
using Android.Content;
using Android.Net;
using DiTunnel.Core.Profiles;

namespace DiTunnel.Platform.Android;

public static class AndroidSubscriptionNetwork
{
    public static HttpClient CreateClient(Context context) => CreateClient(context, direct: true);
    public static HttpClient CreateRoutedClient(Context context) => CreateClient(context, direct: false);

    private static HttpClient CreateClient(Context context, bool direct) => DirectSubscriptionHttp.Create(async (endpoint, token) =>
    {
        if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager)
            throw new SocketException((int)SocketError.NetworkUnreachable);
        // Normal imports follow Android's current network, including an active VPN.
        // Only the explicit direct-refresh setting bypasses it.
        var network = direct ? AndroidXrayProbeRunner.FindPhysicalNetwork(manager) : manager.ActiveNetwork;
        if (network is null)
            throw new SocketException((int)SocketError.NetworkUnreachable);
        var addresses = await AndroidPhysicalNetwork.ResolveAsync(network, endpoint.Host, token);
        return await DirectSubscriptionHttp.ConnectAsync(addresses, endpoint.Port, socket =>
        {
            if (!AndroidPhysicalNetwork.BindSocket(network.NetworkHandle, socket.Handle.ToInt64()))
                throw new SocketException((int)SocketError.NetworkUnreachable);
        }, token, connectTimeout: TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    });

}
