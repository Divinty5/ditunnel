using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Android.Net;

namespace DiTunnel.Platform.Android;

// DNS and transport sockets must use the same physical network. In particular,
// Protect() alone does not select the network used by an unconnected QUIC socket.
internal static class AndroidPhysicalNetwork
{
    // Resolve the import before concurrent native callbacks. fd=-1 cannot name a socket;
    // network=0 therefore cannot change any existing socket's network association.
    internal static void PrepareSocketBinding() => _ = android_setsocknetwork(0, -1);

    internal static async Task<IPAddress[]> ResolveAsync(Network network, string host, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal)) return [literal];
        var addresses = await Task.Run(() => network.GetAllByName(host), token)
            .WaitAsync(AndroidProbePolicy.XrayDnsBudget, token).ConfigureAwait(false);
        var result = (addresses ?? []).Select(address => IPAddress.TryParse(address.HostAddress, out var ip) ? ip : null)
            .OfType<IPAddress>().Distinct().OrderBy(ip => ip.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).ToArray();
        if (result.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
        return result;
    }

    internal static bool BindSocket(long networkHandle, long fileDescriptor) =>
        networkHandle != 0 && fileDescriptor is >= 0 and <= int.MaxValue &&
        android_setsocknetwork(unchecked((ulong)networkHandle), (int)fileDescriptor) == 0;

    [DllImport("libandroid.so", ExactSpelling = true, SetLastError = true)]
    private static extern int android_setsocknetwork(ulong network, int fd);
}
