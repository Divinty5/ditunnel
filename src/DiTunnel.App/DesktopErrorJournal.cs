using System.Text.Json;
using DiTunnel.Core;
using DiTunnel.Core.Connection;

namespace DiTunnel.App;

// One UI process owns this journal. Network helpers report generated diagnostic
// fields over their existing authenticated IPC; no runtime output is persisted.
public sealed class DesktopErrorJournal : IDisposable
{
    private readonly object sync = new();
    private readonly string path, platform, version;
    private AppExitHistoryState state;
    private bool failed, dirty, completed;
    private readonly Timer timer;
    private long nextMemorySample;
    public DesktopErrorJournal(string platform, string? directory = null)
    {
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
        timer = new Timer(_ => { lock (sync) { SampleMemory(); if (dirty) Save(); } }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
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
            failed = true;
            if (state.CurrentRun is { } run) state = state with { CurrentRun = run with { Terminating = true, ExceptionType = AppExitDiagnostics.ExceptionCode(error), Frames = AppExitDiagnostics.ExceptionFrames(error) } };
            Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.ManagedExceptionObserved, "Terminating", ExceptionType: AppExitDiagnostics.ExceptionCode(error)));
        }
    }
    private void Record(AppDiagnosticEvent item)
    {
        lock (sync)
        {
            if (state.CurrentRun is { } run) state = state with { CurrentRun = AppExitHistory.Append(run, item) };
            if (AppExitHistory.IsError(item)) state = state with { Errors = AppExitHistory.PruneErrors((state.Errors ?? []).Append(item), item.Timestamp) };
            dirty = true;
            if (item.Kind is AppDiagnosticEventKind.Started or AppDiagnosticEventKind.ManagedExceptionObserved) Save();
        }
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
        try
        {
            var bytes = AppExitHistory.SerializeBounded(state, DateTimeOffset.UtcNow);
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(path + ".tmp", options)) { stream.Write(bytes); stream.Flush(true); }
            File.Move(path + ".tmp", path, true);
            dirty = false;
        }
        catch { /* Reporting cannot prevent operation or cleanup. */ }
    }
    public string Report()
    {
        lock (sync) return AppExitHistory.Format(version, platform, state.Exits, state.CurrentRun, DateTimeOffset.UtcNow, state.Errors, platform: platform);
    }
    public void Complete() => completed = true;
    public void Dispose()
    {
        timer.Dispose();
        AppDomain.CurrentDomain.UnhandledException -= Unhandled;
        AppDiagnosticEvents.Observer = null;
        lock (sync) { if (completed && !failed) state = state with { CurrentRun = null }; Save(); }
    }
}
