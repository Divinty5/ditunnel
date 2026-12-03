using System.Net;
using System.Net.Sockets;
using DiTunnel.Core.Connection;

namespace DiTunnel.Core.Tests;

public sealed class TlsObservationTests
{
    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public async Task TlsFailureCanBeAClosedStreamBeforeAnyCertificateWasPresented(string platform)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var uri = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var observedHello = 0;
        var closeBeforeCertificate = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            observedHello = await client.GetStream().ReadAsync(new byte[4096], deadline.Token);
            // Deliberately send no ServerHello, certificate, or HTTP response.
        }, deadline.Token);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var result = await ProbePolicy.CheckHttpsAsync(async (target, token) =>
        {
            using var response = await http.GetAsync(target, token);
        }, deadline.Token, TimeSpan.FromSeconds(3), platform, [uri]);
        await closeBeforeCertificate;
        Assert.True(observedHello > 0);
        Assert.Equal("Tls", result.Diagnostics!.ErrorType);
        Assert.Equal("TLS", result.Diagnostics.Stage);
        Assert.Equal("Ошибка TLS", result.Message);
        Assert.False(result.Diagnostics.ProfileConfirmed);
    }
}
