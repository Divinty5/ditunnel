using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

// One instance per native session, containing only counters. No addresses, file
// descriptors, credentials or exception messages are retained in diagnostics.
internal sealed class AndroidSocketBindingTracker(Func<int, bool>? protect, Func<int, bool> bind)
{
    private int protectionAttempts, protectionFailures, bindingAttempts, bindingFailures;

    internal bool ProtectFd(long descriptor)
    {
        var valid = descriptor is >= 0 and <= int.MaxValue;
        if (protect is not null)
        {
            Interlocked.Increment(ref protectionAttempts);
            try
            {
                if (!valid || !protect((int)descriptor))
                { Interlocked.Increment(ref protectionFailures); return false; }
            }
            catch { Interlocked.Increment(ref protectionFailures); return false; }
        }
        Interlocked.Increment(ref bindingAttempts);
        try
        {
            if (valid && bind((int)descriptor)) return true;
        }
        catch { }
        Interlocked.Increment(ref bindingFailures);
        return false;
    }

    internal ProbeSocketDiagnostics Snapshot() => new(Volatile.Read(ref protectionAttempts), Volatile.Read(ref protectionFailures),
        Volatile.Read(ref bindingAttempts), Volatile.Read(ref bindingFailures));
}
