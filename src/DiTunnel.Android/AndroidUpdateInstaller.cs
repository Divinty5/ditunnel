using Android.Content;
using AndroidX.Core.Content;
using DiTunnel.App;

namespace DiTunnel.Android;

internal sealed class AndroidUpdateInstaller(Context context) : IUpdateInstaller
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(10), MaxResponseContentBufferSize = 4096 };

    public Task<string> DownloadAsync(AppRelease release, IProgress<int>? progress = null, CancellationToken cancellationToken = default) =>
        AndroidApkDownload.DownloadAsync(Client, Path.Combine(context.CacheDir!.AbsolutePath, "updates"),
            release, progress, cancellationToken);

    public Task LaunchAsync(string installerPath)
    {
        var uri = FileProvider.GetUriForFile(context, context.PackageName + ".updates", new Java.IO.File(installerPath));
        var intent = new Intent(Intent.ActionView).SetDataAndType(uri, "application/vnd.android.package-archive")
            .AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission);
        context.StartActivity(intent);
        return Task.CompletedTask;
    }
}
