using System.Net;
using System.Text.Json.Nodes;
using DiTunnel.Core.Profiles;
using DiTunnel.Core.Connection;

namespace DiTunnel.Infrastructure.Xray;

public sealed record XrayProfileConfiguration(string ServerHost, ushort ServerPort, KillSwitchTransportProtocol ServerTransport, JsonObject Outbound)
{
    // The endpoint metadata refers to the encrypted server; the SOCKS hop stays on loopback.
    public bool IsLocalProxy { get; init; }
    public bool SupportsIpv4 { get; init; } = true;
    public bool SupportsIpv6 { get; init; } = true;
    public bool Ipv4Only { get; init; }
    public XrayProfileConfiguration WithIpv4Only(bool enabled)
    {
        if (!enabled) return this;
        if (!SupportsIpv4) throw new NotSupportedException("Профиль не поддерживает IPv4. Отключите «Использовать только IPv4» или выберите другой профиль.");
        return this with { Ipv4Only = true, SupportsIpv6 = false };
    }
    public static string[] DnsServersFor(bool ipv4Only, IReadOnlyList<string> servers)
    {
        var selected = servers.Where(value => !ipv4Only || IPAddress.TryParse(value, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).ToArray();
        return selected.Length > 0 ? selected : ["1.1.1.1", "1.0.0.1"];
    }
    public string Build(string serverAddress, bool tun, int proxyPort = 18080, SplitTunnelPolicy? splitTunnel = null, string? tunnelName = null, string? outboundSourceAddress = null, bool blockAds = false, IReadOnlyList<string>? dnsServers = null, bool enableSocksUdp = false, ProbeSocksCredentials? proxyCredentials = null, IReadOnlyList<int>? contextAdUids = null)
    {
        if (!tun) ArgumentNullException.ThrowIfNull(proxyCredentials);
        var outbound = (JsonObject)Outbound.DeepClone();
        var settings = outbound["settings"]!.AsObject();
        if (!IsLocalProxy)
        {
            if (outbound["protocol"]!.GetValue<string>() == "hysteria") settings["address"] = serverAddress;
            else if (settings["vnext"] is JsonArray vnext) vnext[0]!["address"] = serverAddress;
            else settings["servers"]![0]!["address"] = serverAddress;
        }
        splitTunnel ??= SplitTunnelPolicy.Default;
        var inbound = tun
            ? new JsonObject { ["protocol"] = "tun", ["tag"] = "tun", ["port"] = 0, ["settings"] = new JsonObject { ["name"] = tunnelName ?? "DiTunnel", ["MTU"] = 1400, ["autoOutboundsInterface"] = "auto" }, ["sniffing"] = new JsonObject { ["enabled"] = true, ["destOverride"] = new JsonArray("http", "tls", "quic"), ["routeOnly"] = true } }
            : new JsonObject { ["protocol"] = "socks", ["listen"] = "127.0.0.1", ["port"] = proxyPort, ["settings"] = new JsonObject { ["auth"] = "password", ["accounts"] = new JsonArray(new JsonObject { ["user"] = proxyCredentials!.Username, ["pass"] = proxyCredentials.Password }), ["udp"] = enableSocksUdp } };
        var outbounds = new JsonArray();
        JsonObject DirectOutbound() => new() { ["tag"] = "direct", ["protocol"] = "freedom", ["settings"] = new JsonObject { ["domainStrategy"] = "UseIPv4" } };
        if (splitTunnel.Mode == SplitTunnelMode.ProxySelected) outbounds.Add(DirectOutbound());
        outbounds.Add(outbound);
        if (splitTunnel.Mode == SplitTunnelMode.BypassSelected) outbounds.Add(DirectOutbound());
        if (blockAds || !SupportsIpv4 || !SupportsIpv6) outbounds.Add(new JsonObject { ["tag"] = "block", ["protocol"] = "blackhole" });
        if (!string.IsNullOrWhiteSpace(outboundSourceAddress))
            foreach (var item in outbounds.OfType<JsonObject>())
                if (!IsLocalProxy || item["tag"]?.GetValue<string>() != "proxy") item["sendThrough"] = outboundSourceAddress;
        var rules = new JsonArray();
        if (Ipv4Only && tun)
        {
            outbounds.Add(new JsonObject
            {
                ["tag"] = "dns-ipv4", ["protocol"] = "dns",
                ["settings"] = new JsonObject { ["nonIPQuery"] = "skip" },
                ["streamSettings"] = new JsonObject { ["sockopt"] = new JsonObject { ["dialerProxy"] = "proxy" } }
            });
            // Internal resolver traffic must reach the VPN before DNS interception,
            // otherwise the resolver would recursively intercept its own queries.
            rules.Add(new JsonObject { ["inboundTag"] = new JsonArray("dns-upstream"), ["outboundTag"] = "proxy" });
            rules.Add(new JsonObject { ["inboundTag"] = new JsonArray("tun"), ["network"] = "tcp,udp", ["port"] = "53", ["outboundTag"] = "dns-ipv4" });
        }
        if (!SupportsIpv4 || !SupportsIpv6)
        {
            var unsupported = new JsonArray();
            if (!SupportsIpv4) unsupported.Add("0.0.0.0/0");
            if (!SupportsIpv6) unsupported.Add("::/0");
            rules.Add(new JsonObject { ["ip"] = unsupported, ["outboundTag"] = "block" });
        }
        void AddForcedDnsRoute() =>
            rules.Add(new JsonObject { ["ip"] = new JsonArray((dnsServers ?? ["1.1.1.1", "1.0.0.1"]).Select(value => (JsonNode?)value).ToArray()), ["outboundTag"] = "proxy" });

        void AddSplitRules()
        {
            var destinations = splitTunnel.Domains.Where(d => !string.IsNullOrWhiteSpace(d)).Select(SplitTunnelPolicy.NormalizeDomain).Where(d => d.Length > 0).ToArray();
            var domains = destinations.Where(d => !IPAddress.TryParse(d, out _)).Select(d => (JsonNode?)$"domain:{d}").ToArray();
            var addresses = destinations.Where(d => IPAddress.TryParse(d, out _)).Select(d => (JsonNode?)d).ToArray();
            var processes = splitTunnel.Processes.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => (JsonNode?)p.Trim()).ToArray();
            var selectedTag = splitTunnel.Mode == SplitTunnelMode.BypassSelected ? "direct" : "proxy";
            if (domains.Length > 0) rules.Add(new JsonObject { ["domain"] = new JsonArray(domains), ["outboundTag"] = selectedTag });
            if (addresses.Length > 0) rules.Add(new JsonObject { ["ip"] = new JsonArray(addresses), ["outboundTag"] = selectedTag });
            if (processes.Length > 0) rules.Add(new JsonObject { ["process"] = new JsonArray(processes), ["outboundTag"] = selectedTag });
        }

        // Xray uses the first matching rule. Preserve DNS and IP-family safeguards.
        if (IsLocalProxy || splitTunnel.Mode == SplitTunnelMode.ProxySelected) AddForcedDnsRoute();

        // Dedicated advertising and tracking endpoints are blocked even when a broad
        // domain, IP, or process is selected for direct routing.
        if (blockAds)
        {
            var blockedDomains = new JsonArray(
                "geosite:category-ads-all",
                // Yandex Mobile Ads loads through this dedicated ad exchange domain, but
                // upstream geosite currently does not mark it with the @ads attribute.
                "domain:yandexadexchange.net",
                // Yandex Mobile Ads can request inventory through Direct/Adfox endpoints
                // before fetching the creative. Block the dedicated ad services only;
                // shared content hosts must continue to obey the selected routing policy.
                "domain:adsdk.yandex.ru",
                "domain:an.yandex.ru",
                "domain:adfox.ru",
                "domain:offerwall.yandex.net",
                // BIGO Ads backup creative endpoints. Keep unrelated Aliyun OSS
                // endpoints reachable; never block the shared aliyuncs.com suffix.
                "domain:ad-host-backup-europe.oss-eu-central-1.aliyuncs.com",
                "domain:ad-host-backup-asia.oss-ap-southeast-1.aliyuncs.com",
                "domain:ad-host-backup-america.oss-us-west-1.aliyuncs.com",
                // The main Xiaomi ad hosts are already in category-ads-all. These narrowly
                // scoped MIUI/HyperOS telemetry hosts are not, while broader security,
                // cloud, update and theme endpoints must remain reachable.
                "domain:tracking.intl.miui.com",
                "domain:metok.sys.miui.com",
                "domain:abtest.mistat.xiaomi.com");
            rules.Add(new JsonObject { ["domain"] = blockedDomains, ["outboundTag"] = "block" });
            // Shared domains may only be blocked for explicit local app selections.
            // Effective Android UIDs are session-local and never persisted as rules.
            var contextualProcesses = (contextAdUids ?? []).Where(uid => uid >= 10000).Distinct()
                .Select(uid => (JsonNode?)uid.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            if (tun && contextualProcesses.Length > 0)
            {
                outbounds.Add(new JsonObject { ["tag"] = "context-ad-block", ["protocol"] = "blackhole" });
                rules.Add(new JsonObject
                {
                    ["domain"] = new JsonArray("full:yandex.ru", "full:yandex.com", "domain:strm.yandex.ru", "domain:strm.yandex.net"),
                    ["process"] = new JsonArray(contextualProcesses),
                    ["outboundTag"] = "context-ad-block"
                });
            }
        }
        AddSplitRules();
        var result = new JsonObject
        {
            ["log"] = new JsonObject { ["loglevel"] = tun ? "info" : "none" },
            ["inbounds"] = new JsonArray(inbound),
            ["outbounds"] = outbounds,
            ["routing"] = new JsonObject { ["domainStrategy"] = "AsIs", ["rules"] = rules }
        };
        if (Ipv4Only && tun)
            result["dns"] = new JsonObject
            {
                ["servers"] = new JsonArray(DnsServersFor(true, dnsServers ?? ["1.1.1.1", "1.0.0.1"]).Select(value => (JsonNode?)value).ToArray()),
                ["queryStrategy"] = "UseIPv4", ["tag"] = "dns-upstream"
            };
        return result.ToJsonString();
    }
}

public static class XrayProfileConverter
{
    public static XrayProfileConfiguration Convert(ImportedProfile profile)
    {
        if (profile.Kind.Equals(AmneziaWgConfiguration.ProfileKind, StringComparison.OrdinalIgnoreCase) ||
            AmneziaWgConfiguration.LooksLikeConfiguration(profile.Content))
            throw new NotSupportedException("AmneziaWG требует отдельного ядра AmneziaWG. Используйте движок AmneziaWG для подключения и проверки.");
        var vmess = profile.Content.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase)
            ? ProfileParser.ParseVmessConfiguration(profile.Content) : null;
        Uri uri;
        if (vmess is not null) uri = new UriBuilder("vmess", vmess.Host, vmess.Port).Uri;
        else if (!Uri.TryCreate(profile.Content, UriKind.Absolute, out uri!) || uri.Scheme is not ("hy2" or "hysteria2" or "vless" or "trojan" or "ss"))
            throw new NotSupportedException("Подключение доступно для Hysteria 2, VLESS, VMess, Trojan и Shadowsocks. Произвольный JSON пока доступен только для хранения.");
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (!query.TryAdd(Uri.UnescapeDataString(pair[0]), pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : ""))
                throw new FormatException("Повторяющийся параметр ссылки.");
        }
        if (vmess is not null)
        {
            foreach (var (field, key) in new[] { ("net", "type"), ("tls", "security"), ("sni", "sni"), ("alpn", "alpn"), ("fp", "fp"), ("host", "host"), ("path", "path"), ("insecure", "insecure"), ("allowInsecure", "allowInsecure") })
                if (vmess.Fields.TryGetValue(field, out var value) && !string.IsNullOrWhiteSpace(value)) query[key] = field is "net" or "tls" ? value.ToLowerInvariant() : value;
            if (!query.ContainsKey("sni") && query.TryGetValue("host", out var hostHeader)) query["sni"] = hostHeader.Split(',')[0].Trim();
            if (vmess.Fields.TryGetValue("aid", out var alterId) && alterId is not ("" or "0"))
                throw new NotSupportedException("VMess с ненулевым alterId устарел. Нужна конфигурация VMess AEAD с aid=0.");
        }
        string Get(string key, string fallback = "") => query.GetValueOrDefault(key, fallback);
        if (Get("insecure").ToLowerInvariant() is "1" or "true" || Get("allowInsecure").ToLowerInvariant() is "1" or "true")
            throw new NotSupportedException("Профиль отключает проверку TLS. Для подключения используйте сертификат сервера с корректным SNI.");
        var scheme = uri.Scheme;
        var hy2 = scheme is "hy2" or "hysteria2";
        if (Get("mport") != "" || Get("plugin") != "")
            throw new NotSupportedException("Смена портов и плагины пока не поддерживаются.");
        var obfuscation = Get("obfs");
        if (obfuscation.Length != 0 && (!hy2 || !obfuscation.Equals("salamander", StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException("Поддерживается только обфускация Salamander для Hysteria 2.");
        var obfuscationPassword = Get("obfs-password");
        if (obfuscation.Length == 0 && obfuscationPassword.Length != 0)
            throw new FormatException("Для пароля обфускации укажите тип Salamander.");
        if (uri.Port is <= 0 or > ushort.MaxValue) throw new FormatException("В профиле должен быть указан корректный порт сервера.");
        var stream = new JsonObject();
        var outbound = new JsonObject { ["tag"] = "proxy", ["protocol"] = hy2 ? "hysteria" : scheme == "ss" ? "shadowsocks" : scheme };
        var credential = vmess?.Id ?? Uri.UnescapeDataString(uri.UserInfo);
        if (hy2)
        {
            outbound["settings"] = new JsonObject { ["version"] = 2, ["address"] = uri.Host, ["port"] = uri.Port };
            stream["network"] = "hysteria";
            stream["hysteriaSettings"] = new JsonObject { ["version"] = 2, ["auth"] = credential };
            if (obfuscation.Length != 0)
            {
                if (obfuscationPassword.Length == 0)
                    throw new FormatException("Для Salamander нужен пароль обфускации (obfs-password).");
                stream["finalmask"] = new JsonObject
                {
                    ["udp"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "salamander",
                        ["settings"] = new JsonObject { ["password"] = obfuscationPassword }
                    })
                };
            }
        }
        else if (scheme is "vless" or "vmess")
        {
            var user = new JsonObject { ["id"] = credential };
            if (vmess is not null)
            {
                var cipher = vmess.Fields.GetValueOrDefault("scy", "auto").ToLowerInvariant();
                if (cipher.Length == 0) cipher = "auto";
                if (cipher is not ("auto" or "aes-128-gcm" or "chacha20-poly1305" or "none" or "zero"))
                    throw new NotSupportedException("Метод шифрования VMess не поддерживается.");
                user["security"] = cipher;
            }
            else { user["encryption"] = Get("encryption", "none"); user["flow"] = Get("flow"); }
            outbound["settings"] = new JsonObject { ["vnext"] = new JsonArray(new JsonObject { ["address"] = uri.Host, ["port"] = uri.Port,
                ["users"] = new JsonArray(user) }) };
        }
        else
        {
            var server = new JsonObject { ["address"] = uri.Host, ["port"] = uri.Port };
            if (scheme == "ss")
            {
                if (!credential.Contains(':'))
                {
                    var encoded = credential.Replace('-', '+').Replace('_', '/');
                    credential = System.Text.Encoding.UTF8.GetString(System.Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')));
                }
                var split = credential.Split(':', 2);
                if (split.Length != 2) throw new FormatException("Некорректный ключ Shadowsocks.");
                server["method"] = split[0]; server["password"] = split[1];
            }
            else server["password"] = credential;
            outbound["settings"] = new JsonObject { ["servers"] = new JsonArray(server) };
        }
        var security = hy2 || scheme == "trojan" ? Get("security", "tls") : Get("security", "none");
        if (security is not ("tls" or "none" or "reality")) throw new NotSupportedException("Тип защиты профиля не поддерживается.");
        if (hy2 && security != "tls") throw new NotSupportedException("Hysteria 2 требует TLS.");
        stream["security"] = security;
        if (security == "tls")
        {
            var serverName = Get("sni");
            // Some HY2 links use the protocol label as a placeholder. An IP SAN must be checked against the actual IP.
            if (string.IsNullOrWhiteSpace(serverName) || (hy2 && serverName == "hysteria" && System.Net.IPAddress.TryParse(uri.Host, out _)))
                serverName = uri.Host;
            var tls = new JsonObject { ["serverName"] = serverName, ["allowInsecure"] = false };
            if (Get("alpn") != "") tls["alpn"] = new JsonArray(Get("alpn").Split(',').Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
            if (Get("fp") != "") tls["fingerprint"] = Get("fp");
            stream["tlsSettings"] = tls;
        }
        else if (security == "reality")
        {
            var serverName = Get("sni", "");
            var publicKey = Get("pbk", "");
            if (string.IsNullOrWhiteSpace(serverName) || string.IsNullOrWhiteSpace(publicKey))
                throw new FormatException("Для REALITY нужны параметры sni и pbk.");
            stream["realitySettings"] = new JsonObject
            {
                ["serverName"] = serverName,
                ["fingerprint"] = Get("fp", "chrome"),
                ["publicKey"] = publicKey,
                ["shortId"] = Get("sid", ""),
                ["spiderX"] = Get("spx", "/")
            };
        }
        if (!hy2)
        {
            var transport = Get("type", "tcp");
            if (transport is not ("tcp" or "raw" or "ws" or "httpupgrade" or "grpc")) throw new NotSupportedException("Транспорт этого профиля ещё не поддерживается.");
            stream["network"] = transport;
            if (transport is "ws" or "httpupgrade") stream[transport == "ws" ? "wsSettings" : "httpupgradeSettings"] = new JsonObject { ["path"] = Get("path", "/"), ["host"] = Get("host") };
            if (transport == "grpc") stream["grpcSettings"] = new JsonObject { ["serviceName"] = vmess is null ? Get("serviceName") : Get("path").TrimStart('/'), ["multiMode"] = vmess?.Fields.GetValueOrDefault("type") == "multi" || Get("mode") == "multi" };
            if (vmess is not null && transport is ("tcp" or "raw"))
            {
                var header = vmess.Fields.GetValueOrDefault("type", "none");
                if (header is not ("" or "none" or "http")) throw new NotSupportedException("Заголовок TCP VMess не поддерживается.");
                if (header == "http") stream["tcpSettings"] = new JsonObject { ["header"] = new JsonObject { ["type"] = "http", ["request"] = new JsonObject
                {
                    ["path"] = new JsonArray(Get("path", "/").Split(',').Select(value => (JsonNode?)value).ToArray()),
                    ["headers"] = new JsonObject { ["Host"] = new JsonArray(Get("host", uri.Host).Split(',').Select(value => (JsonNode?)value).ToArray()) }
                } } };
            }
        }
        outbound["streamSettings"] = stream;
        return new(uri.Host, checked((ushort)uri.Port), hy2 ? KillSwitchTransportProtocol.Udp : scheme == "ss" ? KillSwitchTransportProtocol.TcpAndUdp : KillSwitchTransportProtocol.Tcp, outbound);
    }
}
