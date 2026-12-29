using System.Text.Json;
using DiTunnel.Core.Connection;
using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class AndroidXraySessionTests
{
    private const string Success = """{"success":true}""";

    private static LibXrayInvocation Runtime(Func<string, string> invoke) => new(request =>
    {
        using var json = JsonDocument.Parse(request);
        var method = json.RootElement.GetProperty("method").GetString()!;
        return method == "xrayVersion" ? Success : invoke(method);
    });

    [Fact]
    public async Task CancellationDuringNativeStartWaitsForReturnThenStopsExactlyOnce()
    {
        using var cancellation = new CancellationTokenSource();
        var events = new List<string>();
        var runtime = Runtime(method =>
        {
            events.Add(method);
            if (method == "runXray")
            {
                cancellation.Cancel();
                events.Add("return");
            }
            return Success;
        });
        var session = new AndroidXraySession(runtime, () => events.Add("reset"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.StartAsync(() => events.Add("dns"), "{}", cancellation.Token));
        await session.DisposeAsync();
        Assert.True(session.StopSucceeded);
        Assert.True(session.CleanupSucceeded);
        Assert.Equal(["dns", "runXray", "return", "stopXray", "reset"], events);
    }

    [Fact]
    public async Task PartialDnsSetupIsResetWithoutStartingOrStoppingXray()
    {
        var events = new List<string>();
        await using var session = new AndroidXraySession(Runtime(method => { events.Add(method); return Success; }),
            () => events.Add("reset"));
        await Assert.ThrowsAsync<IOException>(() => session.StartAsync(() => throw new IOException(), "{}", default));
        Assert.Null(session.StopSucceeded);
        Assert.Equal(["reset"], events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopFailureStillResetsDnsAndPreservesOriginalStartupResult(bool reject)
    {
        var events = new List<string>();
        var runtime = Runtime(method =>
        {
            events.Add(method);
            if (method == "stopXray") throw new IOException();
            return reject ? """{"success":false,"error":"invalid configuration"}""" : Success;
        });
        var session = new AndroidXraySession(runtime, () => events.Add("reset"));
        Task Start() => session.StartAsync(() => events.Add("dns"), "{}", default);
        if (reject) await Assert.ThrowsAsync<XrayStartupException>(Start);
        else await Start();
        await session.DisposeAsync();
        await session.DisposeAsync();
        Assert.False(session.StopSucceeded);
        Assert.False(session.CleanupSucceeded);
        Assert.Equal(["dns", "runXray", "stopXray", "reset"], events);
    }
    [Fact]
    public async Task FailedDnsResetRequiresProcessRetirement()
    {
        var session = new AndroidXraySession(Runtime(_ => Success), () => throw new IOException());
        await session.StartAsync(() => { }, "{}", default);
        await session.DisposeAsync();
        Assert.True(session.StopSucceeded);
        Assert.False(session.CleanupSucceeded);
    }
}
