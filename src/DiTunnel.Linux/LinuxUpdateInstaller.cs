using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using DiTunnel.App;

namespace DiTunnel.Linux;

internal sealed class LinuxUpdateInstaller : IUpdateInstaller
{
    private const long MaximumBytes = 512L * 1024 * 1024;
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(10) };

    public async Task<string> DownloadAsync(AppRelease release, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var name = $"Di-Tunnel-{release.VersionLabel}-linux-amd64.deb";
        static bool ValidUrl(string? url, string name) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == "https" && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith("/Divinty5/ditunnel/releases/download/", StringComparison.OrdinalIgnoreCase)
            && Uri.UnescapeDataString(uri.AbsolutePath.Split('/')[^1]) == name;
        if (!ValidUrl(release.InstallerUrl, name) || !ValidUrl(release.ChecksumUrl, name + ".sha256")) throw new InvalidDataException();
        var checksum = await Client.GetStringAsync(release.ChecksumUrl, cancellationToken);
        var hash = ParseChecksum(checksum, name);
        var directory = Path.Combine(AppPaths.StateDirectory, "updates", release.VersionLabel);
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Combine(directory, name);
        if (File.Exists(path) && new FileInfo(path).Length is > 0 and <= MaximumBytes &&
            await MatchesChecksumAsync(path, hash, cancellationToken))
        {
            progress?.Report(100);
            return path;
        }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".download";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        try
        {
            using var response = await Client.GetAsync(release.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            if (length > MaximumBytes) throw new InvalidDataException();
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var target = new FileStream(temporary, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Options = FileOptions.Asynchronous, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            {
                var buffer = new byte[81920];
                long total = 0;
                int lastProgress = -1;
                int count;
                while ((count = await source.ReadAsync(buffer, token)) != 0)
                {
                    total += count;
                    if (total > MaximumBytes) throw new InvalidDataException();
                    await target.WriteAsync(buffer.AsMemory(0, count), token);
                    if (length > 0)
                    {
                        var percent = (int)Math.Min(99, total * 100 / length.Value);
                        if (percent != lastProgress) { lastProgress = percent; progress?.Report(percent); }
                    }
                }
            }
            if (!await MatchesChecksumAsync(temporary, hash, token))
                throw new InvalidDataException("Контрольная сумма пакета не совпала.");
            File.Move(temporary, path, overwrite: true);
            progress?.Report(100);
            return path;
        }
        finally { File.Delete(temporary); }
    }

    private static async Task<bool> MatchesChecksumAsync(string path, string hash, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token)).Equals(hash, StringComparison.OrdinalIgnoreCase);
    }

    internal static string ParseChecksum(string text, string name)
    {
        if (text.Length > 4096) throw new InvalidDataException();
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != 1) throw new InvalidDataException();
        var parts = lines[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit) || parts[1].TrimStart('*') != name) throw new InvalidDataException();
        return parts[0];
    }

    public async Task LaunchAsync(string installerPath)
    {
        const string prefix = "Di-Tunnel-";
        const string suffix = "-linux-amd64.deb";
        var name = Path.GetFileName(installerPath);
        if (!Path.IsPathFullyQualified(installerPath) || !File.Exists(installerPath) ||
            name.Length <= prefix.Length + suffix.Length ||
            !name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal) ||
            !ReleaseVersion.TryParse(name[prefix.Length..^suffix.Length], out var expected) ||
            expected.Label != name[prefix.Length..^suffix.Length])
            throw new ArgumentException("Некорректное имя пакета Linux.", nameof(installerPath));
        // Confirm the package's actual Debian version before invoking apt. The label is
        // retained in the revision, but its chronological number is not part of the UI.
        using var inspect = Process.Start(new ProcessStartInfo("/usr/bin/dpkg-deb")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--field", installerPath, "Version" }
        }) ?? throw new IOException();
        var packageVersionTask = inspect.StandardOutput.ReadToEndAsync();
        await Task.WhenAll(packageVersionTask, inspect.StandardError.BaseStream.CopyToAsync(Stream.Null), inspect.WaitForExitAsync()).ConfigureAwait(false);
        var packageVersion = (await packageVersionTask.ConfigureAwait(false)).Trim();
        if (inspect.ExitCode != 0 || !MatchesPackageVersion(packageVersion, expected))
            throw new UpdateInstallException("Некорректная версия пакета Linux.");
        // Keep the UI alive until apt finishes. Starting pkexec does not mean dpkg installed the package.
        using var process = Process.Start(new ProcessStartInfo("/usr/bin/pkexec")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--disable-internal-agent", "/usr/bin/apt-get", "-o", "Dpkg::Use-Pty=0",
                "-o", "DPkg::Lock::Timeout=120", "-o", "APT::Get::allow-Downgrades=false", "install", "--yes", "--no-remove", "--", installerPath }
        }) ?? throw new IOException();
        await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null), process.WaitForExitAsync()).ConfigureAwait(false);
        if (process.ExitCode == 126) throw new UpdateInstallException("Установка обновления отменена.");
        if (process.ExitCode == 127) throw new UpdateInstallException("Linux не подтвердил права для установки. Проверьте системный запрос пароля.");
        if (process.ExitCode != 0) throw new UpdateInstallException($"Установка пакета Linux завершилась ошибкой apt (код {process.ExitCode}).");
        using var query = Process.Start(new ProcessStartInfo("/usr/bin/dpkg-query")
        {
            UseShellExecute = false, RedirectStandardOutput = true,
            ArgumentList = { "-W", "-f=${db:Status-Status} ${Version}", "ditunnel:amd64" }
        }) ?? throw new IOException();
        var installed = await query.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await query.WaitForExitAsync().ConfigureAwait(false);
        if (query.ExitCode != 0 || !MatchesInstalledVersion(installed, expected, packageVersion))
            throw new UpdateInstallException("Linux не подтвердил установку новой версии Di-Tunnel.");
        try
        {
            using var restart = Process.Start(new ProcessStartInfo("/usr/bin/di-tunnel")
                { UseShellExecute = false, ArgumentList = { "--after-update" } }) ?? throw new IOException();
        }
        catch { throw new UpdateInstallException("Пакет установлен. Закройте Di-Tunnel и запустите новую версию."); }
    }

    internal static bool MatchesPackageVersion(string version, ReleaseVersion expected)
    {
        if (version == expected.Label || (expected.Prerelease is not null && version == expected.Label + "-1")) return true;
        var baseLabel = expected.Label.Split('-', 2)[0];
        var suffix = expected.Prerelease is null ? "" : "+" + expected.Prerelease.Replace('-', '+');
        return Regex.IsMatch(version, $@"\A1:{Regex.Escape(baseLabel)}-[1-9][0-9]*{Regex.Escape(suffix)}\z");
    }

    internal static bool MatchesInstalledVersion(string installed, ReleaseVersion expected, string? packageVersion = null)
    {
        const string prefix = "installed ";
        if (!installed.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var version = installed[prefix.Length..];
        return MatchesPackageVersion(version, expected) && (packageVersion is null || version == packageVersion);
    }
}
