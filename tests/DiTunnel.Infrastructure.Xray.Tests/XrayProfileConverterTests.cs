using System.Text.Json;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;
using DiTunnel.Infrastructure.Xray;

namespace DiTunnel.Infrastructure.Xray.Tests;

public sealed class XrayProfileConverterTests
{
    [Fact]
    public void AmneziaWgRequiresSeparateRuntime()
    {
        var error = Assert.Throws<NotSupportedException>(() => XrayProfileConverter.Convert(new("AWG", "AmneziaWG", "synthetic")));
        Assert.Contains("отдельного ядра AmneziaWG", error.Message);
    }

    [Fact] public void HysteriaPreservesAuthAndSniWhilePinningUpstream()
    {
        var profile = new ImportedProfile("Test", "Hysteria 2", "hy2://a%3Ab@example.com:443?sni=cert.example.com#Test");
        var converted = XrayProfileConverter.Convert(profile);
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", true));
        var outbound = config.RootElement.GetProperty("outbounds")[0];
        Assert.Equal("example.com", converted.ServerHost);
        Assert.Equal("192.0.2.1", outbound.GetProperty("settings").GetProperty("address").GetString());
        Assert.Equal("a:b", outbound.GetProperty("streamSettings").GetProperty("hysteriaSettings").GetProperty("auth").GetString());
        Assert.Equal("cert.example.com", outbound.GetProperty("streamSettings").GetProperty("tlsSettings").GetProperty("serverName").GetString());
        Assert.False(outbound.GetProperty("streamSettings").TryGetProperty("finalmask", out _));
        Assert.Equal("tun", config.RootElement.GetProperty("inbounds")[0].GetProperty("protocol").GetString());
    }
    [Fact] public void SocksProbeOnlyListensOnLoopback()
    {
        var converted = XrayProfileConverter.Convert(new("Test", "HY2", "hy2://pass@example.com:443"));
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", false, proxyCredentials: ProbeSocksCredentials.Create()));
        Assert.Equal("127.0.0.1", config.RootElement.GetProperty("inbounds")[0].GetProperty("listen").GetString());
        Assert.Single(config.RootElement.GetProperty("outbounds").EnumerateArray());
    }
    [Fact] public void HysteriaPreservesTlsFingerprint()
    {
        var converted = XrayProfileConverter.Convert(new("Test", "Hysteria 2", "hy2://pass@example.com:443?alpn=h3&fp=chrome"));
        var tls = converted.Outbound["streamSettings"]!["tlsSettings"]!;
        Assert.Equal("chrome", tls["fingerprint"]!.GetValue<string>());
        Assert.Equal("h3", tls["alpn"]![0]!.GetValue<string>());
    }
    [Theory]
    [InlineData("hy2://pass@example.com:443?insecure=1")]
    [InlineData("hy2://pass@example.com:443?obfs=unknown&obfs-password=synthetic")]
    [InlineData("trojan://pass@example.com:443?obfs=salamander&obfs-password=synthetic")]
    public void UnsupportedSettingsAreNotSilentlyDropped(string link) => Assert.Throws<NotSupportedException>(() => XrayProfileConverter.Convert(new("Test", "Test", link)));

    [Fact]
    public void HysteriaWithSalamanderStillRejectsDisabledTlsValidation()
    {
        var profile = new ImportedProfile("Test", "Hysteria 2",
            "hy2://pass@example.com:443?insecure=1&obfs=salamander&obfs-password=synthetic");
        var error = Assert.Throws<NotSupportedException>(() => XrayProfileConverter.Convert(profile));
        Assert.Contains("отключает проверку TLS", error.Message);
    }

    [Theory]
    [InlineData("obfs=salamander")]
    [InlineData("obfs=salamander&obfs-password=")]
    [InlineData("obfs-password=synthetic")]
    public void HysteriaRejectsIncompleteObfuscation(string query) =>
        Assert.Throws<FormatException>(() => XrayProfileConverter.Convert(new("Test", "Hysteria 2", $"hy2://pass@example.com:443?{query}")));

