using System.Net;
using System.Security.Authentication;
using System.Text.Json;
using DiTunnel.Core;
using DiTunnel.Core.Connection;

namespace DiTunnel.Core.Tests;

public sealed class ProfileTransportEvidenceTests
{
    private sealed class Handler(bool forwards, bool tlsWorks) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Scheme == "http")
                return forwards ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent))
                    : Task.FromException<HttpResponseMessage>(new IOException("Synthetic closed stream"));
            return tlsWorks ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))
                : Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.SecureConnectionError,
                    "Synthetic TLS failure", new AuthenticationException("Synthetic handshake failure")));
        }
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public async Task HttpForwardingAndInnerTlsFailureHaveSeparateReportFields(string platform)
    {
        using var http = new HttpClient(new Handler(forwards: true, tlsWorks: false));
        var result = await ProbePolicy.CheckProfileHttpClientAsync(http, default, platform);
        Assert.Null(result.Milliseconds);
        Assert.False(result.Diagnostics!.ProfileConfirmed);
        Assert.True(result.Diagnostics.TransportConfirmed);
        Assert.Equal("Ошибка TLS", result.Message);
        Assert.Equal("TLS", result.Diagnostics.Stage);
        Assert.Equal("Tls", result.Diagnostics.ErrorType);
        Assert.Contains("Работа профиля подтверждена: нет\nПередача через профиль подтверждена: да", result.Diagnostics.ToDisplayString());
        Assert.Contains("HTTP через профиль: None", result.Diagnostics.Attempts);
        var serialized = JsonSerializer.Serialize(result, DiTunnelJsonContext.Default.ServerProbeResult);
        Assert.Equal(result, JsonSerializer.Deserialize(serialized, DiTunnelJsonContext.Default.ServerProbeResult));
    }

    [Fact]
    public async Task FailedForwardingAfterAnEarlierSuccessCannotReuseItsEvidence()
    {
        using var working = new HttpClient(new Handler(forwards: true, tlsWorks: true));
        var success = await ProbePolicy.CheckProfileHttpClientAsync(working, default);
        Assert.True(success.Diagnostics!.ProfileConfirmed);
        Assert.True(success.Diagnostics.TransportConfirmed);
        using var broken = new HttpClient(new Handler(forwards: false, tlsWorks: false));
        var failure = await ProbePolicy.CheckProfileHttpClientAsync(broken, default);
        Assert.False(failure.Diagnostics!.ProfileConfirmed);
        Assert.False(failure.Diagnostics.TransportConfirmed);
        Assert.Equal("Tls", failure.Diagnostics.ErrorType);
        Assert.Contains("HTTP через профиль: Connection", failure.Diagnostics.Attempts);
        Assert.DoesNotContain("HTTP через профиль: None", failure.Diagnostics.Attempts);
    }

    [Fact]
    public async Task SuccessfulHttpsIsItselfForwardingEvidenceEvenIfPortEightyIsBlocked()
    {
        using var http = new HttpClient(new Handler(forwards: false, tlsWorks: true));
        var result = await ProbePolicy.CheckProfileHttpClientAsync(http, default);
        Assert.True(result.Diagnostics!.ProfileConfirmed);
        Assert.True(result.Diagnostics.TransportConfirmed);
    }

    private sealed class BlockedHandler : HttpMessageHandler
    {
        private int started;
        private int closed;
        public int Closed => Volatile.Read(ref closed);
        public TaskCompletionSource BothStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Interlocked.Increment(ref started) == 2) BothStarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new(HttpStatusCode.OK); }
            finally { Interlocked.Increment(ref closed); }
        }
    }

    [Fact]
    public async Task CancellationDrainsBothTheTransportAndHttpsRequests()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new BlockedHandler();
        using var http = new HttpClient(handler);
        var checking = ProbePolicy.CheckProfileHttpClientAsync(http, cancellation.Token);
        await handler.BothStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checking);
        Assert.Equal(2, handler.Closed); // HTTP evidence plus primary HTTPS; fallback never starts.
    }
}
