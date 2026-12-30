using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DiTunnel.Core.Connection;

namespace DiTunnel.Infrastructure.Xray.Tests;

[Collection("Xray runtime")]
public sealed class AdBlockingRuntimeTests
{
    [Fact]
    public async Task ActualXrayBlocksAdHostsDespiteRussianTldBypass()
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
        var json = JsonNode.Parse(config.Build("192.0.2.1", false, port,
            splitTunnel: new(SplitTunnelMode.BypassSelected, ["ru", "рф"], []),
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
        await AssertRoute("maps.yandex.ru", direct, "DIRECT");
        await AssertRoute("example.com", proxy, "PROXY");
        foreach (var host in new[] { "adsdk.yandex.ru", "an.yandex.ru", "yastatic.net" })
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync("http://" + host + "/", token));
            Assert.False(direct.Pending());
            Assert.False(proxy.Pending());
        }
    }
}
