namespace DiTunnel.Platform.Android;

// Re-evaluate the limit before each native runtime. A lowered limit drains
// existing work; a slot is held until the helper has been completely released.
internal sealed class AdaptiveProbeGate(int maximum)
{
    private readonly object sync = new();
    private TaskCompletionSource changed = NewSignal();
    private int running;
    internal int Running { get { lock (sync) return running; } }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal async Task<T> RunAsync<T>(Func<int> readLimit, Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var limit = Math.Clamp(readLimit(), 1, maximum);
            Task wait;
            lock (sync)
            {
                if (running < limit) { running++; break; }
                wait = changed.Task;
            }
            try { await wait.WaitAsync(TimeSpan.FromMilliseconds(500), token); }
            catch (TimeoutException) { }
        }
        try { token.ThrowIfCancellationRequested(); return await operation(token); }
        finally
        {
            lock (sync)
            {
                running--;
                var previous = changed;
                changed = NewSignal();
                previous.TrySetResult();
            }
        }
    }
}
