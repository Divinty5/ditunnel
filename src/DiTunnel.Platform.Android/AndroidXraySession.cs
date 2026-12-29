namespace DiTunnel.Platform.Android;

// One VPN startup, serialized by DiTunnelVpnService.lifecycle. A native call can
// change process-wide state even if it subsequently throws or returns an error.
internal sealed class AndroidXraySession(LibXrayInvocation runtime, Action resetDns) : IAsyncDisposable
{
    private bool dnsAttempted;
    private bool runAttempted;
    internal bool? StopSucceeded { get; private set; }
    internal bool CleanupSucceeded { get; private set; } = true;

    internal async Task StartAsync(Action configureDns, string configuration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            dnsAttempted = true;
            configureDns();
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                runAttempted = true;
                runtime.Run(configuration);
            }, token).ConfigureAwait(false);
            // Cancellation cannot interrupt Go. Wait for Run to return before Stop.
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!dnsAttempted) return;
        dnsAttempted = false;
        // Never block the Android main looper on native shutdown. The isolated
        // process remains the final fallback if either cleanup call fails.
        await Task.Run(() =>
        {
            if (runAttempted)
                try { StopSucceeded = runtime.Stop(); } catch { StopSucceeded = false; }
            try { resetDns(); } catch { CleanupSucceeded = false; }
            if (StopSucceeded == false) CleanupSucceeded = false;
        }).ConfigureAwait(false);
    }
}
