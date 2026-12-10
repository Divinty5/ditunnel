using System.Net;
using System.Text.Json;

namespace DiTunnel.App;

public sealed record AppRelease(Version Version, string PageUrl, string? InstallerUrl, string? ChecksumUrl, string? Prerelease = null)
{
    internal ReleaseVersion ParsedVersion => new(Version, Prerelease);
    public string VersionLabel => ParsedVersion.Label;
}
public sealed record ReleaseCheckResult(string Message, AppRelease? Release = null);

public static class ReleaseChecker
{
    private const string ReleasesApi = "https://api.github.com/repos/Divinty5/ditunnel/releases";
    private const string LatestReleasePage = "https://github.com/Divinty5/ditunnel/releases/latest";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(12) };

    public static Task<ReleaseCheckResult> CheckAsync(CancellationToken cancellationToken = default) =>
        CheckAsync(onlyStable: true, cancellationToken);

    public static async Task<ReleaseCheckResult> CheckAsync(bool onlyStable, CancellationToken cancellationToken = default)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var appVersion = UserSettings.Version;
            if (!ReleaseVersion.TryParse(appVersion.Split('+', 2)[0], out var currentVersion))
                return new("Не удалось определить версию релиза.");
            AppRelease? latest = null;
            // A platform's latest installer can be on a later page when only the other platform ships.
            // Search the published releases instead of GitHub's one global latest marker.
            for (var page = 1; ; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{ReleasesApi}?per_page=100&page={page}");
                request.Headers.UserAgent.ParseAdd("DiTunnel/" + appVersion);
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (response.StatusCode == HttpStatusCode.NotFound) return new("Опубликованных релизов пока нет.");
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
                var result = ParseReleases(json.RootElement, currentVersion, App.Platform.ReleaseTarget, onlyStable);
                if (result.Release is { } candidate && (latest is null || candidate.ParsedVersion.CompareTo(latest.ParsedVersion) > 0)) latest = candidate;
                if (json.RootElement.GetArrayLength() < 100) break;
            }
            return latest is null ? new("Установлена актуальная версия.") : Available(latest);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return new("Не удалось проверить обновления. Попробуйте позже."); }
    }

    public static ReleaseCheckResult Parse(JsonElement release, Version currentVersion, bool android = false)
        => Parse(release, currentVersion, android ? ReleaseTarget.AndroidArm64 : ReleaseTarget.WindowsX64);

    public static ReleaseCheckResult Parse(JsonElement release, Version currentVersion, ReleaseTarget target) =>
        Parse(release, new ReleaseVersion(currentVersion), target, onlyStable: true);

    internal static ReleaseCheckResult Parse(JsonElement release, ReleaseVersion currentVersion, ReleaseTarget target, bool onlyStable)
    {
        if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True
            || onlyStable && release.TryGetProperty("prerelease", out var prerelease) && prerelease.ValueKind == JsonValueKind.True)
            return new("Установлена актуальная версия.");
        var tag = release.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() ?? "" : "";
        if (!ReleaseVersion.TryParse(tag.TrimStart('v', 'V'), out var remote)) return new("Не удалось определить версию релиза.");
        if ((onlyStable && remote.Prerelease is not null) || remote.CompareTo(currentVersion) <= 0)
            return new("Установлена актуальная версия.");

        var pageUrl = release.TryGetProperty("html_url", out var pageElement) ? pageElement.GetString() : null;
        pageUrl = Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri) && pageUri.Scheme == Uri.UriSchemeHttps
            && pageUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            ? pageUri.AbsoluteUri : LatestReleasePage;
        string? installerUrl = null;
        string? checksumUrl = null;
        var displayVersion = remote.Label;
        var installerName = target switch
        {
            ReleaseTarget.WindowsX64 => $"Di-Tunnel-{displayVersion}-Setup-x64.exe",
            ReleaseTarget.AndroidArm64 => $"Di-Tunnel-{displayVersion}-arm64.apk",
            ReleaseTarget.LinuxX64 => $"Di-Tunnel-{displayVersion}-linux-amd64.deb",
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var urlElement) ? urlElement.GetString() : null;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                    || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(name, installerName, StringComparison.OrdinalIgnoreCase)) installerUrl = uri.AbsoluteUri;
                if (string.Equals(name, installerName + ".sha256", StringComparison.OrdinalIgnoreCase)) checksumUrl = uri.AbsoluteUri;
            }
        }
        // Missing platform assets must never trigger an update dialog (including partially uploaded releases).
        return installerUrl is null || checksumUrl is null
            ? new("Установлена актуальная версия.")
            : Available(new(remote.Number, pageUrl, installerUrl, checksumUrl, remote.Prerelease));
    }

    public static ReleaseCheckResult ParseReleases(JsonElement releases, Version currentVersion, bool android = false)
        => ParseReleases(releases, currentVersion, android ? ReleaseTarget.AndroidArm64 : ReleaseTarget.WindowsX64);

    public static ReleaseCheckResult ParseReleases(JsonElement releases, Version currentVersion, ReleaseTarget target) =>
        ParseReleases(releases, new ReleaseVersion(currentVersion), target, onlyStable: true);

    internal static ReleaseCheckResult ParseReleases(JsonElement releases, ReleaseVersion currentVersion, ReleaseTarget target, bool onlyStable)
    {
        if (releases.ValueKind != JsonValueKind.Array) throw new FormatException("Ожидался список релизов.");
        AppRelease? latest = null;
        foreach (var release in releases.EnumerateArray())
            if (Parse(release, currentVersion, target, onlyStable).Release is { } candidate
                && (latest is null || candidate.ParsedVersion.CompareTo(latest.ParsedVersion) > 0)) latest = candidate;
        return latest is null ? new("Установлена актуальная версия.") : Available(latest);
    }

    private static ReleaseCheckResult Available(AppRelease release) =>
        new($"Доступна новая версия: {release.VersionLabel}", release);

    public static string FormatVersion(Version version) => version.Build >= 0 ? version.ToString(3) : version.ToString();
}