    [Theory]
    [InlineData("hy2", false)]
    [InlineData("hysteria2", true)]
    public void HysteriaKeepsSalamanderInTheGeneratedRuntimeConfig(string scheme, bool tun)
    {
        var profile = new ImportedProfile("Test", "Hysteria 2",
            $"{scheme}://synthetic-auth@example.com:443?obfs=salamander&obfs-password=synthetic%2B%26%3D%20key&sni=cert.example.com");
        var converted = XrayProfileConverter.Convert(profile);
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", tun, proxyCredentials: ProbeSocksCredentials.Create()));
        var stream = config.RootElement.GetProperty("outbounds")[0].GetProperty("streamSettings");
        var mask = Assert.Single(stream.GetProperty("finalmask").GetProperty("udp").EnumerateArray());

        Assert.Equal(KillSwitchTransportProtocol.Udp, converted.ServerTransport);
        Assert.Equal("salamander", mask.GetProperty("type").GetString());
        Assert.Equal("synthetic+&= key", mask.GetProperty("settings").GetProperty("password").GetString());
        Assert.Equal("synthetic-auth", stream.GetProperty("hysteriaSettings").GetProperty("auth").GetString());
        Assert.Equal("cert.example.com", stream.GetProperty("tlsSettings").GetProperty("serverName").GetString());
        Assert.False(stream.GetProperty("tlsSettings").GetProperty("allowInsecure").GetBoolean());
    }
    [Fact]
    public void VlessPreservesRealitySettings()
    {
        var link = "vless://00000000-0000-0000-0000-000000000001@example.com:443?security=reality&sni=cdn.example.com&fp=chrome&pbk=public-key&sid=0123456789abcdef&spx=%2F";
        var converted = XrayProfileConverter.Convert(new("Reality", "VLESS", link));
        var reality = converted.Outbound["streamSettings"]!["realitySettings"]!;
        Assert.Equal("cdn.example.com", reality["serverName"]!.GetValue<string>());
        Assert.Equal("public-key", reality["publicKey"]!.GetValue<string>());
        Assert.Equal("0123456789abcdef", reality["shortId"]!.GetValue<string>());
        Assert.Equal("/", reality["spiderX"]!.GetValue<string>());
    }
    [Theory]
    [InlineData("ws", "wsSettings")]
    [InlineData("httpupgrade", "httpupgradeSettings")]
    public void VlessPreservesTransport(string transport, string property)
    {
        var converted = XrayProfileConverter.Convert(new("Test", "VLESS", $"vless://00000000-0000-0000-0000-000000000001@example.com:443?type={transport}&path=%2Fvpn&host=cdn.example.com"));
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", true));
        var stream = config.RootElement.GetProperty("outbounds")[0].GetProperty("streamSettings");
        Assert.Equal("/vpn", stream.GetProperty(property).GetProperty("path").GetString());
    }
    [Theory]
    [InlineData("hysteria", "192.0.2.10")]
    [InlineData("", "192.0.2.10")]
    [InlineData("cert.example.com", "cert.example.com")]
    public void Hy2UsesIpSanForPlaceholderButPreservesExplicitDnsName(string sni, string expected)
    {
        var converted = XrayProfileConverter.Convert(new("HY2", "Hysteria 2", $"hy2://pass@192.0.2.10:443?sni={sni}"));
        var tls = converted.Outbound["streamSettings"]!["tlsSettings"]!;
        Assert.Equal(expected, tls["serverName"]!.GetValue<string>());
        Assert.False(tls["allowInsecure"]!.GetValue<bool>());
        Assert.Equal(2, converted.Outbound["settings"]!["version"]!.GetValue<int>());
    }

