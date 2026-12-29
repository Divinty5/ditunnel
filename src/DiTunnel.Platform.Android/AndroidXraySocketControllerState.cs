namespace DiTunnel.Platform.Android;

// The native dialer/listener registries are append-only for the process.
// Keep one Java bridge for the process and one tracker for the current lease.
// Closing waits for an in-flight managed callback; stale owners cannot clear
// a newer lease. If native cleanup/registration fails, require process retirement.
internal sealed class AndroidXraySocketControllerState
{
    private readonly object gate = new();
    private AndroidSocketBindingTracker? active;
    private bool registered, poisoned;

    internal AndroidSocketBindingTracker Open(Func<int, bool> protect, Func<int, bool> bind,
        Action registerDialer, Action registerListener)
    {
        lock (gate)
        {
            if (poisoned || active is not null)
                throw new InvalidOperationException("Android Xray runtime requires a fresh VPN process.");
            var tracker = new AndroidSocketBindingTracker(protect, bind);
            if (!registered)
            {
                // A failed native registration may have already appended the callback.
                // Never retry it within this process.
                try { registerDialer(); registerListener(); registered = true; }
                catch { poisoned = true; throw; }
            }
            active = tracker;
            return tracker;
        }
    }

    internal bool ProtectFd(long descriptor)
    {
        lock (gate) return active?.ProtectFd(descriptor) == true;
    }

    internal void Close(AndroidSocketBindingTracker tracker, bool stopped)
    {
        lock (gate)
        {
            if (!ReferenceEquals(active, tracker)) return;
            active = null;
            if (!stopped) poisoned = true;
        }
    }
}
