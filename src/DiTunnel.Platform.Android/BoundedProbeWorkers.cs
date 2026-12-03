using System.Collections.Concurrent;

namespace DiTunnel.Platform.Android;

// A slot remains occupied through process cleanup, including cancellation.
internal sealed class BoundedProbeWorkers<T>(IReadOnlyList<T> workers)
{
    private readonly ConcurrentQueue<T> idle = new(workers);
    private readonly SemaphoreSlim available = new(workers.Count, workers.Count);

    internal async Task<TResult> RunAsync<TResult>(Func<T, CancellationToken, Task<TResult>> run, CancellationToken token)
    {
        await available.WaitAsync(token);
        if (!idle.TryDequeue(out var worker))
        {
            available.Release();
            throw new InvalidOperationException("Probe worker was unavailable.");
        }
        try { return await run(worker, token); }
        finally { idle.Enqueue(worker); available.Release(); }
    }
}