public sealed record ReleaseVersion(Version Number, string? Prerelease = null) : IComparable<ReleaseVersion>
{
    public string Label => ReleaseChecker.FormatVersion(Number) + (Prerelease is null ? "" : "-" + Prerelease);

    public static bool TryParse(string label, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ReleaseVersion? version)
    {
        version = null;
        var parts = label.Split('-', 2);
        if (!Version.TryParse(parts[0], out var number)) return false;
        var prerelease = parts.Length == 2 ? parts[1] : null;
        if (prerelease is not null && !prerelease.Split('.').All(part =>
            part.Length > 0 && part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-'))) return false;
        version = new(number, prerelease);
        return true;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        var comparison = Number.CompareTo(other.Number);
        if (comparison != 0 || Prerelease == other.Prerelease) return comparison;
        // An opted-in build can follow its matching stable release (e.g. 0.7.5-wi-fi.1 after 0.7.5).
        if (Prerelease is null) return -1;
        if (other.Prerelease is null) return 1;
        var left = Prerelease.Split('.');
        var right = other.Prerelease.Split('.');
        for (var index = 0; index < Math.Min(left.Length, right.Length); index++)
        {
            comparison = CompareIdentifier(left[index], right[index]);
            if (comparison != 0) return comparison;
        }
        return left.Length.CompareTo(right.Length);
    }

    private static int CompareIdentifier(string left, string right)
    {
        var leftNumeric = left.All(char.IsAsciiDigit);
        var rightNumeric = right.All(char.IsAsciiDigit);
        if (leftNumeric != rightNumeric) return leftNumeric ? -1 : 1;
        if (leftNumeric)
        {
            left = left.TrimStart('0');
            right = right.TrimStart('0');
            var length = left.Length.CompareTo(right.Length);
            if (length != 0) return length;
        }
        return string.CompareOrdinal(left, right);
    }
}

public interface IUpdateInstaller
{
    Task<string> DownloadAsync(AppRelease release, IProgress<int>? progress = null, CancellationToken cancellationToken = default);
    Task LaunchAsync(string installerPath);
}
