using System.Security.Cryptography;
using DiTunnel.App;

namespace DiTunnel.Android;

internal static class AndroidApkDownload
{
    private const long MaximumBytes = 512L * 1024 * 1024;

    internal static async Task<string> DownloadAsync(HttpClient client, string directory, AppRelease release,
        IProgress<int>? progress, CancellationToken cancellationToken, TimeSpan? timeout = null, ReleaseTarget? target = null)
    {
        if (release.InstallerUrl is null || release.ChecksumUrl is null)
            throw new InvalidOperationException("В релизе отсутствуют APK или его SHA-256.");
        // ResponseHeadersRead ends HttpClient's timeout at the headers. Bound
        // reading the body and verifying the file as part of the same operation.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var fileName = ReleaseChecker.PackageName(release.VersionLabel, target ?? AppPlatform.Android.UpdateTarget);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        var checksum = await client.GetStringAsync(release.ChecksumUrl, token).ConfigureAwait(false);
        var expected = ParseChecksum(checksum, fileName);
        if (File.Exists(path) && new FileInfo(path).Length is > 0 and <= MaximumBytes &&
            await HasExpectedHashAsync(path, expected, token).ConfigureAwait(false))
        {
            progress?.Report(100);
            return path;
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".download";
        try
        {
            using var response = await client.GetAsync(release.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            if (length is <= 0 or > MaximumBytes) throw new InvalidDataException();
            await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int lastProgress = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    received += read;
                    if (received > MaximumBytes) throw new InvalidDataException();
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    if (length > 0)
                    {
                        var percent = (int)Math.Min(99, received * 100 / length.Value);
                        if (percent != lastProgress) { lastProgress = percent; progress?.Report(percent); }
                    }
                }
                if (received == 0 || length.HasValue && received != length.Value) throw new InvalidDataException();
            }
            if (!await HasExpectedHashAsync(temporary, expected, token).ConfigureAwait(false))
                throw new UpdateInstallException("Контрольная сумма загруженного APK не совпала.");
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
            progress?.Report(100);
            return path;
        }
        finally { File.Delete(temporary); }
    }

    private static async Task<bool> HasExpectedHashAsync(string path, string expected, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken))
            .Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string ParseChecksum(string text, string fileName)
    {
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit)
                && (parts.Length == 1 || parts[^1].TrimStart('*').Equals(fileName, StringComparison.OrdinalIgnoreCase))) return parts[0];
        }
        throw new InvalidDataException();
    }
}
