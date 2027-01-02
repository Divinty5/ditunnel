using System.Text.Json;
using DiTunnel.Core.Connection;
using DiTunnel.Infrastructure.Xray;

namespace DiTunnel.Infrastructure.Xray.Tests;

public sealed class ContextAdFilterTests
{
    [Theory]
    [InlineData(SplitTunnelMode.ProxyAll)]
    [InlineData(SplitTunnelMode.BypassSelected)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    public void ContextRuleRequiresBothDomainAndLocalUidAndPrecedesSplitRules(SplitTunnelMode mode)
    {
        var config = XrayProfileConverter.Convert(new("Synthetic", "VLESS",
            "vless://00000000-0000-0000-0000-000000000001@example.com:443"));
        using var json = JsonDocument.Parse(config.Build("192.0.2.1", true,
            splitTunnel: new(mode, ["ru"], []), blockAds: true,
            contextAdUids: [12345, 12345, 12346, -1, 1000]));
        var rules = json.RootElement.GetProperty("routing").GetProperty("rules").EnumerateArray().ToArray();
        int context = Array.FindIndex(rules, r => r.GetProperty("outboundTag").GetString() == "context-ad-block");
        Assert.True(context >= 1);
        Assert.Equal("block", rules[context - 1].GetProperty("outboundTag").GetString());
        var rule = rules[context];
        Assert.Equal(new[] { "12345", "12346" }, rule.GetProperty("process").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(new[] { "full:yandex.ru", "full:yandex.com", "domain:strm.yandex.ru", "domain:strm.yandex.net" },
            rule.GetProperty("domain").EnumerateArray().Select(p => p.GetString()));
        if (mode != SplitTunnelMode.ProxyAll)
        {
            var split = Array.FindIndex(rules, r => r.TryGetProperty("domain", out var domains) &&
                domains.EnumerateArray().Any(d => d.GetString() == "domain:ru"));
            Assert.True(split > context);
        }
        var contextOutbound = Assert.Single(json.RootElement.GetProperty("outbounds").EnumerateArray(),
            o => o.GetProperty("tag").GetString() == "context-ad-block");
        Assert.Equal("blackhole", contextOutbound.GetProperty("protocol").GetString());
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void NoContextRuleWithoutAllPrerequisites(bool enabled, bool tun, bool selected)
    {
        var config = XrayProfileConverter.Convert(new("Synthetic", "VLESS",
            "vless://00000000-0000-0000-0000-000000000001@example.com:443"));
        var json = config.Build("192.0.2.1", tun, blockAds: enabled,
            contextAdUids: selected ? [12345] : [], proxyCredentials: tun ? null : ProbeSocksCredentials.Create());
        Assert.DoesNotContain("context-ad-block", json);
    }
}
