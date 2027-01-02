using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DiTunnel.Core.Connection;

namespace DiTunnel.Infrastructure.Xray.Tests;

[Collection("Xray runtime")]
public sealed class AdBlockingRuntimeTests
{
    [Theory]
    [InlineData(SplitTunnelMode.ProxyAll)]
    [InlineData(SplitTunnelMode.BypassSelected)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    public async Task ActualXrayBlocksAdHostsAndRoutesSharedContentNormally(SplitTunnelMode mode)
    {
        var runtime = XrayTestRuntime.Find();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var direct = new TcpListener(IPAddress.Loopback, 0);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        direct.Start(); proxy.Start(); reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var credentials = ProbeSocksCredentials.Create();
        var config = XrayProfileConverter.Convert(new("Synthetic", "VLESS",
            "vless://00000000-0000-0000-0000-000000000001@example.com:443"));
        string[] selectedDomains = mode switch
        {
            SplitTunnelMode.BypassSelected => ["ru", "рф"],
            SplitTunnelMode.ProxySelected => ["yandex.ru", "yastatic.net"],
            _ => []
        };
        var json = JsonNode.Parse(config.Build("192.0.2.1", false, port,
            splitTunnel: new(mode, selectedDomains, []),
            blockAds: true, proxyCredentials: credentials))!.AsObject();
        var outbounds = json["outbounds"]!.AsArray();
        for (var i = 0; i < outbounds.Count; i++)
        {
            var tag = (string)outbounds[i]!["tag"]!;
            if (tag == "block") continue;
            var listener = tag == "direct" ? direct : proxy;
            outbounds[i] = new JsonObject
            {
                ["tag"] = tag, ["protocol"] = "freedom",
                ["settings"] = XrayRuntimeCollection.AllowTestHttpEndpoint(((IPEndPoint)listener.LocalEndpoint).Port, redirect: true)
            };
        }
        await using var core = new XrayProcessManager(new XrayOptions
        {
            ExecutablePath = runtime, WorkingDirectory = Path.GetDirectoryName(runtime)!,
            ValidateConfigurationBeforeStart = false
        });
        await core.StartFromJsonAsync(json.ToJsonString(), token);
        using var http = new HttpClient(new SocketsHttpHandler { Proxy = credentials.CreateProxy(port), UseProxy = true });
        http.Timeout = TimeSpan.FromSeconds(5);
        async Task AssertRoute(string host, TcpListener listener, string marker)
        {
            var serving = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token))) { }
                var response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {marker.Length}\r\n\r\n{marker}");
                await stream.WriteAsync(response, token);
            }, token);
            Assert.Equal(marker, await http.GetStringAsync("http://" + host + "/", token));
            await serving;
        }
        async Task AssertAllowed(string host, bool expectedDirect) =>
            await AssertRoute(host, expectedDirect ? direct : proxy, expectedDirect ? "DIRECT" : "PROXY");
        // Test the generated configuration against the pinned geosite file in a real Xray
        // process. These are shared page/CSS/JS/image hosts, not ad-only endpoints.
        foreach (var host in new[] { "yandex.ru", "maps.yandex.ru", "disk.yandex.ru", "weather.yandex.ru" })
            await AssertAllowed(host, mode == SplitTunnelMode.BypassSelected);
        foreach (var host in new[] { "yandex.com", "avatars.mds.yandex.net", "example.com" })
            await AssertAllowed(host, mode == SplitTunnelMode.ProxySelected);
        foreach (var host in new[] { "yastatic.net", "s3.yastatic.net" })
            await AssertAllowed(host, false);
        await AssertAllowed("example.oss-eu-central-1.aliyuncs.com", mode == SplitTunnelMode.ProxySelected);
        foreach (var host in new[] { "adsdk.yandex.ru", "an.yandex.ru", "yandexadexchange.net", "adfox.ru", "ad.doubleclick.net",
            "offerwall.yandex.net", "ad-host-backup-europe.oss-eu-central-1.aliyuncs.com",
            "ad-host-backup-asia.oss-ap-southeast-1.aliyuncs.com", "ad-host-backup-america.oss-us-west-1.aliyuncs.com" })
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync("http://" + host + "/", token));
            Assert.False(direct.Pending());
            Assert.False(proxy.Pending());
        }
    }
}
