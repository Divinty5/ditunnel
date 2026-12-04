using System.Diagnostics;
using System.Text.Json;
using DiTunnel.Core.Connection;

namespace DiTunnel.Infrastructure.Xray;

public static class DesktopAwgDiagnostics
{
    public static ProbeHandshakeDiagnostics? Read(string readyPath, int pid)
    {
        try
        {
            var path = readyPath + ".status";
            if (!File.Exists(path) || new FileInfo(path).Length > 1024) return null;
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = json.RootElement;
            if (root.GetProperty("version").GetInt32() != 1 || root.GetProperty("pid").GetInt32() != pid) return null;
            long Number(string key) => Math.Clamp(root.GetProperty(key).GetInt64(), 0, 1L << 50);
            return new(root.GetProperty("confirmed").GetBoolean(), Math.Min(Number("milliseconds"), 86400000),
                new(Number("sent"), Number("received"), Number("errors"), Math.Min(Number("renewals"), 2)));
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException) { return null; }
    }
    public static async Task<ProbeHandshakeDiagnostics> WaitAsync(string readyPath, int pid, Func<bool> running, string platform, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        ProbeHandshakeDiagnostics? state = null;
        while (watch.Elapsed < TimeSpan.FromSeconds(18))
        {
            token.ThrowIfCancellationRequested();
            state = Read(readyPath, pid);
            if (state?.Confirmed == true) return state;
            if (!running()) throw new ProbeFailureException("AmneziaWG", "Runtime");
            await Task.Delay(100, token).ConfigureAwait(false);
        }
        var result = ProbePolicy.Failure(new TimeoutException(), "Handshake AWG", "HTTPS", watch.Elapsed.TotalMilliseconds, platform);
        throw new ProbeFailureException("Handshake AWG", "Timeout") { Diagnostics = result.Diagnostics! with { AwgHandshake = state is null ? new(false, watch.Elapsed.TotalMilliseconds) : state with { Milliseconds = watch.Elapsed.TotalMilliseconds } } };
    }
    // The fallback belongs to this same live helper and operation, never a previous
    // profile/session. A later unreadable sidecar must not erase the proof returned
    // by WaitAsync. Keep current HTTP/TLS outcomes and newer counters unchanged.
    public static ServerProbeResult Attach(ServerProbeResult result, ProbeHandshakeDiagnostics? handshake,
        ProbeHandshakeDiagnostics? confirmedAtStart = null) =>
        result.Diagnostics is { } diagnostic ? result with
        {
            Diagnostics = diagnostic with { AwgHandshake = handshake ?? diagnostic.AwgHandshake ?? confirmedAtStart }
        } : result;
}
