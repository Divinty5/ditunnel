namespace DiTunnel.Core.Connection;

public static class ProbeAttempts
{
    public static async Task<ServerProbeResult> RunAwgAsync(Func<CancellationToken, Task<ServerProbeResult>> probe, CancellationToken token)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var first = await probe(token);
        if (first.Diagnostics is not { Stage: "Handshake AWG", ErrorType: "Timeout", AwgHandshake.Transport: { ReceivedPackets: 0, SentPackets: > 0, SendErrors: 0 } }) return first;
        token.ThrowIfCancellationRequested();
        var second = await probe(token);
        token.ThrowIfCancellationRequested();
        return second.Diagnostics is not { } diagnostic ? second : second with { Diagnostics = diagnostic with {
            DurationMilliseconds = started.Elapsed.TotalMilliseconds,
            Check = new(2, 2, first.Diagnostics.AttemptLine(1) + "\n" + diagnostic.AttemptLine(2)) } };
    }
}