    [Fact] public void SplitTunnelSeparatesSuffixDomainsFromLiteralAddresses()
    {
        var converted = XrayProfileConverter.Convert(new("Test", "Hysteria 2", "hy2://pass@example.com:443"));
        var policy = new SplitTunnelPolicy(SplitTunnelMode.BypassSelected, ["github.com", "192.0.2.40"], []);
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", true, splitTunnel: policy));
        var rules = config.RootElement.GetProperty("routing").GetProperty("rules");

        Assert.Contains(rules.EnumerateArray(), rule => rule.TryGetProperty("domain", out var domains) && domains[0].GetString() == "domain:github.com");
        Assert.Contains(rules.EnumerateArray(), rule => rule.TryGetProperty("ip", out var addresses) && addresses[0].GetString() == "192.0.2.40");
    }

    [Theory]
    [InlineData(SplitTunnelMode.BypassSelected, "direct")]
    [InlineData(SplitTunnelMode.ProxySelected, "proxy")]
    public void CyrillicSplitDomainsBecomePunycodeSuffixRules(SplitTunnelMode mode, string outbound)
    {
        var converted = XrayProfileConverter.Convert(new("Test", "Hysteria 2", "hy2://pass@example.com:443"));
        var policy = new SplitTunnelPolicy(mode, ["ru", "рф", "https://пример.рф/path", "192.0.2.40"], []);
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", true, splitTunnel: policy));
        var rules = config.RootElement.GetProperty("routing").GetProperty("rules");
        var domainRule = rules.EnumerateArray().Single(rule => rule.TryGetProperty("domain", out _));

        Assert.Equal(outbound, domainRule.GetProperty("outboundTag").GetString());
        Assert.Equal(new[] { "domain:ru", "domain:xn--p1ai", "domain:xn--e1afmkfd.xn--p1ai" },
            domainRule.GetProperty("domain").EnumerateArray().Select(value => value.GetString()));
        Assert.Contains(rules.EnumerateArray(), rule => rule.TryGetProperty("ip", out var addresses)
            && addresses[0].GetString() == "192.0.2.40" && rule.GetProperty("outboundTag").GetString() == outbound);
    }

    [Fact] public void ProxySelectedUsesDirectAsDefaultAndProxiesSelectedDomains()
    {
        var converted = XrayProfileConverter.Convert(new("Test", "VLESS", "vless://00000000-0000-0000-0000-000000000001@example.com:443"));
        var policy = new SplitTunnelPolicy(SplitTunnelMode.ProxySelected, ["ifconfig.me"], []);
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", true, splitTunnel: policy));
        var outbounds = config.RootElement.GetProperty("outbounds");
        var rules = config.RootElement.GetProperty("routing").GetProperty("rules");

        Assert.Equal("direct", outbounds[0].GetProperty("tag").GetString());
        Assert.Equal("proxy", outbounds[1].GetProperty("tag").GetString());
        Assert.Contains(rules.EnumerateArray(), rule =>
            rule.TryGetProperty("domain", out var domains)
            && domains[0].GetString() == "domain:ifconfig.me"
            && rule.GetProperty("outboundTag").GetString() == "proxy");
    }

