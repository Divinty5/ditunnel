namespace DiTunnel.Core.Connection;

public sealed class ConnectionAttemptsExhaustedException : ProbeFailureException
{
    public ConnectionAttemptsExhaustedException(Exception lastError)
        : base((lastError as ProbeFailureException)?.Stage ?? "Подключение к серверу", ProbePolicy.Classify(lastError),
            $"Не удалось подключиться после {ConnectionAttempts.MaximumAttempts} попыток. Повторите подключение вручную.")
    {
        LastError = lastError;
        Diagnostics = (lastError as ProbeFailureException)?.Diagnostics;
    }
    public Exception LastError { get; }
}

// Used by initial connections, switches and background recovery. Only a verified
// tunnel may complete an attempt; merely starting the native service is not enough.
public static class ConnectionAttempts
{
    public const int MaximumAttempts = 3;

    public static bool IsVerified(ServerProbeResult result) =>
        result.Milliseconds is not null && result.Diagnostics?.ProfileConfirmed == true;

    public static void RequireVerified(ServerProbeResult result)
    {
        if (IsVerified(result)) return;
        if (result.Diagnostics is null)
            result = ProbePolicy.Failure(new ProbeFailureException("HTTPS", "Connection"), "HTTPS", "HTTPS", 0);
        throw new ProbeFailureException(result.Diagnostics!.Stage, result.Diagnostics.ErrorType) { Diagnostics = result.Diagnostics };
    }

    public static bool CanRetry(Exception error) => ProbePolicy.Classify(error) is
        "Timeout" or "Connection" or "Tls" or "Dns" or "Offline" or "ControlService" or "Runtime" or "ServiceStopped";

    public static async Task RunAsync(Func<int, CancellationToken, Task> connect,
        Func<ReconnectSchedule, Exception?, CancellationToken, Task> prepare,
        CancellationToken token)
    {
        Exception? lastError = null;
        var consecutiveCoreFailures = 0;
        for (var failed = 0; ; failed++)
        {
            token.ThrowIfCancellationRequested();
            var schedule = ReconnectSchedule.CreateForActiveTunnel(failed);
            if (schedule is null) throw new ConnectionAttemptsExhaustedException(lastError!);
            await prepare(schedule, lastError, token);
            token.ThrowIfCancellationRequested();
            try
            {
                await connect(schedule.Attempt, token);
                token.ThrowIfCancellationRequested();
                return;
            }
            catch (Exception error)
            {
                token.ThrowIfCancellationRequested();
                if (!CanRetry(error)) throw;
                consecutiveCoreFailures = error is ProbeFailureException { Stage: "Xray", ErrorType: "Runtime" }
                    ? consecutiveCoreFailures + 1 : 0;
                // A fresh process is already used for each attempt. Repeating the
                // same local startup failure repeatedly does not test the network.
                if (consecutiveCoreFailures >= 2) throw;
                lastError = error;
            }
        }
    }
}

public sealed class ConnectionAttemptHistory
{
    private readonly SortedDictionary<int, string> attempts = [];
    public ServerProbeResult Record(ServerProbeResult result, int attempt)
    {
        if (result.Diagnostics is not { } diagnostics) return result;
        attempts[attempt] = diagnostics.AttemptLine(attempt);
        return result with { Diagnostics = diagnostics with { Connection = new(attempt, ConnectionAttempts.MaximumAttempts, string.Join("\n", attempts.Values)) } };
    }
}
