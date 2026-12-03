using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

internal sealed class AndroidConnectionAttemptsExhaustedException : ProbeFailureException
{
    internal AndroidConnectionAttemptsExhaustedException(Exception lastError)
        : base((lastError as ProbeFailureException)?.Stage ?? "Подключение к серверу", ProbePolicy.Classify(lastError),
            "Не удалось подключиться после 10 попыток. Повторите подключение вручную.")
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

    internal static bool CanRetry(Exception error) => ProbePolicy.Classify(error) is
        "Timeout" or "Connection" or "Tls" or "Dns" or "Offline" or "ControlService" or "Runtime" or "ServiceStopped";

    internal static async Task RunAsync(Func<int, CancellationToken, Task> connect,
        Func<ReconnectSchedule, Exception?, CancellationToken, Task> prepare,
        CancellationToken token)
    {
        Exception? lastError = null;
        var consecutiveCoreFailures = 0;
        for (var failed = 0; ; failed++)
        {
            token.ThrowIfCancellationRequested();
            var schedule = ReconnectSchedule.CreateForActiveTunnel(failed);
            if (schedule is null) throw new AndroidConnectionAttemptsExhaustedException(lastError!);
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
                // same local startup failure ten times does not test the network.
                if (consecutiveCoreFailures >= 2) throw;
                lastError = error;
            }
        }
    }
}

internal sealed class AndroidConnectionAttemptHistory
{
    private readonly SortedDictionary<int, string> attempts = [];
    internal ServerProbeResult Record(ServerProbeResult result, int attempt)
    {
        if (result.Diagnostics is not { } diagnostics) return result;
        attempts[attempt] = diagnostics.AttemptLine(attempt);
        return result with { Diagnostics = diagnostics with { Connection = new(attempt, 10, string.Join("\n", attempts.Values)) } };
    }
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
