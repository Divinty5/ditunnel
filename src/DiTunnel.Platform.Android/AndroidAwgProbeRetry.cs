using System.Diagnostics;
using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

internal static class AndroidAwgProbeRetry
{
    internal static bool CanRetry(ServerProbeResult result) => !result.IsDeferred && result.Milliseconds is null
        && result.Diagnostics is { Stage: "Handshake AWG", ErrorType: "Timeout", AwgHandshake.Transport: { SentPackets: > 0, ReceivedPackets: 0, SendErrors: 0 } };

    // Each callback owns and completely releases its helper before returning.
    // Keep this serial and bounded: no session cache and no parallel AWG devices.
    internal static async Task<ServerProbeResult> RunAsync(Func<CancellationToken, Task<ServerProbeResult>> probe,
        CancellationToken token, Func<CancellationToken, Task>? pause = null)
    {
        var watch = Stopwatch.StartNew();
        var first = await probe(token);
        token.ThrowIfCancellationRequested();
        if (!CanRetry(first)) return first;
        await (pause?.Invoke(token) ?? Task.Delay(500, token));
        token.ThrowIfCancellationRequested();
        var second = await probe(token);
        token.ThrowIfCancellationRequested();
        if (second.Diagnostics is not { } details) return second;
        var history = first.Diagnostics!.AttemptLine(1) + "\n" + details.AttemptLine(2);
        return second with { Diagnostics = details with
        {
            DurationMilliseconds = watch.Elapsed.TotalMilliseconds,
            Check = new(2, 2, history)
        } };
    }
}
