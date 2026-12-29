using System.Globalization;

namespace DiTunnel.Core.Connection;

public readonly record struct JourneyNetworkState(RecoveryNetworkTransport Transport, bool Validated, bool Metered, bool CaptivePortal, bool Internet);

// A local, bounded, passive journal. Android handles never leave the active map;
// only session-local ordinal numbers and capability categories are formatted.
public sealed class NetworkJourneyJournal
{
    public const int MaximumEntries = 384;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(3);
    private readonly object gate = new();
    private readonly string? path;
    private readonly Func<DateTimeOffset> now;
    private readonly Dictionary<long, (int Number, JourneyNetworkState State)> networks = [];
    private readonly Queue<Entry> recent = new();
    private readonly Queue<Entry> pending = new();
    private Task? writer;
    private int number;
    private int? bound;
    private (VpnConnectionState State, int? Attempt, string? Result)? vpnStatus;

    public NetworkJourneyJournal(string? path, Func<DateTimeOffset>? clock = null)
    {
        this.path = path;
        now = clock ?? (() => DateTimeOffset.Now);
        lock (gate) AddLocked("начало наблюдения; номера сетей локальны для этого процесса");
    }

    public void Observe(long handle, JourneyNetworkState state)
    {
        lock (gate) ObserveLocked(handle, state);
    }

    private int ObserveLocked(long handle, JourneyNetworkState state)
    {
        if (networks.TryGetValue(handle, out var previous))
        {
            if (previous.State == state) return previous.Number;
            networks[handle] = (previous.Number, state);
            AddLocked($"сеть #{previous.Number}: изменение · {Describe(state)}");
            return previous.Number;
        }
        // Unusual callback churn cannot grow the active map without bound.
        if (networks.Count >= 64) networks.Clear();
        var id = ++number;
        networks[handle] = (id, state);
        AddLocked($"сеть #{id}: появилась · {Describe(state)}");
        return id;
    }

    public void Lost(long handle)
    {
        lock (gate)
        {
            if (!networks.Remove(handle, out var previous)) return;
            AddLocked($"сеть #{previous.Number}: исчезла · {Transport(previous.State.Transport)}"
                + (networks.Count == 0 ? " · нет наблюдаемых физических сетей" : ""));
        }
    }

    public void Bound(long handle, JourneyNetworkState state)
    {
        lock (gate)
        {
            var id = ObserveLocked(handle, state);
            if (bound == id) return;
            bound = id;
            AddLocked($"VPN выбрал сеть #{id} · {Describe(state)}");
        }
    }

    public void Recovery()
    {
        lock (gate) AddLocked("VPN: запрошено восстановление после изменения физической сети");
    }

    public void Status(VpnStatus value)
    {
        var diagnostics = value.Probe?.Diagnostics;
        var attempt = diagnostics?.Connection?.Attempt;
        // Never copy native exception text, URLs, profile names or endpoints.
        var result = diagnostics?.ErrorType switch
        {
            null => null,
            "None" or "Timeout" or "Tls" or "Dns" or "Connection" or "Offline" or
            "ControlService" or "Runtime" or "ServiceStopped" or "Configuration" or "Permission" =>
                diagnostics.ErrorType,
            _ => "Other"
        };
        lock (gate)
        {
            var current = (value.State, attempt, result);
            if (vpnStatus == current) return;
            vpnStatus = current;
            var duration = diagnostics?.DurationMilliseconds;
            AddLocked($"VPN: {value.State}"
                + (attempt is { } a ? $" · попытка {a}" : "")
                + (result is not null ? $" · {result}" : "")
                + (duration is { } ms && double.IsFinite(ms) && ms >= 0 ? $" · {ms:F0} мс" : ""));
        }
    }

