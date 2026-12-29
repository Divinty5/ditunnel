using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

internal sealed class AndroidConnectionAttemptsExhaustedException : ProbeFailureException
{
    internal AndroidConnectionAttemptsExhaustedException(Exception lastError)
        : base((lastError as ProbeFailureException)?.Stage ?? "Подключение к серверу", ProbePolicy.Classify(lastError),
            $"Не удалось подключиться после {ConnectionAttempts.MaximumAttempts} попыток. Повторите подключение вручную.")
    {
        LastError = lastError;
        Diagnostics = (lastError as ProbeFailureException)?.Diagnostics;
    }
    internal Exception LastError { get; }
}

// Used by initial connections, switches and background recovery. Only a verified
// tunnel may complete an attempt; merely starting the native service is not enough.
internal static class AndroidConnectionAttempts
{
    internal static bool IsVerified(ServerProbeResult result) =>
        result.Milliseconds is not null && result.Diagnostics?.ProfileConfirmed == true;

    internal static void RequireVerified(ServerProbeResult result)
    {
        if (IsVerified(result)) return;
        if (result.Diagnostics is null)
            result = ProbePolicy.Failure(new ProbeFailureException("HTTPS", "Connection"), "HTTPS", "HTTPS", 0);
        throw new AndroidVpnStartupException(result.Message, result, result.Diagnostics!);
    }

    internal static bool CanRetry(Exception error) => ConnectionAttempts.CanRetry(error);
    internal static async Task RunAsync(Func<int, CancellationToken, Task> connect,
        Func<ReconnectSchedule, Exception?, CancellationToken, Task> prepare, CancellationToken token)
    {
        try { await ConnectionAttempts.RunAsync(connect, prepare, token); }
        catch (ConnectionAttemptsExhaustedException error) { throw new AndroidConnectionAttemptsExhaustedException(error.LastError); }
    }

}

// One serialized retry loop. Cancellation during backoff must not launch
// another :vpn process just to STOP an already acknowledged shutdown.
// Any uncertainty or a new START keeps the normal cleanup path enabled.
internal sealed class AndroidAttemptCleanup(Func<Task<bool>> stop)
{
    private bool confirmed;
    internal void Starting() => confirmed = false;
    internal async Task StopAsync()
    {
        if (!confirmed) confirmed = await stop();
    }
}

internal sealed class AndroidConnectionAttemptHistory
{
    private readonly ConnectionAttemptHistory shared = new();
    internal ServerProbeResult Record(ServerProbeResult result, int attempt) => shared.Record(result, attempt);

}

internal sealed class AndroidTunnelHealth
{
    internal int Failures { get; private set; }
    internal bool Observe(ServerProbeResult result)
    {
        if (AndroidConnectionAttempts.IsVerified(result) || result.Diagnostics?.ErrorType == "Offline")
        {
            Failures = 0;
            return false;
        }
        Failures++;
        return Failures >= 2;
    }
}
