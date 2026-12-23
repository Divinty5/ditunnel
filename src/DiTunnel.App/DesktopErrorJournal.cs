using System.Text.Json;
using DiTunnel.Core;
using DiTunnel.Core.Connection;

namespace DiTunnel.App;

// One UI process owns this journal. Network helpers report generated diagnostic
// fields over their existing authenticated IPC; no runtime output is persisted.
public sealed class DesktopErrorJournal : IDisposable
{
    private readonly object sync = new(), writeSync = new();
    private readonly string path, platform, version;
    private readonly Action<string, byte[]> writeSnapshot;
    private string lastVpnState = "Unknown";
    private AppExitHistoryState state;
    private bool failed, completed, disposed;
    private long revision, savedRevision;
    private int sampling;
    private readonly Timer timer;
    private long nextMemorySample;
    public DesktopErrorJournal(string platform, string? directory = null) : this(platform, directory, Persist) { }

    internal DesktopErrorJournal(string platform, string? directory, Action<string, byte[]> writeSnapshot)
    {
        this.writeSnapshot = writeSnapshot;
        this.platform = platform;
        version = ProbePolicy.VersionFor(platform);
        var root = directory ?? AppPaths.StateDirectory;
        try { Directory.CreateDirectory(root); } catch { }
        path = Path.Combine(root, "app-diagnostic-history.json");
        AppExitHistoryState? previous = null;
        try { if (File.Exists(path) && new FileInfo(path).Length <= AppExitHistory.MaximumFileBytes) previous = JsonSerializer.Deserialize(File.ReadAllBytes(path), DiTunnelJsonContext.Default.AppExitHistoryState); } catch { }
        var now = DateTimeOffset.UtcNow;
        var exits = previous?.Exits ?? [];
        if (previous?.CurrentRun is { } run)
            exits = AppExitHistory.Merge(exits, [new(new(platform, run.Version, run.Events.LastOrDefault()?.Timestamp ?? DateTimeOffset.FromUnixTimeMilliseconds(run.StartedAt), run.Terminating ? -1 : 0,
                run.ExceptionType, run.Pid, ManagedFrames: run.Frames), run)], now);
        state = new(1, new(Environment.ProcessId, now.ToUnixTimeMilliseconds(), version, []), exits, AppExitHistory.PruneErrors(previous?.Errors ?? [], now));
        timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        AppDiagnosticEvents.Observer = Record;
        AppDomain.CurrentDomain.UnhandledException += Unhandled;
        Record(new(now, AppDiagnosticEventKind.Started));
    }
    private void Unhandled(object sender, UnhandledExceptionEventArgs args)
    { if (args.ExceptionObject is Exception error) Capture(error); }
    public void Capture(Exception error)
    {
        lock (sync)
        {
            if (disposed) return;
            failed = true;
            if (state.CurrentRun is { } run) state = state with { CurrentRun = run with { Terminating = true, ExceptionType = AppExitDiagnostics.ExceptionCode(error), Frames = AppExitDiagnostics.ExceptionFrames(error) } };
            AppendLocked(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.ManagedExceptionObserved, "Terminating", ExceptionType: AppExitDiagnostics.ExceptionCode(error)));
        }
        // Fatal exits still attempt to persist immediately, without holding the state lock.
        Save();
    }
    private void Record(AppDiagnosticEvent item)
    {
        lock (sync)
        {
            if (disposed) return;
            AppendLocked(item);
        }
        if (item.Kind is AppDiagnosticEventKind.Started or AppDiagnosticEventKind.ManagedExceptionObserved) Save();
    }
    private void AppendLocked(AppDiagnosticEvent item)
    {
        if (item.Kind == AppDiagnosticEventKind.VpnStateChanged) lastVpnState = item.Code;
        if (item.Kind is AppDiagnosticEventKind.UiHangDetected or AppDiagnosticEventKind.UiHangRecovered)
        {
            // Fixed, sanitized VPN state only; no profile, URLs, arguments or process memory.
            item = item with { Code = lastVpnState };
        }
        if (state.CurrentRun is { } run) state = state with { CurrentRun = AppExitHistory.Append(run, item) };
        if (AppExitHistory.IsError(item)) state = state with { Errors = AppExitHistory.PruneErrors((state.Errors ?? []).Append(item), item.Timestamp) };
        revision++;
    }
    private void Tick()
    {
        if (Interlocked.Exchange(ref sampling, 1) != 0) return;
        try { SampleMemory(); Save(); }
        finally { Volatile.Write(ref sampling, 0); }
    }
    private void SampleMemory()
    {
        if (Environment.TickCount64 < nextMemorySample) return;
        nextMemorySample = Environment.TickCount64 + 15000;
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.MemorySample,
                Memory: new(0, 0, 0, false, GC.GetTotalMemory(false) / 1048576, ResidentMiB: process.WorkingSet64 / 1048576)));
        }
        catch { }
    }
    private void Save()
    {
        // Serialize writers, but never perform disk I/O or wait for it under the state lock.
        lock (writeSync)
        {
            AppExitHistoryState snapshot;
            long writingRevision;
            lock (sync)
            {
                if (revision == savedRevision) return;
                snapshot = state;
                writingRevision = revision;
            }
            try
            {
                var bytes = AppExitHistory.SerializeBounded(snapshot, DateTimeOffset.UtcNow);
                writeSnapshot(path, bytes);
                lock (sync) savedRevision = writingRevision;
            }
            catch { /* Reporting cannot prevent operation or cleanup; retry next tick. */ }
        }
    }
    private static void Persist(string path, byte[] bytes)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(path + ".tmp", options)) { stream.Write(bytes); stream.Flush(true); }
        File.Move(path + ".tmp", path, true);
    }
    public string Report()
    {
        AppExitHistoryState snapshot;
        lock (sync) snapshot = state;
        return AppExitHistory.Format(version, platform, snapshot.Exits, snapshot.CurrentRun, DateTimeOffset.UtcNow, snapshot.Errors, platform: platform);
    }
    public void Complete() { lock (sync) completed = true; }
    public void Dispose()
    {
        timer.Dispose();
        AppDomain.CurrentDomain.UnhandledException -= Unhandled;
        AppDiagnosticEvents.Observer = null;
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            if (completed && !failed) { state = state with { CurrentRun = null }; revision++; }
        }
        Save();
    }
}
