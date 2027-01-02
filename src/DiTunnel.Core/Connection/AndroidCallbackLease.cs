namespace DiTunnel.Core.Connection;

// A process-wide native registration belongs to one VPN session. A late stop
// may release only its own registration. Failed cleanup requires a fresh process.
public sealed class AndroidCallbackLease<T> where T : class
{
    private readonly object gate = new();
    private T? active;
    private bool poisoned;

    public bool TryOpen(T owner, Action<T> register, Func<T, bool> cleanup)
    {
        lock (gate)
        {
            if (poisoned || active is not null)
                throw new InvalidOperationException("Android native callback requires a fresh VPN process.");
            active = owner;
            try { register(owner); return true; }
            catch
            {
                if (TryCleanup(owner, cleanup)) active = null;
                else poisoned = true;
                return false;
            }
        }
    }

    public bool Close(T? owner, Func<T, bool> cleanup)
    {
        lock (gate)
        {
            if (owner is null || !ReferenceEquals(active, owner)) return true;
            if (!TryCleanup(owner, cleanup)) { poisoned = true; return false; }
            active = null;
            return !poisoned;
        }
    }

    private static bool TryCleanup(T owner, Func<T, bool> cleanup)
    {
        try { return cleanup(owner); }
        catch { return false; }
    }
}
