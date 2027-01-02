using Android.Content;
using System.Text.Json;

namespace DiTunnel.Platform.Android;

// The system starts Always-on without an Activity or an Intent containing credentials.
// Keep the last complete request in Keystore-encrypted, non-backup storage.
internal sealed class AndroidVpnResumeStore(Context context)
{
    private string PathFor => Path.Combine(context.NoBackupFilesDir?.AbsolutePath
        ?? throw new InvalidOperationException("Хранилище состояния Android VPN недоступно."), "vpn-resume.dat");

    public void Save(AndroidVpnServiceBridge.ServiceRequest request)
    {
        var temporary = PathFor + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, AndroidProfileStore.Encrypt(JsonSerializer.SerializeToUtf8Bytes(request, AndroidJsonContext.Default.ServiceRequest)));
            File.Move(temporary, PathFor, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public AndroidVpnServiceBridge.ServiceRequest? Load()
    {
        if (!File.Exists(PathFor)) return null;
        var request = JsonSerializer.Deserialize(AndroidProfileStore.Decrypt(File.ReadAllBytes(PathFor)), AndroidJsonContext.Default.ServiceRequest);
        // Deleting a profile must also prevent unattended reuse of its old credentials.
        if (request is null || !new AndroidProfileStore(context).Load().Any(profile =>
            profile.SourceId == request.Profile.SourceId && profile.Content == request.Profile.Content)) return null;
        // The encrypted request owns the previously selected profile, not the
        // current network policy. Atomically re-read the on-disk settings written
        // by the UI; a disconnected settings edit may be newer than this snapshot.
        var current = AndroidVpnResumePolicyProvider.ReadCurrent?.Invoke()
            ?? throw new InvalidOperationException("Android VPN settings provider is unavailable.");
        return request with
        {
            Mode = current.Split.Mode, Domains = current.Split.Domains.ToArray(),
            Processes = current.Split.Processes.ToArray(), BlockAds = current.BlockAds,
            StrictAdBlocking = current.BlockAds, Ipv4Only = current.Ipv4Only,
            ContextAdApplications = current.ContextAdApplications.ToArray()
        };
    }
}
