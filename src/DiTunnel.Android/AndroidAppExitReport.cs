using Android.App;
using Android.Content;
using DiTunnel.Core.Connection;

namespace DiTunnel.Android;

internal static class AndroidAppExitReport
{
    internal static string? Previous { get; private set; }
    private static readonly object Sync = new();
    private static int recording;

    internal static void Initialize(Context context)
    {
        // Called only for the UI process. Expected exits of :awgprobe/:vpn/:probe
        // must never appear as an application crash.
        var directory = context.NoBackupFilesDir?.AbsolutePath;
        if (directory is null) return;
        var marker = Path.Combine(directory, "ui-run.txt");
        var crash = Path.Combine(directory, "ui-managed-exit.txt");
        var previousRun = Read(marker);
        var previousCrash = Read(crash);
        _ = Task.Run(() =>
        {
            try { Previous = ReadPrevious(context, previousRun, previousCrash)?.ToDisplayString(); }
            catch { }
        });
        var pid = global::Android.OS.Process.MyPid();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var version = ProbePolicy.VersionFor("Android");
        Write(marker, $"{pid}|{now}|{version}");
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (!args.IsTerminating || args.ExceptionObject is not Exception error || Interlocked.Exchange(ref recording, 1) != 0) return;
            Write(crash, $"{pid}|{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}|{version}|{AppExitDiagnostics.ExceptionCode(error)}");
            // Observe the fatal failure; never suppress it or attempt to resume the UI.
        };
    }

    private static AppExitDiagnostics? ReadPrevious(Context context, string[]? run, string[]? fatal)
    {
        try
        {
            var previousPid = run is { Length: >= 3 } && int.TryParse(run[0], out var value) ? value : 0;
            var startedAt = run is { Length: >= 3 } && long.TryParse(run[1], out var time) ? time : 0;
            var version = run is { Length: >= 3 } && AppExitDiagnostics.IsCode(run[2]) ? run[2] : "unknown";
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var manager = context.GetSystemService(Context.ActivityService) as ActivityManager;
                var entries = manager?.GetHistoricalProcessExitReasons(context.PackageName, previousPid, previousPid > 0 ? 1 : 64);
                if (entries is not null)
                {
                    try
                    {
                        // On the first diagnostic build, an install/restart may be
                        // newer than the crash being investigated. Prefer abnormal
                        // main-process exits when there is no previous-run marker.
                        var exit = AppExitDiagnostics.SelectOwnExit(entries.Select(info => new AppExitDiagnostics.Candidate(
                            info.ProcessName ?? "", info.Pid, info.Timestamp, Convert.ToInt32(info.Reason))), context.PackageName ?? "", previousPid, startedAt);
                        if (exit is not null)
                        {
                            var exception = fatal is { Length: 4 } && int.TryParse(fatal[0], out var fatalPid) && fatalPid == exit.Pid
                                && long.TryParse(fatal[1], out var fatalAt) && Math.Abs(exit.Timestamp - fatalAt) <= 30000
                                && AppExitDiagnostics.IsCode(fatal[3]) ? fatal[3] : null;
                            return new("Android", version, DateTimeOffset.FromUnixTimeMilliseconds(exit.Timestamp), exit.ReasonCode, exception);
                        }
                    }
                    finally { foreach (var entry in entries) entry.Dispose(); }
                }
            }
            // A terminating managed exception remains useful on older Android or
            // after the OS ring buffer evicted the matching process record.
            if (fatal is { Length: 4 } && int.TryParse(fatal[0], out var id) && id == previousPid
                && long.TryParse(fatal[1], out var timestamp) && timestamp >= startedAt && AppExitDiagnostics.IsCode(fatal[3]))
                return new("Android", version, DateTimeOffset.FromUnixTimeMilliseconds(timestamp), -1, fatal[3]);
        }
        catch { }
        return null;
    }

    private static string[]? Read(string path)
    {
        try { return new FileInfo(path).Length <= 1024 ? File.ReadAllText(path).Split('|') : null; }
        catch { return null; }
    }
    private static void Write(string path, string value)
    {
        lock (Sync)
        {
            try { File.WriteAllText(path + ".tmp", value); File.Move(path + ".tmp", path, true); }
            catch { }
        }
    }
}
