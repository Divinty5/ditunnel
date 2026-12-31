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
            return await CheckPublishedAsync(Client, appVersion, currentVersion, App.Platform.UpdateTarget, onlyStable, deadline.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return new("Не удалось проверить обновления. Попробуйте позже."); }
    }

    internal static async Task<ReleaseCheckResult> CheckPublishedAsync(HttpClient client, string appVersion,
        ReleaseVersion currentVersion, ReleaseTarget target, bool onlyStable, CancellationToken token)
    {
        var entries = new List<PublishedRelease>();
        // Current tag metadata can be on a later page. Collect metadata even for
        // releases without this platform's assets before selecting a candidate.
        for (var page = 1; ; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{ReleasesApi}?per_page=100&page={page}");
            request.Headers.UserAgent.ParseAdd("DiTunnel/" + appVersion);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.NotFound && page == 1) return new("Опубликованных релизов пока нет.");
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            ReadPage(json.RootElement, target, entries);
            if (json.RootElement.GetArrayLength() < 100) break;
        }
        return SelectUpdate(entries, currentVersion, onlyStable);
    }

    private sealed record PublishedRelease(ReleaseVersion Version, DateTimeOffset? PublishedAt, bool Prerelease, AppRelease? Package);

    public static ReleaseCheckResult Parse(JsonElement release, Version currentVersion, bool android = false)
        => Parse(release, currentVersion, android ? ReleaseTarget.AndroidArm64 : ReleaseTarget.WindowsX64);

    public static ReleaseCheckResult Parse(JsonElement release, Version currentVersion, ReleaseTarget target) =>
        Parse(release, new ReleaseVersion(currentVersion), target, onlyStable: true);

    internal static ReleaseCheckResult Parse(JsonElement release, ReleaseVersion currentVersion, ReleaseTarget target, bool onlyStable)
    {
        var entry = ReadPublished(release, target);
        return entry is null ? new("Установлена актуальная версия.") : SelectUpdate([entry], currentVersion, onlyStable);
    }

    private static PublishedRelease? ReadPublished(JsonElement release, ReleaseTarget target)
    {
        if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
        var tag = release.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() ?? "" : "";
        if (!ReleaseVersion.TryParse(tag.TrimStart('v', 'V'), out var remote)) return null;
        var prerelease = remote.Prerelease is not null ||
            release.TryGetProperty("prerelease", out var flag) && flag.ValueKind == JsonValueKind.True;
        DateTimeOffset? publishedAt = release.TryGetProperty("published_at", out var published) &&
            published.ValueKind == JsonValueKind.String && published.TryGetDateTimeOffset(out var timestamp) ? timestamp : null;

        var pageUrl = release.TryGetProperty("html_url", out var pageElement) ? pageElement.GetString() : null;
        pageUrl = Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri) && pageUri.Scheme == Uri.UriSchemeHttps
            && pageUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            ? pageUri.AbsoluteUri : LatestReleasePage;
        string? installerUrl = null;
        string? checksumUrl = null;
        var displayVersion = remote.Label;
        var installerName = PackageName(displayVersion, target);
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
        return new(remote, publishedAt, prerelease, installerUrl is null || checksumUrl is null
            ? null : new(remote.Number, pageUrl, installerUrl, checksumUrl, remote.Prerelease));
    }

    public static ReleaseCheckResult ParseReleases(JsonElement releases, Version currentVersion, bool android = false)
        => ParseReleases(releases, currentVersion, android ? ReleaseTarget.AndroidArm64 : ReleaseTarget.WindowsX64);

    public static ReleaseCheckResult ParseReleases(JsonElement releases, Version currentVersion, ReleaseTarget target) =>
        ParseReleases(releases, new ReleaseVersion(currentVersion), target, onlyStable: true);

    internal static ReleaseCheckResult ParseReleases(JsonElement releases, ReleaseVersion currentVersion, ReleaseTarget target, bool onlyStable)
    {
        var entries = new List<PublishedRelease>();
        ReadPage(releases, target, entries);
        return SelectUpdate(entries, currentVersion, onlyStable);
    }

    private static void ReadPage(JsonElement releases, ReleaseTarget target, List<PublishedRelease> entries)
    {
        if (releases.ValueKind != JsonValueKind.Array) throw new FormatException("Ожидался список релизов.");
        foreach (var release in releases.EnumerateArray())
            if (ReadPublished(release, target) is { } entry) entries.Add(entry);
    }

    private static ReleaseCheckResult SelectUpdate(List<PublishedRelease> entries, ReleaseVersion currentVersion, bool onlyStable)
    {
        var current = entries.FirstOrDefault(e => e.Version.Label == currentVersion.Label);
        var candidates = entries.Where(e => e.Package is not null && (!onlyStable || !e.Prerelease) &&
            IsNewer(e, currentVersion, current?.PublishedAt)).ToList();
        if (candidates.Count == 0) return new("Установлена актуальная версия.");
        var highestBase = candidates.Max(e => e.Version.Number)!;
        candidates.RemoveAll(e => e.Version.Number != highestBase);
        // Same-series numeric order remains authoritative. Across names, use
        // published_at only; an undated release cannot supersede a dated one.
        var maximal = candidates.Where(e => !candidates.Any(other => !ReferenceEquals(e, other) &&
            IsNewer(other, e.Version, e.PublishedAt))).ToList();
        var latest = maximal.OrderByDescending(e => e.PublishedAt.HasValue).ThenByDescending(e => e.PublishedAt).FirstOrDefault();
        if (latest is null) return new("Установлена актуальная версия.");
        // If neither chronology nor same-series ordering establishes a unique
        // latest build, do not choose a name lexicographically or by API order.
        if (maximal.Any(e => e.Version.Label != latest.Version.Label))
            return new("Не удалось определить порядок предварительных релизов.");
        return Available(latest.Package!);
    }

    private static bool IsNewer(PublishedRelease candidate, ReleaseVersion current, DateTimeOffset? currentPublished)
    {
        var remote = candidate.Version;
        var comparison = remote.Number.CompareTo(current.Number);
        if (comparison != 0) return comparison > 0;
        if (remote.Label == current.Label) return false;
        if (remote.Prerelease is null)
            return current.Prerelease is not null && candidate.PublishedAt is { } stablePublished &&
                currentPublished is { } prePublished && stablePublished > prePublished;
        if (current.Prerelease is null)
            return candidate.PublishedAt is { } published && currentPublished is { } baseline ? published > baseline : candidate.PublishedAt is null && currentPublished is null;
        // Preserve numeric suffix order for an unchanged prerelease series, even
        // for older API records with no timestamps. Never infer cross-name order.
        var left = remote.Prerelease.Split('.');
        var right = current.Prerelease.Split('.');
        if (left.Length == right.Length && left.Length > 1 &&
            left[..^1].SequenceEqual(right[..^1], StringComparer.Ordinal) &&
            left[^1].All(char.IsAsciiDigit) && right[^1].All(char.IsAsciiDigit))
            return remote.CompareTo(current) > 0 && !(candidate.PublishedAt is { } date && currentPublished is { } old && date <= old);
        return candidate.PublishedAt is { } next && currentPublished is { } previous && next > previous;
    }

    private static ReleaseCheckResult Available(AppRelease release) =>
        new($"Доступна новая версия: {release.VersionLabel}", release);

    public static string PackageName(string version, ReleaseTarget target) => target switch
    {
        ReleaseTarget.WindowsX64 => $"Di-Tunnel-{version}-Setup-x64.exe",
        ReleaseTarget.WindowsX86 => $"Di-Tunnel-{version}-Setup-x86.exe",
        ReleaseTarget.AndroidArm64 => $"Di-Tunnel-{version}-arm64.apk",
        ReleaseTarget.AndroidArm32 => $"Di-Tunnel-{version}-arm32.apk",
        ReleaseTarget.LinuxX64 => $"Di-Tunnel-{version}-linux-amd64.deb",
        _ => throw new ArgumentOutOfRangeException(nameof(target))
    };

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
