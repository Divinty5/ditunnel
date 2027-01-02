namespace DiTunnel.Platform.Windows;

// Releasing a slot transfers ownership before disposing it. A reader or writer
// finishing on an obsolete pipe must not dispose a newly acquired pipe.
internal static class NetworkResourceOwnership
{
    internal static void Release<T>(ref T? slot) where T : class, IDisposable
        => Interlocked.Exchange(ref slot, null)?.Dispose();

    internal static void Release<T>(ref T? slot, T expected) where T : class, IDisposable
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref slot, null, expected), expected))
            expected.Dispose();
    }
}
