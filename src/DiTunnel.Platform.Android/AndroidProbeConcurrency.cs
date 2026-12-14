using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

internal static class AndroidProbeConcurrency
{
    internal static int Select(long totalBytes, long availableBytes, bool lowMemory) =>
        lowMemory || totalBytes < 4L * 1024 * 1024 * 1024 || availableBytes < 1024L * 1024 * 1024 ? 1
        : totalBytes >= 6L * 1024 * 1024 * 1024 && availableBytes >= 2L * 1024 * 1024 * 1024 ? 5 : 2;

    internal static DateTimeOffset SerialUntil(IEnumerable<AppExitHistoryEntry> history)
    {
        var until = DateTimeOffset.MinValue;
        foreach (var entry in history)
        {
            var exit = entry.Exit;
            if (!AppExitHistory.RequiresConservativeProbes(exit) && !IsProbeLinkageCrash(entry)) continue;
            if (exit.Timestamp.AddDays(1) > until) until = exit.Timestamp.AddDays(1);
        }
        return until;
    }

    private static bool IsProbeLinkageCrash(AppExitHistoryEntry entry)
    {
        if (entry.Exit is not { Platform: "Android", ProcessRole: "Main", ReasonCode: 4 or -1,
                ExceptionType: "Java.Lang.LinkageError" } || entry.Run is not { } run) return false;
        // The last operation may already be a timeout or cancellation when a late callback arrives.
        var last = run.Events.LastOrDefault(e => e.Kind is AppDiagnosticEventKind.ProbeStarted
            or AppDiagnosticEventKind.ProbeFinished or AppDiagnosticEventKind.ProbeBatchFinished
            or AppDiagnosticEventKind.VpnStateChanged or AppDiagnosticEventKind.ProbeBatchStarted);
        return last is { Kind: AppDiagnosticEventKind.ProbeStarted or AppDiagnosticEventKind.ProbeFinished
                or AppDiagnosticEventKind.ProbeBatchFinished }
            && (entry.Exit.Timestamp - last.Timestamp).TotalSeconds is >= 0 and <= 30;
    }

    internal static string ExitReason(int reason) => DiTunnel.Core.Connection.AppExitDiagnostics.ReasonName(reason);

    // Binder death and a reply already in the main looper can arrive out of order.
    internal static async Task FailAfterPendingReplyAsync<T>(TaskCompletionSource<T> result, Exception error, Task grace)
    {
        await grace;
        result.TrySetException(error);
    }
}
