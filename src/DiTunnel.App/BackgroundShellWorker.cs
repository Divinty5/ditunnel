using System.Diagnostics;

namespace DiTunnel.App;

/// <summary>One non-UI shell worker, with coalesced requests and serialized cleanup.</summary>
internal sealed class BackgroundShellWorker
{
    private readonly SemaphoreSlim pending = new(0, 1);
    private readonly CancellationTokenSource lifetime = new();
    private int stopped;
    internal Task Completion { get; }

    internal BackgroundShellWorker(Func<CancellationToken, Task> step, Action cleanup, TimeSpan interval)
    {
        Completion = Task.Run(async () =>
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    try { await step(lifetime.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
                    catch (Exception error) { Trace.TraceWarning("Shell worker: {0}", error.Message); }
                    await pending.WaitAsync(interval, lifetime.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally
            {
                try { cleanup(); }
                catch (Exception error) { Trace.TraceWarning("Shell worker cleanup: {0}", error.Message); }
            }
        });
    }

    internal void Signal()
    {
        if (Volatile.Read(ref stopped) != 0) return;
        try { pending.Release(); }
        catch (SemaphoreFullException) { } // A single outstanding refresh is enough.
    }

    internal void Stop()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        _ = lifetime.CancelAsync();
    }
}