    [Fact]
    public void OutboundSourceAddressIsAppliedToEveryOutbound()
    {
        var converted = XrayProfileConverter.Convert(new("Test", "VLESS", "vless://00000000-0000-0000-0000-000000000001@example.com:443"));
        var policy = new SplitTunnelPolicy(SplitTunnelMode.BypassSelected, ["example.org"], []);
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", true, splitTunnel: policy, outboundSourceAddress: "192.168.3.5"));

        Assert.All(config.RootElement.GetProperty("outbounds").EnumerateArray(), outbound =>
            Assert.Equal("192.168.3.5", outbound.GetProperty("sendThrough").GetString()));
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("yandex.ru")]
    [InlineData("adsdk.yandex.ru")]
    [InlineData("рф")]
    public void DedicatedAdsPrecedeExplicitBypassWithoutBlockingSharedDomains(string exception)
    {
        var converted = XrayProfileConverter.Convert(new("Test", "VLESS", "vless://00000000-0000-0000-0000-000000000001@example.com:443"));
        var policy = new SplitTunnelPolicy(SplitTunnelMode.BypassSelected, [exception, "192.0.2.40"], ["C:/test/browser.exe"]);
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", true, splitTunnel: policy, blockAds: true));
        Assert.Contains(config.RootElement.GetProperty("outbounds").EnumerateArray(),
            item => item.GetProperty("tag").GetString() == "block" && item.GetProperty("protocol").GetString() == "blackhole");
        var rules = config.RootElement.GetProperty("routing").GetProperty("rules");
        Assert.Equal(4, rules.GetArrayLength());
        Assert.Equal("block", rules[0].GetProperty("outboundTag").GetString());
        var dedicated = rules[0].GetProperty("domain").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Contains("geosite:category-ads-all", dedicated);
        foreach (var domain in new[] { "yandexadexchange.net", "adsdk.yandex.ru", "an.yandex.ru", "adfox.ru",
            "tracking.intl.miui.com", "metok.sys.miui.com", "abtest.mistat.xiaomi.com",
            "offerwall.yandex.net", "ad-host-backup-europe.oss-eu-central-1.aliyuncs.com",
            "ad-host-backup-asia.oss-ap-southeast-1.aliyuncs.com", "ad-host-backup-america.oss-us-west-1.aliyuncs.com" })
            Assert.Contains("domain:" + domain, dedicated);
        Assert.DoesNotContain("domain:yandex.ru", dedicated);
        Assert.DoesNotContain("domain:yastatic.net", dedicated);
        Assert.Equal("direct", rules[1].GetProperty("outboundTag").GetString());
        Assert.Equal("domain:" + SplitTunnelPolicy.NormalizeDomain(exception), rules[1].GetProperty("domain")[0].GetString());
        Assert.Equal("direct", rules[2].GetProperty("outboundTag").GetString());
        Assert.Equal("192.0.2.40", rules[2].GetProperty("ip")[0].GetString());
        Assert.Equal("direct", rules[3].GetProperty("outboundTag").GetString());
        Assert.Equal("C:/test/browser.exe", rules[3].GetProperty("process")[0].GetString());
        Assert.Single(rules.EnumerateArray(), rule => rule.GetProperty("outboundTag").GetString() == "block");
    }

