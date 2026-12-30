using System.Net;
using System.Net.Sockets;
using DiTunnel.Platform.Windows;

namespace DiTunnel.Infrastructure.Xray.Tests;

[Collection("Xray runtime")]
public sealed class ProbeLifecycleTests
{
    [Fact]
    public async Task WfpSlotCannotBeReplacedUntilPreviousProbeHasRemovedItsFilter()
    {
        var gate = new AsyncProbeLeaseGate();
        var installed = 0;
        var removalFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await gate.AcquireAsync(() => { installed = 1; return Task.CompletedTask; },
            async () => { await removalFinished.Task; installed = 0; }, default);
        var pending = gate.AcquireAsync(() => { Assert.Equal(0, installed); installed = 2; return Task.CompletedTask; },
            () => { installed = 0; return ValueTask.CompletedTask; }, default);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, installed);
        var disposing = first.DisposeAsync().AsTask();
        Assert.False(pending.IsCompleted);
        removalFinished.SetResult();
        await disposing;
        await using var second = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        await first.DisposeAsync();
        Assert.Equal(2, installed);
    }

    [Fact]
    public async Task CancelledWaitAndFailedInstallDoNotLeakProbeSlot()
    {
        var gate = new AsyncProbeLeaseGate();
        var first = await gate.AcquireAsync(() => Task.CompletedTask, () => ValueTask.CompletedTask, default);
        using var cancellation = new CancellationTokenSource();
        var pending = gate.AcquireAsync(() => throw new Exception("Should not install"), () => ValueTask.CompletedTask, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await first.DisposeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.AcquireAsync(() => throw new InvalidOperationException(), () => ValueTask.CompletedTask, default));
        await using var recovered = await gate.AcquireAsync(() => Task.CompletedTask, () => ValueTask.CompletedTask, default).WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ActualXrayProbeStartsWithUdpPortOccupiedAndRejectsUdpAssociate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var runtime = XrayTestRuntime.Find();
        // Windows can assign UDP an ephemeral port reserved/excluded for TCP. Reserve
        // a usable TCP number first, then hold its UDP counterpart for the conflict test.
        using var udp = ReserveUdpWithUsableTcpPort();
        var port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        var path = Path.Combine(Path.GetTempPath(), "xray-loopback-test-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var configuration = XrayProfileConverter.Convert(new("Synthetic", "VLESS", "vless://11111111-1111-4111-8111-111111111111@127.0.0.1:443?security=none"));
            var credentials = ProbeSocksCredentials.Create();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = deadline.Token;
            await File.WriteAllTextAsync(path, configuration.Build("127.0.0.1", false, port, enableSocksUdp: false, proxyCredentials: credentials), token);
            await using var manager = new XrayProcessManager(new XrayOptions
            { ExecutablePath = runtime, WorkingDirectory = Path.GetDirectoryName(runtime)!, ValidateConfigurationBeforeStart = false, ShutdownTimeout = TimeSpan.FromMilliseconds(100) });
            await manager.StartAsync(path, token);
            await SocksTcpProbe.WaitForListenerAsync(port, credentials, () => manager.IsRunning, token);
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            using var stream = client.GetStream();
            await credentials.AuthenticateAsync(stream, token);
            // SOCKS5 UDP ASSOCIATE for an unspecified client address and port.
            await stream.WriteAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
            var response = new byte[10];
            await stream.ReadExactlyAsync(response, token);
            Assert.Equal(new byte[] { 5, 7 }, response[..2]);
        }
        finally { File.Delete(path); }
    }
    private static UdpClient ReserveUdpWithUsableTcpPort()
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            // Sequential ephemeral allocations can all land in a large UDP-only
            // exclusion range on Windows (Hyper-V/WSL). Try unrelated explicit
            // loopback port numbers if the first 32 ephemeral selections fail.
            using var tcp = new TcpListener(IPAddress.Loopback, attempt < 32 ? 0 : Random.Shared.Next(20000, 45000));
            var udp = new UdpClient(AddressFamily.InterNetwork);
            try
            {
                tcp.Start();
                udp.Client.Bind(tcp.LocalEndpoint);
                return udp;
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.AccessDenied or SocketError.AddressAlreadyInUse)
            {
                udp.Dispose();
            }
            catch
            {
                udp.Dispose();
                throw;
            }
        }
        throw new InvalidOperationException("No common loopback TCP/UDP test port is available.");
    }
}
