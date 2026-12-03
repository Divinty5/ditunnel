using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DiTunnel.Core.Profiles;

public sealed record ImportedProfile(string Name, string Kind, string Content, string SourceId = "legacy", string SourceName = "Ранее импортированные", string? SourceUrl = null, SubscriptionUsage? Usage = null)
{
    public string? ProtocolVersion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName => SourceUrl is null ? Name : ProfileParser.RemoveGeneratedHysteriaSuffix(this, SourceName);
    [System.Text.Json.Serialization.JsonIgnore]
    public string ProtocolName
    {
        get
        {
            if (!Kind.Equals(AmneziaWgConfiguration.ProfileKind, StringComparison.OrdinalIgnoreCase)) return Kind;
            try { return $"AmneziaWG {AmneziaVpnLink.NormalizeVersion(ProtocolVersion) ?? AmneziaWgConfiguration.Parse(Content).ProtocolVersion}"; }
            catch (FormatException) { return Kind; }
        }
    }
    public string Summary => Kind == "Xray JSON" ? "Конфигурация Xray" : $"{ProtocolName} · конфигурация сервера";
}

public sealed record VmessProfileConfiguration(string Host, ushort Port, string Id, string Name, IReadOnlyDictionary<string, string> Fields)
{
    public override string ToString() => "VMess configuration (secrets omitted)";
}

public static class ProfileParser
{
    public const int MaximumBytes = 2 * 1024 * 1024;

    internal static string RemoveGeneratedHysteriaSuffix(ImportedProfile profile, string? subscriptionName)
    {
        const string prefix = "HY2-Salamander-";
        if (profile.Kind != "Hysteria 2" || !profile.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(profile.Content, UriKind.Absolute, out var uri) || uri.Scheme is not ("hy2" or "hysteria2"))
            return profile.Name;
        var port = (uri.IsDefaultPort ? 443 : uri.Port).ToString(CultureInfo.InvariantCulture);
        var remainder = profile.Name.AsSpan(prefix.Length);
        // Generated panel titles may include an ISO country token before the port.
        // Preserve that token and require the port to match the actual endpoint.
        var portOffset = prefix.Length + (remainder.Length >= 3 && char.IsAsciiLetter(remainder[0])
            && char.IsAsciiLetter(remainder[1]) && remainder[2] == '-' ? 3 : 0);
        var titleLength = portOffset + port.Length;
        if (!profile.Name.AsSpan(portOffset).StartsWith(port, StringComparison.Ordinal)
            || profile.Name.Length <= titleLength || profile.Name[titleLength] is not ('-' or ' ' or '|' or '｜' or '·'))
            return profile.Name;

        var suffix = profile.Name[titleLength..].TrimStart('-', ' ', '|', '｜', '·').Replace('_', '-');
        var appendedSubscription = suffix.Equals(subscriptionName?.Trim().Replace('_', '-'), StringComparison.OrdinalIgnoreCase);
        var usesSalamander = uri.Query.TrimStart('?').Split('&').Any(field =>
        {
            var pair = field.Split('=', 2);
            return pair.Length == 2 && Uri.UnescapeDataString(pair[0]).Equals("obfs", StringComparison.OrdinalIgnoreCase)
                && Uri.UnescapeDataString(pair[1]).Equals("salamander", StringComparison.OrdinalIgnoreCase);
        });
        return appendedSubscription || usesSalamander ? profile.Name[..titleLength] : profile.Name;
    }

    public static IReadOnlyList<ImportedProfile> Parse(string input) => Parse(input, out _);

    public static IReadOnlyList<ImportedProfile> Parse(string input, out int skippedEntries)
    {
        if (Encoding.UTF8.GetByteCount(input) > MaximumBytes) throw new FormatException("Не удалось импортировать: конфигурация превышает 2 МБ.");
        input = input.Trim().TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(input)) throw new FormatException("Не удалось импортировать: данные отсутствуют.");
        skippedEntries = 0;
        if (AmneziaWgConfiguration.LooksLikeConfiguration(input)) return [ParseAmneziaWg(input)];

        if (input.StartsWith('{')) return ParseJson(input);

