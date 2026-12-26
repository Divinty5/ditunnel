namespace DiTunnel.Infrastructure.Xray;

/// <summary>Bounded shared country lookups; a canceled caller does not cancel other callers.</summary>
public sealed class ServerCountryLookupCache(int capacity = 1024, TimeProvider? timeProvider = null)
{
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> lru = new();
    private readonly object gate = new();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly int limit = Math.Max(1, capacity);

    private sealed record Entry(Lazy<Task<string?>> Lookup, LinkedListNode<string> Node, DateTimeOffset Created);

    public Task<string?> ResolveAsync(string host, Func<string, Task<string?>> lookup, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Entry entry;
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (entries.TryGetValue(host, out var existing))
            {
                var task = existing.Lookup.IsValueCreated ? existing.Lookup.Value : null;
                var valid = task is null || !task.IsCompleted ||
                    task.IsCompletedSuccessfully && now - existing.Created <
                        (task.Result is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromHours(1));
                if (valid)
                {
                    lru.Remove(existing.Node);
                    lru.AddFirst(existing.Node);
                    entry = existing;
                }
                else
                {
                    entries.Remove(host);
                    lru.Remove(existing.Node);
                    entry = Add(host, lookup, now);
                }
            }
            else entry = Add(host, lookup, now);
        }
        return entry.Lookup.Value.WaitAsync(token);
    }

    private Entry Add(string host, Func<string, Task<string?>> lookup, DateTimeOffset now)
    {
        while (entries.Count >= limit)
        {
            var oldest = lru.Last!;
            entries.Remove(oldest.Value);
            lru.RemoveLast();
        }
        var entry = new Entry(new(() => lookup(host)), lru.AddFirst(host), now);
        entries.Add(host, entry);
        return entry;
    }
}
