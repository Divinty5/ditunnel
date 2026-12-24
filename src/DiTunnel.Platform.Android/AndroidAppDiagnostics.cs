using Android.App;
using Android.Content;
using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

// This facade runs in the UI process. Only generated operation codes cross to
// the journal; no profile payload or name is accepted by the observer.
public static class AndroidAppDiagnostics
{
    private static long serialUntil;
    public static void ApplyHistory(IEnumerable<AppExitHistoryEntry>? history) =>
        Interlocked.Exchange(ref serialUntil, history is null ? long.MaxValue
            : AndroidProbeConcurrency.SerialUntil(history).ToUnixTimeMilliseconds());
    private static long pressureUntil;
    private static int parallelism = 1;
    public static int Parallelism => Volatile.Read(ref parallelism);
    public static void Record(AppDiagnosticEventKind kind, string code = "", int count = 0, int running = 0, int limit = 0)
        => AppDiagnosticEvents.Record(new(DateTimeOffset.UtcNow, kind, code, count, running, limit));

    public static void MemoryWarning(int level)
    {
        // UI_HIDDEN (20) means visibility, not memory pressure. Handle ranges
        // rather than exact constants so future intermediate levels work too.
        if (level is >= 5 and < 20 or >= 40)
            Interlocked.Exchange(ref pressureUntil, Environment.TickCount64 + 120000);
        Record(AppDiagnosticEventKind.MemoryWarning, "", level);
    }

    internal static int ReadParallelism(Context context)
    {
        var limit = 1;
        try
        {
            using var memory = new ActivityManager.MemoryInfo();
            var manager = context.GetSystemService(Context.ActivityService) as ActivityManager;
            manager?.GetMemoryInfo(memory);
            var conservative = Environment.TickCount64 < Interlocked.Read(ref pressureUntil)
                || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < Interlocked.Read(ref serialUntil)
                || manager?.IsLowRamDevice == true;
            limit = conservative ? 1 : AndroidProbeConcurrency.Select(memory.TotalMem, memory.AvailMem, memory.LowMemory);
        }
        catch { }
        Volatile.Write(ref parallelism, limit);
        return limit;
    }

    public static AppMemorySnapshot? ReadMemory(Context context)
    {
        try
        {
            var manager = context.GetSystemService(Context.ActivityService) as ActivityManager;
            if (manager is null) return null;
            using var memory = new ActivityManager.MemoryInfo();
            manager.GetMemoryInfo(memory);
            long main = 0, total = 0;
            var count = 0;
            var entries = manager.RunningAppProcesses;
            if (entries is not null)
            {
                try
                {
                    var own = entries.Where(item => IsOwnProcess(item.ProcessName, context.PackageName)).Take(12).Select(item => item.Pid).ToArray();
                    var samples = own.Length > 0 ? manager.GetProcessMemoryInfo(own) : null;
                    if (samples is not null)
                    {
                        try
                        {
                            count = own.Length;
                            for (var index = 0; index < Math.Min(own.Length, samples.Length); index++)
                            {
                                var pss = samples[index].TotalPss;
                                total += pss;
                                if (own[index] == global::Android.OS.Process.MyPid()) main = pss;
                            }
                        }
                        finally { foreach (var sample in samples) sample.Dispose(); }
                    }
                }
                finally { foreach (var entry in entries) entry.Dispose(); }
            }
            return AppExitHistory.Clean(new(memory.TotalMem >> 20, memory.AvailMem >> 20, memory.Threshold >> 20,
                memory.LowMemory, GC.GetTotalMemory(false) >> 20, main, total, count));
        }
        catch { return null; }
    }

    public static string Role(string? name, string? package) => name == package ? "Main" : name is not null && package is not null && name.StartsWith(package + ":", StringComparison.Ordinal)
        ? name[(package.Length + 1)..] switch { "vpn" => "Vpn", "awg" => "Awg", "awgprobe" => "AwgProbe", "probe" => "Probe", "probe2" => "Probe2", "probe3" => "Probe3", "probe4" => "Probe4", "probe5" => "Probe5", "control" => "Control", _ => "Unknown" } : "Unknown";
    private static bool IsOwnProcess(string? name, string? package) => Role(name, package) != "Unknown";
}
