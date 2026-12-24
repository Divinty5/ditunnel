using System.Globalization;

namespace DiTunnel.Core.Connection;

// Only generated categories and timestamps. Exception messages, trace text,
// profiles and endpoints are deliberately absent from this separate report.
public sealed record AppExitDiagnostics(string Platform, string ClientVersion, DateTimeOffset Timestamp,
    int ReasonCode, string? ExceptionType = null, int? ProcessId = null, string ProcessRole = "Main",
    int? Status = null, int? Importance = null, long? PssKiB = null, long? RssKiB = null,
    string? SystemDetail = null, string[]? ManagedFrames = null, NativeCrashDiagnostics? NativeCrash = null)
{
    public sealed record Candidate(string ProcessName, int Pid, long Timestamp, int ReasonCode);
    public static Candidate? SelectOwnExit(IEnumerable<Candidate> entries, string ownProcessName, int previousPid, long startedAt)
    {
        var own = entries.Where(entry => entry.ProcessName == ownProcessName && entry.Timestamp >= startedAt
            && (previousPid <= 0 || entry.Pid == previousPid)).OrderByDescending(entry => entry.Timestamp).ToArray();
        return (previousPid <= 0 ? own.FirstOrDefault(entry => entry.ReasonCode is 2 or 3 or 4 or 5 or 6 or 7 or 9 or 12 or 14) : null)
            ?? own.FirstOrDefault();
    }

    public static string ReasonName(int reason) => reason switch
    {
        -1 => "ManagedCrash", 1 => "ExitSelf", 2 => "Signal", 3 => "LowMemory", 4 => "Crash", 5 => "NativeCrash",
        6 => "ANR", 7 => "InitializationFailure", 8 => "PermissionChange", 9 => "ResourceLimit",
        10 or 11 => "UserStopped", 12 => "DependencyDied", 13 => "Other", 14 => "Freezer",
        15 => "PackageStateChange", 16 => "PackageUpdated", 17 => "MemoryLimiter", _ => "Unknown"
    };

    public static string DescriptionCode(string? description)
    {
        if (description is null || description.Length > 8192) return "Unavailable";
        bool Has(string value) => description.Contains(value, StringComparison.OrdinalIgnoreCase);
        return Has("low memory") || Has("lowmemorykiller") || Has("lmkd") ? "MemoryPressure"
            : Has("out of memory") || Has("OutOfMemoryError") ? "OutOfMemory"
            : Has("SIGSEGV") ? "SegmentationFault" : Has("SIGABRT") ? "AbortSignal"
            : Has("not responding") || Has("ANR in") ? "NotResponding"
            : Has("force stop") || Has("force-stop") ? "ForceStop"
            : Has("package update") || Has("package replaced") ? "PackageUpdate" : "Unavailable";
    }

    public static string[] ExceptionFrames(Exception error)
    {
        try
        {
            var linkage = ExceptionCode(error) == "Java.Lang.LinkageError";
            return (new System.Diagnostics.StackTrace(error, false).GetFrames() ?? [])
                .Select(frame => frame.GetMethod()).Where(method => method?.DeclaringType?.Namespace is { } ns
                    && (ns.StartsWith("DiTunnel", StringComparison.Ordinal) || linkage &&
                        (ns.StartsWith("Java.Interop", StringComparison.Ordinal) || ns.StartsWith("Android.", StringComparison.Ordinal)
                         || ns.StartsWith("Avalonia.", StringComparison.Ordinal))))
                .Select(method => (method!.DeclaringType!.FullName + "." + method.Name).Replace('<', '_').Replace('>', '_'))
                .Where(IsCode).Take(8).ToArray();
        }
        catch { return []; }
    }

    public static string ExceptionCode(Exception error)
    {
        var type = error.GetType();
        var name = type.FullName ?? "Unknown";
        return (type.Namespace is { } ns && (ns.StartsWith("System", StringComparison.Ordinal)
            || ns.StartsWith("DiTunnel", StringComparison.Ordinal) || ns.StartsWith("Android", StringComparison.Ordinal)
            || ns.StartsWith("Java", StringComparison.Ordinal))) && IsCode(name) ? name : "Other";
    }

    public static bool IsCode(string? value) => value is { Length: > 0 and <= 160 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '`' or '-');

    public static string LocalTime(DateTimeOffset timestamp, TimeZoneInfo? zone = null) => TimeZoneInfo.ConvertTime(timestamp, zone ?? TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
    public string ToDisplayString() => ToDisplayString(TimeZoneInfo.Local);
    public string ToDisplayString(TimeZoneInfo zone) =>
        $"Предыдущее завершение приложения\nDi-Tunnel {Platform} {ClientVersion}\nВремя: {LocalTime(Timestamp, zone)}\nПричина завершения: {ReasonName(ReasonCode)}"
        + $"\nКод причины: {ReasonCode}"
        + (ProcessId is > 0 ? $"\nПроцесс: {AppExitHistory.SafeRole(ProcessRole)}; PID {ProcessId}" : "")
        + (Status is { } status ? $"\nКод завершения/сигнал: {status}" : "")
        + (Importance is { } importance ? $"\nВажность процесса: {importance}" : "")
        + (PssKiB is > 0 ? $"\nПоследний PSS процесса: {PssKiB} КиБ" : "")
        + (RssKiB is > 0 ? $"\nПоследний RSS процесса: {RssKiB} КиБ" : "")
        + (SystemDetail is { } detail && AppExitHistory.IsDetail(detail) ? $"\nПризнак из описания системы: {detail}" : "")
        + (ReasonCode == 0 ? Platform == "Android" ? "\nAndroid не уточнил причину завершения." : "\nПричина завершения недоступна. Время — последнее известное событие." : "")
        + (ExceptionType is { } type && IsCode(type) ? $"\nТип исключения: {type}" : "")
        + (NativeCrash is { } native ? NativeText(NativeCrashDiagnostics.Clean(native)) : "")
        + (ManagedFrames is { Length: > 0 } frames ? "\nТипы и методы без параметров и путей:\n" + string.Join("\n", frames.Where(IsCode).Take(8)) : "");
    private static string NativeText(NativeCrashDiagnostics native) =>
        $"\nПодробности NativeCrash: {native.Availability}"
        + (native.Availability == "Available" ? $"\nСигнал: {native.SignalName} ({native.Signal}); код: {native.SignalCode}; память: {native.MemoryError}"
            + "\nНативный стек сбойного потока (смещения в библиотеках):\n"
            + string.Join("\n", (native.Frames ?? []).Select((f, index) => $"#{index:00} {f.Module} +0x{f.RelativePc:x}" + (f.BuildId.Length > 0 ? $"; BuildId={f.BuildId}" : ""))) : "");
}
