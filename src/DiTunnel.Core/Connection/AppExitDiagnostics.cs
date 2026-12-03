using System.Globalization;

namespace DiTunnel.Core.Connection;

// Only generated categories and timestamps. Exception messages, trace text,
// profiles and endpoints are deliberately absent from this separate report.
public sealed record AppExitDiagnostics(string Platform, string ClientVersion, DateTimeOffset Timestamp,
    int ReasonCode, string? ExceptionType = null)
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
        10 or 11 => "UserStopped", 12 => "DependencyDied", 14 => "Freezer", _ => "Unknown"
    };

    public static string ExceptionCode(Exception error)
    {
        var type = error.GetType();
        var name = type.FullName ?? "Unknown";
        return (type.Namespace is { } ns && (ns.StartsWith("System", StringComparison.Ordinal)
            || ns.StartsWith("DiTunnel", StringComparison.Ordinal) || ns.StartsWith("Android", StringComparison.Ordinal)
            || ns.StartsWith("Java", StringComparison.Ordinal))) && IsCode(name) ? name : "Other";
    }

    public static bool IsCode(string value) => value.Length is > 0 and <= 160
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '`' or '-');

    public string ToDisplayString() =>
        $"Предыдущее завершение приложения\nDi-Tunnel {Platform} {ClientVersion}\nВремя UTC: {Timestamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}\nПричина завершения: {ReasonName(ReasonCode)}"
        + (ExceptionType is { } type && IsCode(type) ? $"\nТип исключения: {type}" : "");
}
