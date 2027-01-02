using System.Net;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

// The callback is owned by the isolated VPN process and lives as long as Xray.
// Resolve package names into UIDs only for this session; unknown or shared UIDs
// never receive the additional block. No app names or connection data are logged.
internal sealed class AndroidContextAdFilter(ConnectivityManager connectivity, PackageManager packages,
    IReadOnlyDictionary<int, string> selected) : Java.Lang.Object, global::LibXray.IProcessFinder
{
    private static readonly AndroidCallbackLease<AndroidContextAdFilter> Registration = new();

    internal static int[] TryRegister(Context context, IReadOnlyList<string> selectedPackages,
        out AndroidContextAdFilter? owner)
    {
        owner = null;
        if (!OperatingSystem.IsAndroidVersionAtLeast(30) || selectedPackages.Count == 0)
            return [];
        if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager connectivity ||
            context.PackageManager is not { } packages) return [];
        var selected = new Dictionary<int, string>();
        foreach (var package in selectedPackages.Distinct(StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(package) || package == context.PackageName) continue;
            try
            {
                using var info = packages.GetPackageInfo(package, PackageInfoFlags.MetaData);
                using var app = info?.ApplicationInfo;
                if (app is null || !app.Enabled || app.Uid % 100000 < 10000) continue;
                // A shared UID cannot distinguish two packages, even if one of them
                // is outside Android's package visibility scope.
#pragma warning disable CS0618, CA1422
                if (!string.IsNullOrEmpty(info!.SharedUserId)) continue;
#pragma warning restore CS0618, CA1422
                if (OwnsUid(packages, app.Uid, package)) selected.TryAdd(app.Uid, package);
            }
            catch (Exception) { /* Uninstalled, hidden, or unavailable package. */ }
        }
        if (selected.Count == 0) return [];
        owner = new AndroidContextAdFilter(connectivity, packages, selected);
        try
        {
            return Registration.TryOpen(owner, filter => global::LibXray.LibXray.RegisterProcessFinder(
                filter, (long)global::Android.OS.Build.VERSION.SdkInt), Cleanup)
                ? selected.Keys.Order().ToArray() : [];
        }
        catch
        {
            // A stale or poisoned registration prevents starting another native
            // session. The new object was never handed to the native runtime.
            owner.Dispose();
            owner = null;
            throw;
        }
    }

    private static bool OwnsUid(PackageManager packages, int uid, string package)
    {
        var owners = packages.GetPackagesForUid(uid);
        return owners is { Length: 1 } && string.Equals(owners[0], package, StringComparison.Ordinal);
    }

    internal static bool TryUnregister(AndroidContextAdFilter? owner) => Registration.Close(owner, Cleanup);

    private static bool Cleanup(AndroidContextAdFilter owner)
    {
        global::LibXray.LibXray.RegisterProcessFinder(null, 0);
        owner.Dispose();
        return true;
    }

    public long FindProcessByConnection(string? network, string? srcIp, long srcPort, string? destIp, long destPort)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30)) return -1;
        try
        {
            var protocol = network switch { "tcp" => 6, "udp" => 17, _ => -1 };
            if (protocol < 0 || srcPort is < 1 or > 65535 || destPort is < 1 or > 65535 ||
                !IPAddress.TryParse(srcIp, out var srcAddress) || !IPAddress.TryParse(destIp, out var dstAddress)) return -1;
            using var src = Java.Net.InetAddress.GetByAddress(srcAddress.GetAddressBytes())!;
            using var dst = Java.Net.InetAddress.GetByAddress(dstAddress.GetAddressBytes())!;
            using var sourceEndpoint = new Java.Net.InetSocketAddress(src, (int)srcPort);
            using var destinationEndpoint = new Java.Net.InetSocketAddress(dst, (int)destPort);
            var uid = connectivity.GetConnectionOwnerUid(protocol, sourceEndpoint, destinationEndpoint);
            // Revalidate ownership before returning a matching UID, so uninstall or
            // UID reuse during an existing session cannot block another app.
            return selected.TryGetValue(uid, out var package) && OwnsUid(packages, uid, package) ? uid : -1;
        }
        catch (Exception) { return -1; }
    }
}
