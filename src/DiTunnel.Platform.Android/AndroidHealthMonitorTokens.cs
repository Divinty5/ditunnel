namespace DiTunnel.Platform.Android;

// Service broadcasts and ConnectivityManager callbacks run on different threads.
// Only the thread that detaches a source may cancel/dispose it. Invoke cancellation
// callbacks outside the lock, since they may re-enter the VPN engine.
internal sealed class AndroidHealthMonitorTokens
{
    private readonly object gate = new();
    private CancellationTokenSource? health;
    private CancellationTokenSource? evaluation;

    internal CancellationToken Start(CancellationToken lifetime) =>
        Replace(CancellationTokenSource.CreateLinkedTokenSource(lifetime));

    internal void Stop() => Replace(null);

    private CancellationToken Replace(CancellationTokenSource? next)
    {
        var token = next?.Token ?? default;
        CancellationTokenSource? oldHealth, oldEvaluation;
        lock (gate)
        {
            oldHealth = health;
            oldEvaluation = evaluation;
            health = next;
            evaluation = null;
        }
        Cancel(oldEvaluation);
        Cancel(oldHealth);
        return token;
    }

    internal CancellationToken? ScheduleEvaluation()
    {
        CancellationTokenSource? previous;
        CancellationToken token;
        lock (gate)
        {
            if (health is null || health.IsCancellationRequested) return null;
            previous = evaluation;
            evaluation = CancellationTokenSource.CreateLinkedTokenSource(health.Token);
            token = evaluation.Token;
        }
        Cancel(previous);
        return token;
    }

    private static void Cancel(CancellationTokenSource? source)
    {
        if (source is null) return;
        using (source) source.Cancel();
    }
}
