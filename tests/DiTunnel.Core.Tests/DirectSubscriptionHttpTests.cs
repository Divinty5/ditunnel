using System.Net;
using System.Net.Sockets;
using DiTunnel.Core.Profiles;

namespace DiTunnel.Core.Tests;

public sealed class DirectSubscriptionHttpTests
{
    [Fact]
    public async Task TriesNextDnsAddressAndBindsEverySocketBeforeConnecting()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var addresses = new List<AddressFamily>();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stream = await DirectSubscriptionHttp.ConnectAsync(
            [IPAddress.Parse("127.0.0.2"), IPAddress.Loopback], port, socket =>
            {
                Assert.False(socket.Connected);
                addresses.Add(socket.AddressFamily);
            }, deadline.Token, connectTimeout: TimeSpan.FromSeconds(1));
        using var accepted = await listener.AcceptTcpClientAsync(deadline.Token);
        await stream.WriteAsync(new byte[] { 42 }, deadline.Token);
        var data = new byte[1];
        Assert.Equal(1, await accepted.GetStream().ReadAsync(data, deadline.Token));
        Assert.Equal(42, data[0]);
        Assert.Equal(2, addresses.Count);
    }

    [Fact]
    public async Task CancellationDoesNotStartAnotherAddressAttempt()
    {
        using var cancellation = new CancellationTokenSource();
        var attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await DirectSubscriptionHttp.ConnectAsync([IPAddress.Loopback, IPAddress.IPv6Loopback], 443,
                _ => { attempts++; cancellation.Cancel(); }, cancellation.Token));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task PhysicalNetworkBindingFailureCannotSendAnUnboundRequest()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await DirectSubscriptionHttp.ConnectAsync([IPAddress.Loopback], port,
                _ => throw new InvalidOperationException("Binding failed"), CancellationToken.None));
        Assert.False(listener.Pending());
    }
}
