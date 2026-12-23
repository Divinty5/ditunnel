using Avalonia.Threading;
using DiTunnel.Core.Connection;

namespace DiTunnel.App;

// The UI only acknowledges a single pending heartbeat. All timing and diagnostic
// recording takes place on a worker, so a blocked dispatcher can still be reported.
internal sealed class UiResponsivenessMonitor : IDisposable
{
    private readonly UiHeartbeat heartbeat = new();
    private Timer? timer;
    private int ticking;
    private long acknowledged;
    private long responseTime;
    private bool disposed;

    internal void Start()
    {
        if (disposed || timer is not null) return;
        timer = new Timer(_ => Tick(), null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref ticking, 1) != 0) return;
        try
        {
            var now = Environment.TickCount64;
            var reply = Volatile.Read(ref acknowledged);
            var result = heartbeat.Check(now, reply, Volatile.Read(ref responseTime));
            if (result.Event is { } kind)
                AppDiagnosticEvents.Record(new(DateTimeOffset.UtcNow, kind, Stage: "UI", DurationMilliseconds: result.Duration));
            if (result.Send is { } id)
                Dispatcher.UIThread.Post(() =>
                {
                    Volatile.Write(ref responseTime, Environment.TickCount64);
                    Volatile.Write(ref acknowledged, id);
                });
        }
        catch { /* Diagnostics must not interrupt the application. */ }
        finally { Volatile.Write(ref ticking, 0); }
    }

    public void Dispose()
    {
        disposed = true;
        timer?.Dispose();
    }
}

internal sealed class UiHeartbeat
{
    private long next, pending, sent, lastCheck;
    private bool detected;

    internal (long? Send, AppDiagnosticEventKind? Event, long Duration) Check(long now, long acknowledged, long responseTime)
    {
        // If the watchdog itself was paused (sleep, debugger, system-wide stall),
        // do not attribute that missing time to the UI dispatcher.
        if (pending != 0 && lastCheck != 0 && now - lastCheck > 4000)
            sent += now - lastCheck;
        lastCheck = now;
        AppDiagnosticEventKind? kind = null;
        long duration = 0;
        if (pending != 0 && acknowledged == pending)
        {
            duration = Math.Max(0, responseTime - sent);
            if (detected) kind = AppDiagnosticEventKind.UiHangRecovered;
            else if (duration >= 5000) kind = AppDiagnosticEventKind.UiHangRecovered;
            pending = 0;
            detected = false;
        }
        if (pending == 0)
        {
            pending = ++next;
            sent = now;
            return (pending, kind, duration);
        }
        if (!detected && now - sent >= 5000)
        {
            detected = true;
            return (null, AppDiagnosticEventKind.UiHangDetected, now - sent);
        }
        return (null, null, 0);
    }
}
