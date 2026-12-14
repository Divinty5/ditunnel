using Android.App;
using Android.Content;
using DiTunnel.Core;
using DiTunnel.Core.Connection;
using DiTunnel.Platform.Android;
using System.Text.Json;

namespace DiTunnel.Android;

internal static class AndroidAppExitReport
{
    private static readonly object Sync = new();
    private static AppRunDiagnostics? current;
    private static AppExitHistoryEntry[] exits = [];
    private static AppDiagnosticEvent[] errors = [];
    private static string? file;
    private static string device = "unknown";
    private static bool loading = true, dirty;
    private static long lastWrite;
    private static int sampling, recording, flushQueued;
    private static System.Threading.Timer? timer;

    internal static string? Previous
    {
        get
        {
            TimeZoneInfo.ClearCachedData();
            lock (Sync) return AppExitHistory.Format(ProbePolicy.VersionFor("Android"), device, exits, current, DateTimeOffset.UtcNow, errors,
                androidApiLevel: (int)global::Android.OS.Build.VERSION.SdkInt);
        }
    }

    internal static void Initialize(Context context)
    {
        var directory = context.NoBackupFilesDir?.AbsolutePath;
        if (directory is null) return;
        file = Path.Combine(directory, "app-diagnostic-history.json");
        var previousRun = ReadLegacy(Path.Combine(directory, "ui-run.txt"));
        var previousCrash = ReadLegacy(Path.Combine(directory, "ui-managed-exit.txt"));
        var pid = global::Android.OS.Process.MyPid();
        var now = DateTimeOffset.UtcNow;
        current = new(pid, now.ToUnixTimeMilliseconds(), ProbePolicy.VersionFor("Android"), [new(now, AppDiagnosticEventKind.Started)]);
        var api = (int)global::Android.OS.Build.VERSION.SdkInt;
        device = $"{AppExitHistory.DeviceText(global::Android.OS.Build.Manufacturer)} {AppExitHistory.DeviceText(global::Android.OS.Build.Model)}; Android {AppExitHistory.DeviceText(global::Android.OS.Build.VERSION.Release)}; API {api}";
        AppDiagnosticEvents.Observer = Record;
        AndroidAppDiagnostics.ApplyHistory(null);
        _ = Task.Run(() =>
        {
            try
            {
                var previous = ReadState();
                var runs = (previous?.Exits ?? []).Select(e => e.Run).OfType<AppRunDiagnostics>().ToList();
                if (previous?.CurrentRun is { } run) runs.Add(run);
                if (previousRun is { Length: >= 3 } && int.TryParse(previousRun[0], out var oldPid) && long.TryParse(previousRun[1], out var startedAt)
                    && AppExitDiagnostics.IsCode(previousRun[2]))
                {
                    long endedAt = 0;
                    var fatal = previousCrash is { Length: 4 } && previousCrash[0] == previousRun[0]
                        && long.TryParse(previousCrash[1], out endedAt) && endedAt >= startedAt && AppExitDiagnostics.IsCode(previousCrash[3]);
                    AppDiagnosticEvent[] events = fatal ? [new(DateTimeOffset.FromUnixTimeMilliseconds(endedAt), AppDiagnosticEventKind.ManagedExceptionObserved, "Terminating")] : [];
                    runs.Add(new(oldPid, startedAt, previousRun[2], events, fatal, fatal ? previousCrash![3] : null));
                }
                var incoming = ReadSystemHistory(context, runs, previous?.Exits ?? []);
                lock (Sync)
                {
                    exits = AppExitHistory.Merge(previous?.Exits ?? [], incoming, DateTimeOffset.UtcNow);
                    errors = AppExitHistory.PruneErrors((previous?.Errors ?? []).Concat(errors), DateTimeOffset.UtcNow);
                    AndroidAppDiagnostics.ApplyHistory(exits);
                }
            }
            catch { }
            finally { lock (Sync) { loading = false; dirty = true; } Capture(context); Save(true); }
        });
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.IsTerminating && args.ExceptionObject is Exception error) RecordException(error, true);
        };
        global::Android.Runtime.AndroidEnvironment.UnhandledExceptionRaiser += (_, args) =>
        {
            // Observation is not proof of termination. Do not mark the exception
            // handled, swallow it, or turn a recoverable event into a crash.
            if (!args.Handled && args.Exception is { } error) RecordException(error, false);
        };
        timer = new System.Threading.Timer(_ => { Capture(context); Save(); }, null, 15000, 15000);
    }

    private static void Record(AppDiagnosticEvent item)
    {
        lock (Sync)
        {
            if (current is null) return;
            current = AppExitHistory.Append(current, item);
            if (AppExitHistory.IsError(item)) errors = AppExitHistory.PruneErrors(errors.Append(item), item.Timestamp);
            dirty = true;
        }
        // Never block the UI for routine journaling. Fatal exceptions flush
        // synchronously; normal writes are throttled to one per two seconds.
        if (Environment.TickCount64 - Interlocked.Read(ref lastWrite) >= 2000 && Interlocked.Exchange(ref flushQueued, 1) == 0)
            ThreadPool.QueueUserWorkItem(_ => { try { Save(); } finally { Volatile.Write(ref flushQueued, 0); } });
    }

    private static void Capture(Context context)
    {
        if (Interlocked.Exchange(ref sampling, 1) != 0) return;
        try { Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.MemorySample, Memory: AndroidAppDiagnostics.ReadMemory(context), Limit: AndroidAppDiagnostics.Parallelism)); }
        catch { }
        finally { Volatile.Write(ref sampling, 0); }
    }

    private static void RecordException(Exception error, bool terminating)
    {
        if (Interlocked.Exchange(ref recording, 1) != 0) return;
        try
        {
            var frames = CrashFrames(error);
            lock (Sync)
            {
                if (current is null) return;
                current = current with { Terminating = current.Terminating || terminating, ExceptionType = AppExitDiagnostics.ExceptionCode(error), Frames = frames };
            }
            Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.ManagedExceptionObserved, terminating ? "Terminating" : "JniObserved", ExceptionType: AppExitDiagnostics.ExceptionCode(error)));
            Save(true);
        }
        catch { }
        finally { Volatile.Write(ref recording, 0); }
    }

    private static string[] CrashFrames(Exception error)
    {
        var managed = AppExitDiagnostics.ExceptionFrames(error);
        if (error is not Java.Lang.LinkageError linkage) return managed;
        // Trimming can leave only the base managed exception. Never log the JNI
        // message, source location, arguments or the raw Java stack trace.
        var details = new List<string>();
        try
        {
            if (linkage.Class?.Name is { } type && type.StartsWith("java.lang.", StringComparison.Ordinal)
                && AppExitDiagnostics.IsCode(type)) details.Add(type);
            foreach (var frame in (linkage.GetStackTrace() ?? []).Take(8))
            {
                var name = frame.ClassName;
                if (name is null || !(name.StartsWith("android.", StringComparison.Ordinal)
                    || name.StartsWith("java.", StringComparison.Ordinal) || name.StartsWith("mono.android.", StringComparison.Ordinal)
                    || name.StartsWith("crc", StringComparison.Ordinal))) continue;
                var code = (name + "." + frame.MethodName).Replace('$', '+');
                if (AppExitDiagnostics.IsCode(code)) details.Add(code);
                if (details.Count >= 4) break;
            }
        }
        catch { /* Retain managed evidence if the Java bridge is unavailable. */ }
        return details.Concat(managed).Take(8).ToArray();
    }

    private static AppExitHistoryState? ReadState()
    {
        try
        {
            if (file is null || new FileInfo(file).Length > AppExitHistory.MaximumFileBytes) return null;
            var state = JsonSerializer.Deserialize(File.ReadAllBytes(file), DiTunnelJsonContext.Default.AppExitHistoryState);
            return state?.Schema == 1 ? state : null;
        }
        catch { return null; }
    }

    private static void Save(bool force = false)
    {
        lock (Sync)
        {
            if (loading || !dirty || current is null || file is null || !force && Environment.TickCount64 - lastWrite < 2000) return;
            try
            {
                exits = AppExitHistory.Merge([], exits, DateTimeOffset.UtcNow);
                errors = AppExitHistory.PruneErrors(errors, DateTimeOffset.UtcNow);
                var bytes = AppExitHistory.SerializeBounded(new(1, current, exits, errors), DateTimeOffset.UtcNow);
                File.WriteAllBytes(file + ".tmp", bytes);
                File.Move(file + ".tmp", file, true);
                lastWrite = Environment.TickCount64;
                dirty = false;
            }
            catch { }
        }
    }

    private static AppExitHistoryEntry[] ReadSystemHistory(Context context, List<AppRunDiagnostics> runs, AppExitHistoryEntry[] previous)
    {
        var result = new List<AppExitHistoryEntry>();
        var nativeReads = 0;
        var cutoff = DateTimeOffset.UtcNow - AppExitHistory.Retention;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var manager = context.GetSystemService(Context.ActivityService) as ActivityManager;
            var records = manager?.GetHistoricalProcessExitReasons(context.PackageName, 0, 128);
            if (records is not null)
            {
                try
                {
                    foreach (var info in records)
                    {
                        var role = AndroidAppDiagnostics.Role(info.ProcessName, context.PackageName);
                        var reason = Convert.ToInt32(info.Reason);
                        var exitPid = info.Pid;
                        var exitTimestamp = info.Timestamp;
                        if (role == "Unknown" || role != "Main" && !AppExitHistory.KeepHelper(reason)) continue;
                        if (DateTimeOffset.FromUnixTimeMilliseconds(info.Timestamp) < cutoff) continue;
                        NativeCrashDiagnostics? native = null;
                        if (reason == 5)
                        {
                            native = previous.FirstOrDefault(e => e.Exit.ProcessId == exitPid && e.Exit.Timestamp.ToUnixTimeMilliseconds() == exitTimestamp)?.Exit.NativeCrash;
                            if (native?.Availability != "Available" && nativeReads++ < 3) native = ReadNative(info);
                        }
                        var run = role == "Main" ? AppExitHistory.MatchRun(runs, info.Pid, info.Timestamp) : null;
                        var exit = new AppExitDiagnostics("Android", run?.Version ?? "unknown", DateTimeOffset.FromUnixTimeMilliseconds(info.Timestamp), reason,
                            run?.ExceptionType, info.Pid, role, info.Status, Convert.ToInt32(info.Importance), info.Pss, info.Rss,
                            AppExitDiagnostics.DescriptionCode(info.Description), run?.Frames, native);
                        result.Add(new(exit, run));
                    }
                }
                finally { foreach (var info in records) info.Dispose(); }
            }
        }
        foreach (var run in runs.Where(r => r.Terminating && !result.Any(e => e.Exit.ProcessId == r.Pid && e.Exit.Timestamp.ToUnixTimeMilliseconds() >= r.StartedAt)))
        {
            var at = run.Events.LastOrDefault()?.Timestamp ?? DateTimeOffset.FromUnixTimeMilliseconds(run.StartedAt);
            result.Add(new(new("Android", run.Version, at, -1, run.ExceptionType, run.Pid, ManagedFrames: run.Frames), run));
        }
        return result.ToArray();
    }

    private static NativeCrashDiagnostics ReadNative(ApplicationExitInfo info)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31)) return new("Unsupported");
        try
        {
            using var stream = info.TraceInputStream;
            return stream is null ? NativeCrashDiagnostics.Unavailable : NativeCrashDiagnostics.Read(stream, info.Pid);
        }
        catch { return NativeCrashDiagnostics.Unavailable; }
    }

    private static string[]? ReadLegacy(string path)
    { try { return new FileInfo(path).Length <= 1024 ? File.ReadAllText(path).Split('|') : null; } catch { return null; } }
}
