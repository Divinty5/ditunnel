using Android.Content;
using Android.Net;
using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

internal static class AndroidNetworkJourney
{
    internal static string? PathFor(Context context, bool service)
    {
        try
        {
            var root = context.NoBackupFilesDir?.AbsolutePath;
            return root is null ? null : System.IO.Path.Combine(root, service ? "network-journey-vpn.log" : "network-journey-ui.log");
        }
        catch { return null; }
    }

    internal static JourneyNetworkState Snapshot(NetworkCapabilities caps) => new(
        caps.HasTransport(TransportType.Cellular) ? RecoveryNetworkTransport.Mobile :
        caps.HasTransport(TransportType.Wifi) ? RecoveryNetworkTransport.Wifi :
        caps.HasTransport(TransportType.Ethernet) ? RecoveryNetworkTransport.Ethernet : RecoveryNetworkTransport.Other,
        caps.HasCapability(NetCapability.Validated), !caps.HasCapability(NetCapability.NotMetered),
        caps.HasCapability(NetCapability.CaptivePortal), caps.HasCapability(NetCapability.Internet));

    internal static void Observe(NetworkJourneyJournal? journal, Network network, NetworkCapabilities caps)
    {
        try
        {
            if (caps.HasCapability(NetCapability.NotVpn)) journal?.Observe(network.NetworkHandle, Snapshot(caps));
        }
        catch { }
    }

    internal static void Bind(NetworkJourneyJournal? journal, Context context, Network network)
    {
        try
        {
            if (context.GetSystemService(Context.ConnectivityService) is ConnectivityManager manager)
            {
                using var caps = manager.GetNetworkCapabilities(network);
                if (caps is not null) journal?.Bound(network.NetworkHandle, Snapshot(caps));
            }
        }
        catch { }
    }
}