        if (!input.Contains("://", StringComparison.Ordinal) && input.Contains('%'))
        {
            try { var decoded = Uri.UnescapeDataString(input); if (decoded.Contains("://", StringComparison.Ordinal)) input = decoded; }
            catch { }
        }
        if (!input.Contains("://", StringComparison.Ordinal))
        {
            try { input = Encoding.UTF8.GetString(Convert.FromBase64String(PadBase64(string.Concat(input.Where(c => !char.IsWhiteSpace(c)))))).TrimStart('\uFEFF'); }
            catch (FormatException) { throw new FormatException("Не удалось импортировать: формат подписки не распознан."); }
        }

        if (Encoding.UTF8.GetByteCount(input) > MaximumBytes) throw new FormatException("Не удалось импортировать: конфигурация превышает 2 МБ.");
        if (AmneziaWgConfiguration.LooksLikeConfiguration(input)) return [ParseAmneziaWg(input)];
        if (input.StartsWith('{')) return ParseJson(input);

        var result = new List<ImportedProfile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        FormatException? awgLinkError = null;
        var remainingDecompressedBytes = MaximumBytes;
        var tokens = SplitServerEntries(input);
        foreach (var token in tokens)
        {
            if (result.Count >= 1000) break;
            if (!LooksLikeServerUri(token)) { skippedEntries++; continue; }
            if (!seen.Add(token)) continue;
            var isAwg = token.StartsWith("vpn://", StringComparison.OrdinalIgnoreCase);
            try
            {
                if (isAwg) result.AddRange(AmneziaVpnLink.Parse(token, ref remainingDecompressedBytes).Take(1000 - result.Count));
                else result.Add(ParseServerUri(token));
            }
            catch (FormatException error)
            {
                if (isAwg) awgLinkError ??= error;
                skippedEntries++;
            }
        }
        if (result.Count == 0) throw awgLinkError ?? new FormatException("Не удалось импортировать: поддерживаемые серверы не найдены.");
        return result;
    }

    internal static ImportedProfile ParseAmneziaWg(string input)
    {
        var configuration = AmneziaWgConfiguration.Parse(input);
        var name = ReadAmneziaWgRemark(input);
        return new(name ?? NormalizeProfileName($"AmneziaWG · {configuration.EndpointHost}"), AmneziaWgConfiguration.ProfileKind, input);
    }

    private static string? ReadAmneziaWgRemark(string input)
    {
        // 3x-ui puts the share remark in a standalone comment immediately before [Peer].
        string? previous = null;
        foreach (var line in input.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var comment = line.IndexOf('#');
            var section = comment < 0 ? line.AsSpan() : line.AsSpan(0, comment);
            if (section.TrimEnd().Equals("[Peer]", StringComparison.OrdinalIgnoreCase))
                return previous is { Length: > 0 } ? previous : null;
            previous = line.StartsWith("# ", StringComparison.Ordinal) ? NormalizeProfileName(line[2..]) : null;
        }
        return null;
    }

    private static IEnumerable<string> SplitServerEntries(string input)
    {
        foreach (var rawLine in input.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawLine.StartsWith('#') || rawLine.StartsWith("//", StringComparison.Ordinal)) continue;
            var starts = System.Text.RegularExpressions.Regex.Matches(rawLine,
                @"(?i)(?<![\p{L}\p{N}+.-])(?:vpn|vless|vmess|trojan|ss|hysteria2|hy2)://");
            if (starts.Count == 0) { yield return rawLine; continue; }
            for (var index = 0; index < starts.Count; index++)
            {
                var start = starts[index].Index;
                var end = index + 1 < starts.Count ? starts[index + 1].Index : rawLine.Length;
                var entry = rawLine[start..end].Trim();
                if (entry.Length > 0) yield return entry;
            }
        }
    }

    private static IReadOnlyList<ImportedProfile> ParseJson(string input)
    {
        try
        {
            using var json = JsonDocument.Parse(input);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("containers", out _))
                return AmneziaVpnLink.ParseJson(Encoding.UTF8.GetBytes(input));
            if (!json.RootElement.TryGetProperty("outbounds", out var outbounds) || outbounds.ValueKind != JsonValueKind.Array || outbounds.GetArrayLength() == 0)
                throw new FormatException("Не удалось импортировать: JSON должен содержать непустой массив outbounds Xray.");
            return [new("Конфигурация Xray", "Xray JSON", input)];
        }
        catch (JsonException) { throw new FormatException("Не удалось импортировать: некорректный JSON."); }
    }

    private static bool LooksLikeServerUri(string value)
    {
        var separator = value.IndexOf("://", StringComparison.Ordinal);
        return separator is > 0 and <= 12 && value[..separator].ToLowerInvariant() is "vpn" or "vless" or "vmess" or "trojan" or "ss" or "hysteria2" or "hy2";
    }

    private static ImportedProfile ParseServerUri(string line)
    {
        // VMess carries Base64 JSON, not a URI authority. Decode it before URI validation.
        var kind = line[..line.IndexOf("://", StringComparison.Ordinal)].ToLowerInvariant();
        string name;
        if (kind == "vmess")
        {
            name = ParseVmessConfiguration(line).Name;
        }
        else
        {
            if (!Uri.TryCreate(line, UriKind.Absolute, out var uri)) throw new FormatException();
            if (string.IsNullOrWhiteSpace(uri.Host) || uri.Port is < 1 or > 65535 || string.IsNullOrEmpty(uri.UserInfo)) throw new FormatException();
            if (kind == "vless" && !Guid.TryParse(uri.UserInfo, out _)) throw new FormatException();
            name = string.IsNullOrEmpty(uri.Fragment) ? kind.ToUpperInvariant() : Uri.UnescapeDataString(uri.Fragment[1..].Replace('+', ' '));
        }
        name = NormalizeProfileName(name);
        return new(string.IsNullOrWhiteSpace(name) ? kind.ToUpperInvariant() : name, kind is "hy2" or "hysteria2" ? "Hysteria 2" : kind.ToUpperInvariant(), line);
    }

    public static VmessProfileConfiguration ParseVmessConfiguration(string input)
    {
        try
        {
            if (!input.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase) || Encoding.UTF8.GetByteCount(input) > MaximumBytes)
                throw new FormatException();
            using var json = JsonDocument.Parse(Convert.FromBase64String(PadBase64(input[8..].Split('#')[0])));
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new FormatException();
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in json.RootElement.EnumerateObject())
            {
                var value = field.Value.ValueKind switch
                {
                    JsonValueKind.String => field.Value.GetString() ?? "",
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => field.Value.ToString(),
                    JsonValueKind.Null => "",
                    _ => throw new FormatException()
                };
                if (!fields.TryAdd(field.Name, value)) throw new FormatException();
            }
            var host = fields.GetValueOrDefault("add", "");
            var id = fields.GetValueOrDefault("id", "");
            if (string.IsNullOrWhiteSpace(host) || (Uri.CheckHostName(host) == UriHostNameType.Unknown && !System.Net.IPAddress.TryParse(host, out _)) ||
                !Guid.TryParse(id, out _) || !ushort.TryParse(fields.GetValueOrDefault("port"), out var port) || port == 0)
                throw new FormatException();
            return new(host, port, id, fields.GetValueOrDefault("ps", "VMess"), fields);
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        { throw new FormatException("Не удалось импортировать: некорректная конфигурация VMess."); }
    }

    private static string NormalizeProfileName(string name)
    {
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        name = System.Text.RegularExpressions.Regex.Replace(name, @"\s*[|｜]\s*(?:(?:📊|📈)\s*)?\d+(?:[.,]\d+)?\s*(?:GB|ГБ)\s*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return new string(name.Take(120).ToArray()).Trim();
    }

    private static string PadBase64(string text) => text.Replace('-', '+').Replace('_', '/').PadRight((text.Length + 3) / 4 * 4, '=');
}