    private static string Transport(RecoveryNetworkTransport transport) => transport switch
    {
        RecoveryNetworkTransport.Mobile => "Mobile",
        RecoveryNetworkTransport.Wifi => "Wi-Fi",
        RecoveryNetworkTransport.Ethernet => "Ethernet",
        RecoveryNetworkTransport.Other => "другая",
        _ => "не определена"
    };
    private static string Yes(bool value) => value ? "да" : "нет";
    private static string Describe(JourneyNetworkState value) =>
        $"{Transport(value.Transport)} · INTERNET={Yes(value.Internet)} · VALIDATED={Yes(value.Validated)} · metered={Yes(value.Metered)} · captive portal={Yes(value.CaptivePortal)}";

    private void AddLocked(string message)
    {
        var item = new Entry(now(), message);
        recent.Enqueue(item);
        while (recent.Count > MaximumEntries) recent.Dequeue();
        if (path is null) return;
        pending.Enqueue(item);
        while (pending.Count > MaximumEntries) pending.Dequeue();
        // One background writer per process; no I/O on ConnectivityManager callbacks.
        writer ??= Task.Run(WriteLoopAsync);
    }

    private async Task WriteLoopAsync()
    {
        await Task.Delay(150).ConfigureAwait(false);
        while (true)
        {
            Entry[] batch;
            lock (gate)
            {
                if (pending.Count == 0) { writer = null; return; }
                batch = pending.ToArray();
                pending.Clear();
            }
            string? temp = null;
            try
            {
                var entries = Prune(Read(path), batch, now());
                temp = path + ".tmp";
                File.WriteAllLines(temp, entries.Select(FormatDisk));
                File.Move(temp, path!, overwrite: true);
            }
            catch { /* Optional diagnostics must never influence VPN. Memory copy survives. */ }
            finally { if (temp is not null) try { File.Delete(temp); } catch { } }
        }
    }

    public Task FlushAsync()
    {
        lock (gate) return writer ?? Task.CompletedTask;
    }

    private readonly record struct Entry(DateTimeOffset When, string Message);
    private static string FormatDisk(Entry item) => item.When.ToString("O", CultureInfo.InvariantCulture) + "\t" + item.Message;
    private static Entry[] Read(string? file)
    {
        try
        {
            if (file is null || !File.Exists(file) || new FileInfo(file).Length > MaximumEntries * 512L) return [];
            var entries = new List<Entry>();
            foreach (var line in File.ReadLines(file))
            {
                var tab = line.IndexOf('\t');
                if (tab > 0 && line.Length <= 400 && DateTimeOffset.TryParseExact(line[..tab], "O",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    entries.Add(new(time, line[(tab + 1)..]));
            }
            return entries.TakeLast(MaximumEntries).ToArray();
        }
        catch { return []; }
    }

    private static Entry[] Prune(IEnumerable<Entry> saved, IEnumerable<Entry> added, DateTimeOffset current) =>
        saved.Concat(added).Where(x => x.When >= current - Retention && x.When <= current.AddMinutes(5))
            .Distinct().OrderBy(x => x.When).TakeLast(MaximumEntries).ToArray();

    // Read only when the user explicitly copies the report, not on UI refresh.
    public string Report(string? servicePath = null, int maximumReportEntries = MaximumEntries * 2)
    {
        Entry[] snapshot;
        lock (gate) snapshot = recent.ToArray();
        var current = now();
        var ui = Prune(Read(path), snapshot, current).Select(x => (x, Source: "UI"));
        var service = Prune(Read(servicePath), [], current).Select(x => (x, Source: "VPN"));
        var all = ui.Concat(service).OrderBy(x => x.x.When).ToArray();
        if (all.Length == 0) return "";
        var displayed = all.TakeLast(Math.Clamp(maximumReportEntries, 1, MaximumEntries * 2)).ToArray();
        return $"Сетевой журнал Android · последние 72 ч · {all.Length} событий (до {MaximumEntries} на процесс)\n"
            + (displayed.Length < all.Length ? $"Показаны последние {displayed.Length} событий.\n" : "")
            + "UI — наблюдения приложения; VPN — наблюдения службы, даже при закрытом интерфейсе. VALIDATED — системная проверка интернета, не проверка VPN.\n"
            + string.Join("\n", displayed.Select(item => $"{item.x.When:yyyy-MM-dd HH:mm:ss zzz} | {item.Source} | {item.x.Message}"));
    }
}