    [Theory]
    [InlineData(SplitTunnelMode.ProxyAll)]
    [InlineData(SplitTunnelMode.BypassSelected)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    public void DisablingAdBlockingOmitsFilter(SplitTunnelMode mode)
    {
        var converted = XrayProfileConverter.Convert(new("Test", "VLESS", "vless://00000000-0000-0000-0000-000000000001@example.com:443"));
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", true,
            splitTunnel: new(mode, ["ru"], []), blockAds: false));
        var rules = config.RootElement.GetProperty("routing").GetProperty("rules");
        Assert.DoesNotContain(rules.EnumerateArray(), rule => rule.GetProperty("outboundTag").GetString() == "block");
    }

    [Theory]
    [InlineData("adsdk.yandex.ru", "block")]
    [InlineData("an.yandex.ru", "block")]
    [InlineData("offerwall.yandex.net", "block")]
    [InlineData("ad-host-backup-europe.oss-eu-central-1.aliyuncs.com", "block")]
    [InlineData("ad-host-backup-asia.oss-ap-southeast-1.aliyuncs.com", "block")]
    [InlineData("ad-host-backup-america.oss-us-west-1.aliyuncs.com", "block")]
    [InlineData("example.oss-eu-central-1.aliyuncs.com", "proxy")]
    [InlineData("ad-host-backup-europe.oss-eu-central-1.aliyuncs.com.example.org", "proxy")]
    [InlineData("ya.ru", "direct")]
    [InlineData("maps.yandex.ru", "direct")]
    [InlineData("store.example.ru", "direct")]
    [InlineData("disk.yandex.ru", "direct")]
    [InlineData("weather.yandex.ru", "direct")]
    [InlineData("yandex.ru", "direct")]
    [InlineData("yandex.com", "proxy")]
    [InlineData("avatars.mds.yandex.net", "proxy")]
    [InlineData("yastatic.net", "proxy")]
    [InlineData("s3.yastatic.net", "proxy")]
    [InlineData("an.yandex.ru.example.com", "proxy")]
    [InlineData("example.com", "proxy")]
    public void RussianTldBypassDoesNotUnlockKnownAdDomains(string domain, string expected)
    {
        var converted = XrayProfileConverter.Convert(new("Test", "VLESS", "vless://00000000-0000-0000-0000-000000000001@example.com:443"));
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", true,
            splitTunnel: new(SplitTunnelMode.BypassSelected, ["ru", "рф"], []), blockAds: true));
        // Evaluate explicit domain suffix rules. geosite entries are covered by the pinned data runtime.
        var rules = config.RootElement.GetProperty("routing").GetProperty("rules").EnumerateArray();
        var result = "proxy";
        foreach (var rule in rules)
        {
            if (!rule.TryGetProperty("domain", out var domains)) continue;
            if (!domains.EnumerateArray().Any(item => item.GetString() is string value &&
                value.StartsWith("domain:", StringComparison.Ordinal) &&
                (domain.Equals(value[7..], StringComparison.OrdinalIgnoreCase) ||
                 domain.EndsWith("." + value[7..], StringComparison.OrdinalIgnoreCase)))) continue;
            result = rule.GetProperty("outboundTag").GetString()!;
            break;
        }
        Assert.Equal(expected, result);
    }

    [Fact]
    public void ProxySelectedStillBlocksAdsBeforeProxyRules()
    {
        var converted = XrayProfileConverter.Convert(new("Test", "VLESS", "vless://00000000-0000-0000-0000-000000000001@example.com:443"));
        var policy = new SplitTunnelPolicy(SplitTunnelMode.ProxySelected, ["yandex.ru"], []);
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", true, splitTunnel: policy, blockAds: true));
        var rules = config.RootElement.GetProperty("routing").GetProperty("rules");
        Assert.Equal("proxy", rules[0].GetProperty("outboundTag").GetString());
        Assert.Equal("1.1.1.1", rules[0].GetProperty("ip")[0].GetString());
        Assert.Equal("block", rules[1].GetProperty("outboundTag").GetString());
        Assert.Equal(3, rules.GetArrayLength());
        Assert.Equal("proxy", rules[2].GetProperty("outboundTag").GetString());
        Assert.Equal("domain:yandex.ru", rules[2].GetProperty("domain")[0].GetString());
    }

    [Fact]
    public void Ipv4AndLocalProxyDnsSafeguardsPrecedeBypassAndAds()
    {
        var converted = XrayProfileConverter.Convert(new("Test", "VLESS", "vless://00000000-0000-0000-0000-000000000001@example.com:443"))
            .WithIpv4Only(true) with { IsLocalProxy = true };
        var policy = new SplitTunnelPolicy(SplitTunnelMode.BypassSelected, ["ru", "1.1.1.1", "2001:db8::1"], []);
        using var config = JsonDocument.Parse(converted.Build("192.0.2.1", true, splitTunnel: policy, blockAds: true));
        var rules = config.RootElement.GetProperty("routing").GetProperty("rules");
        Assert.Equal("dns-upstream", rules[0].GetProperty("inboundTag")[0].GetString());
        Assert.Equal("dns-ipv4", rules[1].GetProperty("outboundTag").GetString());
        Assert.Equal("block", rules[2].GetProperty("outboundTag").GetString());
        Assert.Equal("::/0", rules[2].GetProperty("ip")[0].GetString());
        Assert.Equal("proxy", rules[3].GetProperty("outboundTag").GetString());
        Assert.Equal("1.1.1.1", rules[3].GetProperty("ip")[0].GetString());
        Assert.Equal("block", rules[4].GetProperty("outboundTag").GetString());
        Assert.Equal("direct", rules[5].GetProperty("outboundTag").GetString());
        Assert.Equal("direct", rules[6].GetProperty("outboundTag").GetString());
        Assert.Equal(7, rules.GetArrayLength());
    }

    private static ImportedProfile Vmess(string transport = "ws", string tls = "tls", string cipher = "auto", string aid = "0", string insecure = "0")
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            v = "2", ps = "Test VMess", add = "example.com", port = "443",
            id = "00000000-0000-0000-0000-000000000001", aid, scy = cipher, net = transport,
            tls, sni = "tls.example.com", host = "ws.example.com", path = "/proxy", alpn = "h2,http/1.1", fp = "chrome", insecure
        });
        return Assert.Single(ProfileParser.Parse("vmess://" + System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json))));
    }

    [Theory]
    [InlineData("tcp")]
    [InlineData("raw")]
    [InlineData("ws")]
    [InlineData("httpupgrade")]
    [InlineData("grpc")]
    public void ConvertsVmessAndPreservesTransportAndTlsWhenResolvingEndpoint(string transport)
    {
        var profile = XrayProfileConverter.Convert(Vmess(transport));
        using var document = JsonDocument.Parse(profile.Build("192.0.2.1", false, proxyCredentials: ProbeSocksCredentials.Create()));
        var outbound = document.RootElement.GetProperty("outbounds")[0];
        Assert.Equal("vmess", outbound.GetProperty("protocol").GetString());
        var receiver = outbound.GetProperty("settings").GetProperty("vnext")[0];
        Assert.Equal("192.0.2.1", receiver.GetProperty("address").GetString());
        Assert.Equal("auto", receiver.GetProperty("users")[0].GetProperty("security").GetString());
        var stream = outbound.GetProperty("streamSettings");
        Assert.Equal(transport, stream.GetProperty("network").GetString());
        var tls = stream.GetProperty("tlsSettings");
        Assert.Equal("tls.example.com", tls.GetProperty("serverName").GetString());
        Assert.False(tls.GetProperty("allowInsecure").GetBoolean());
        Assert.Equal("chrome", tls.GetProperty("fingerprint").GetString());
        Assert.Equal(2, tls.GetProperty("alpn").GetArrayLength());
        if (transport is "ws" or "httpupgrade")
        {
            var settings = stream.GetProperty(transport == "ws" ? "wsSettings" : "httpupgradeSettings");
            Assert.Equal("ws.example.com", settings.GetProperty("host").GetString());
            Assert.Equal("/proxy", settings.GetProperty("path").GetString());
        }
        if (transport == "grpc") Assert.Equal("proxy", stream.GetProperty("grpcSettings").GetProperty("serviceName").GetString());
    }

    [Fact]
    public void VmessDefaultsToTcpWithoutTlsAndUsesSelectedCipher()
    {
        var profile = XrayProfileConverter.Convert(Vmess("tcp", "", "chacha20-poly1305"));
        using var document = JsonDocument.Parse(profile.Build("192.0.2.1", false, proxyCredentials: ProbeSocksCredentials.Create()));
        var outbound = document.RootElement.GetProperty("outbounds")[0];
        Assert.Equal("none", outbound.GetProperty("streamSettings").GetProperty("security").GetString());
        Assert.Equal("chacha20-poly1305", outbound.GetProperty("settings").GetProperty("vnext")[0].GetProperty("users")[0].GetProperty("security").GetString());
    }

    [Theory]
    [InlineData("kcp", "auto", "0", "0")]
    [InlineData("tcp", "unknown", "0", "0")]
    [InlineData("tcp", "auto", "1", "0")]
    [InlineData("ws", "auto", "0", "1")]
    [InlineData("ws", "auto", "0", "true")]
    public void RejectsUnsupportedOrInsecureVmess(string transport, string cipher, string aid, string insecure)
        => Assert.Throws<NotSupportedException>(() => XrayProfileConverter.Convert(Vmess(transport, "tls", cipher, aid, insecure)));
    [Fact]
    public void InvalidVmessIsReportedAsMalformedInsteadOfUnsupported()
        => Assert.Throws<FormatException>(() => XrayProfileConverter.Convert(new("Test", "VMESS", "vmess://e30=")));
}