public sealed class ProfileImporter
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly string UserAgent = $"DiTunnel/{typeof(ProfileImporter).Assembly.GetName().Version?.ToString(3) ?? "1.0"} (compatible; v2rayN)";
    private readonly HttpClient client;

    // An injected client must also have automatic redirects disabled so HTTPS is checked on every hop.
    public ProfileImporter(TimeSpan? timeout = null) : this(Client, timeout) { }
    public ProfileImporter(HttpClient client, TimeSpan? timeout = null)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        requestBudget = timeout ?? TimeSpan.FromSeconds(25);
        if (requestBudget <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    private readonly TimeSpan requestBudget;
    public int SkippedEntries { get; private set; }

    public async Task<IReadOnlyList<ImportedProfile>> ImportAsync(string input, CancellationToken cancellationToken = default, string? subscriptionName = null)
    {
        SkippedEntries = 0;
        input = input.Trim();
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            var parsed = ProfileParser.Parse(input, out var skipped);
            SkippedEntries = skipped;
            return parsed;
        }
        if (uri.Scheme != "https") throw new FormatException("Не удалось импортировать: для подписки нужна ссылка HTTPS.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(requestBudget);
        using var response = await GetFollowingRedirectsAsync(uri, deadline.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > ProfileParser.MaximumBytes) throw new FormatException("Не удалось импортировать: подписка превышает 2 МБ.");

        using var buffer = new MemoryStream();
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var block = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(block, deadline.Token)) != 0)
            {
                if (buffer.Length + read > ProfileParser.MaximumBytes) throw new FormatException("Не удалось импортировать: подписка превышает 2 МБ.");
                buffer.Write(block, 0, read);
            }
        }
        catch (IOException error)
        {
            deadline.Token.ThrowIfCancellationRequested();
            throw new HttpRequestException("Не удалось загрузить данные подписки.", error);
        }
        var usage = response.Headers.TryGetValues("Subscription-Userinfo", out var headers) ? SubscriptionUsage.Parse(string.Join(";", headers)) : null;
        var profiles = ProfileParser.Parse(Encoding.UTF8.GetString(buffer.ToArray()), out var skippedEntries);
        SkippedEntries = skippedEntries;
        if (string.IsNullOrWhiteSpace(subscriptionName) && uri.Fragment.Length > 1)
            subscriptionName = Uri.UnescapeDataString(uri.Fragment[1..]);
        var identity = ReadSubscriptionIdentity(response, subscriptionName);
        return profiles.Select(p => p with { Usage = usage, Name = RemoveClientSuffix(p, identity, subscriptionName) }).ToArray();
    }

    private static string? ReadSubscriptionIdentity(HttpResponseMessage response, string? subscriptionName)
    {
        var title = response.Headers.TryGetValues("Profile-Title", out var titles) ? titles.FirstOrDefault() : null;
        if (title?.StartsWith("base64:", StringComparison.OrdinalIgnoreCase) == true)
        {
            try { title = Encoding.UTF8.GetString(Convert.FromBase64String(title[7..])); }
            catch (FormatException) { title = null; }
        }

        return IdentityFromTitle(title) ?? IdentityFromTitle(subscriptionName);

        static string? IdentityFromTitle(string? value)
        {
            const string separator = "-for-";
            var index = value?.IndexOf(separator, StringComparison.OrdinalIgnoreCase) ?? -1;
            if (index <= 0) return null;
            var identity = value![(index + separator.Length)..].Trim();
            return identity.Length is > 0 and <= 120 && !identity.Any(char.IsControl) ? identity : null;
        }
    }

    private static string RemoveClientSuffix(ImportedProfile profile, string? identity, string? subscriptionName)
    {
        var name = ProfileParser.RemoveGeneratedHysteriaSuffix(profile, subscriptionName);
        if (identity is null || profile.Kind is not ("Hysteria 2" or AmneziaWgConfiguration.ProfileKind))
            return name;
        var suffix = "-" + identity;
        var decoration = name.IndexOfAny(['|', '｜']);
        var title = (decoration < 0 ? name.AsSpan() : name.AsSpan(0, decoration)).TrimEnd();
        return title.Length > suffix.Length && title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? string.Concat(title[..^suffix.Length], name.AsSpan(title.Length)) : name;
    }

    private async Task<HttpResponseMessage> GetFollowingRedirectsAsync(Uri initial, CancellationToken cancellationToken)
    {
        var current = initial;
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            // Some providers fail without a User-Agent, or select HTML / client-specific JSON.
            // Identify ourselves and request the URI/Base64 format compatible with v2rayN.
            request.Headers.UserAgent.ParseAdd(UserAgent);
            request.Headers.Accept.ParseAdd("text/plain");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null) throw new FormatException("Не удалось импортировать: перенаправление не содержит адреса.");
            current = location.IsAbsoluteUri ? location : new Uri(current, location);
            if (current.Scheme != "https") throw new FormatException("Не удалось импортировать: перенаправление ведёт на небезопасный адрес.");
        }
        throw new FormatException("Не удалось импортировать: слишком много перенаправлений.");
    }
}
