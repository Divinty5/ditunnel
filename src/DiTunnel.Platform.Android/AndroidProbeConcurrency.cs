namespace DiTunnel.Platform.Android;

internal static class AndroidProbeConcurrency
{
    internal static int Select(long totalBytes, long availableBytes, bool lowMemory) =>
        lowMemory || totalBytes < 4L * 1024 * 1024 * 1024 || availableBytes < 1024L * 1024 * 1024 ? 1
        : totalBytes >= 6L * 1024 * 1024 * 1024 && availableBytes >= 2L * 1024 * 1024 * 1024 ? 5 : 2;

    internal static string ExitReason(int reason) => DiTunnel.Core.Connection.AppExitDiagnostics.ReasonName(reason);

    // Binder death and a reply already in the main looper can arrive out of order.
    internal static async Task FailAfterPendingReplyAsync<T>(TaskCompletionSource<T> result, Exception error, Task grace)
    {
        await grace;
        result.TrySetException(error);
    }
}
