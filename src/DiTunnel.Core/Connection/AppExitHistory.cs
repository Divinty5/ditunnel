using System.Globalization;
using System.Text;

namespace DiTunnel.Core.Connection;

public enum AppDiagnosticEventKind { Started, MemorySample, MemoryWarning, UiVisible, UiHidden, ProbeBatchStarted, ProbeBatchFinished, ProbeStarted, ProbeFinished, VpnStateChanged, ManagedExceptionObserved, WorkerExited, UiHangDetected, UiHangRecovered }
public sealed record AppMemorySnapshot(long TotalMiB, long AvailableMiB, long ThresholdMiB, bool LowMemory, long ManagedMiB, long MainPssKiB = 0, long AppPssKiB = 0, int ProcessCount = 0, long ResidentMiB = 0, long? VpnPssKiB = null, long? HelperPssKiB = null, int? SampledProcessCount = null);
public sealed record AppDiagnosticEvent(DateTimeOffset Timestamp, AppDiagnosticEventKind Kind, string Code = "", int Count = 0, int Running = 0, int Limit = 0, AppMemorySnapshot? Memory = null, string Stage = "", long DurationMilliseconds = 0, string? ExceptionType = null);
public sealed record AppRunDiagnostics(int Pid, long StartedAt, string Version, AppDiagnosticEvent[] Events, bool Terminating = false, string? ExceptionType = null, string[]? Frames = null);
public sealed record AppExitHistoryEntry(AppExitDiagnostics Exit, AppRunDiagnostics? Run = null);
public sealed record AppExitHistoryState(int Schema, AppRunDiagnostics? CurrentRun, AppExitHistoryEntry[] Exits, AppDiagnosticEvent[]? Errors = null);

public static class AppDiagnosticEvents
{
    public static Action<AppDiagnosticEvent>? Observer { get; set; }
    public static void Record(AppDiagnosticEvent item) { try { Observer?.Invoke(item); } catch { } }
    public static void Failure(string stage, Exception error, bool cancelled = false) => Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.WorkerExited,
        error is OperationCanceledException ? cancelled ? "Cancelled" : "Timeout" : ProbePolicy.Classify(error), Stage: stage, ExceptionType: AppExitDiagnostics.ExceptionCode(error)));
}

// Small, generated diagnostic data only. No raw descriptions, trace streams,
// exception messages, profile names, endpoints, keys, or device identifiers.
public static class AppExitHistory
{
    public const int MaximumExits = 20, MaximumEvents = 48, MaximumErrors = 100, MaximumFileBytes = 256 * 1024;
    public static readonly TimeSpan Retention = TimeSpan.FromDays(3);
    private static readonly HashSet<string> Codes = new(StringComparer.Ordinal)
    { "", "Xray", "AWG", "HTTPS", "Fast", "None", "Timeout", "Connection", "Tls", "Dns", "Configuration", "Runtime", "RuntimeApi", "RuntimeAssets", "Offline", "Internal", "ControlService", "ServiceStopped", "Cancelled", "Other", "Unknown", "Disconnected", "Connecting", "Connected", "Disconnecting", "Reconnecting", "Error", "JniObserved", "Terminating", "LowMemory" };
    private static readonly HashSet<string> Stages = new(StringComparer.Ordinal)
    { "", "UI", "Tray", "TUN", "Сеть", "Транспорт AWG", "Xray", "AmneziaWG", "Handshake AWG", "TLS", "HTTPS", "HTTP", "TCP", "VPN", "Import", "Refresh", "Storage", "QR", "Профиль", "DNS сервера", "DNS контрольного адреса", "Подключение к серверу", "Служба проверки", "Служба VPN", "Защита сокета", "Привязка сокета" };
    public static bool IsDetail(string value) => value is "Unavailable" or "MemoryPressure" or "OutOfMemory" or "SegmentationFault" or "AbortSignal" or "NotResponding" or "ForceStop" or "PackageUpdate";
    public static string SafeRole(string value) => value is "Main" or "Vpn" or "Awg" or "AwgProbe" or "Probe" or "Probe2" or "Probe3" or "Probe4" or "Probe5" or "Control" ? value : "Unknown";
    public static string DeviceText(string? value) => value is { Length: > 0 and <= 96 }
        && value.All(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '(' or ')') ? value : "unknown";
    public static bool IsAbnormal(int reason) => reason is -1 or 0 or 2 or 3 or 4 or 5 or 6 or 7 or 9 or 12 or 13 or 14 or 17;
    // Cached UI reclamation is not evidence that the separate VPN/probe process crashed.
    public static bool IsCachedUiStop(AppExitDiagnostics exit) => exit.Platform == "Android"
        && exit.ProcessRole == "Main" && exit.Importance is >= 400 and < 1000
        && exit.ExceptionType is null && exit.NativeCrash is null
        && (exit.ReasonCode is 3 or 13 || exit.ReasonCode == 2 && exit.Status == 9);
    public static bool RequiresAttention(AppExitDiagnostics exit) => IsAbnormal(exit.ReasonCode) && !IsCachedUiStop(exit);
    public static bool RequiresConservativeProbes(AppExitDiagnostics exit) =>
        exit.ReasonCode is 3 or 17 && !IsCachedUiStop(exit);
    public static bool KeepHelper(int reason) => reason is 3 or 4 or 5 or 6 or 7 or 9 or 12 or 14 or 17;

    public static AppMemorySnapshot Clean(AppMemorySnapshot memory) => new(
        Math.Clamp(memory.TotalMiB, 0, 1048576), Math.Clamp(memory.AvailableMiB, 0, 1048576), Math.Clamp(memory.ThresholdMiB, 0, 1048576),
        memory.LowMemory, Math.Clamp(memory.ManagedMiB, 0, 1048576), Math.Clamp(memory.MainPssKiB, 0, 1L << 40), Math.Clamp(memory.AppPssKiB, 0, 1L << 40), Math.Clamp(memory.ProcessCount, 0, 16), Math.Clamp(memory.ResidentMiB, 0, 1048576),
        memory.VpnPssKiB is { } vpn ? Math.Clamp(vpn, 0, 1L << 40) : null,
        memory.HelperPssKiB is { } helper ? Math.Clamp(helper, 0, 1L << 40) : null,
        memory.SampledProcessCount is { } sampled ? Math.Clamp(sampled, 0, 16) : null);

    public static AppRunDiagnostics Clean(AppRunDiagnostics run, DateTimeOffset now) => run with
    {
        Version = AppExitDiagnostics.IsCode(run.Version) ? run.Version : "unknown",
        ExceptionType = run.ExceptionType is { } type && AppExitDiagnostics.IsCode(type) ? type : null,
        Frames = run.Frames?.Where(AppExitDiagnostics.IsCode).Take(8).ToArray(),
        Events = (run.Events ?? []).Where(e => Enum.IsDefined(e.Kind) && e.Timestamp >= now - Retention && e.Timestamp <= now.AddMinutes(1)
                && e.Timestamp.ToUnixTimeMilliseconds() >= run.StartedAt).TakeLast(MaximumEvents)
            .Select(CleanEvent).ToArray()
    };

    private static AppDiagnosticEvent CleanEvent(AppDiagnosticEvent e) => e with
    { Code = Codes.Contains(e.Code) ? e.Code : "Other", Stage = Stages.Contains(e.Stage) ? e.Stage : "Other", ExceptionType = AppExitDiagnostics.IsCode(e.ExceptionType) ? e.ExceptionType : null, DurationMilliseconds = Math.Clamp(e.DurationMilliseconds, 0, 86400000), Count = Math.Clamp(e.Count, 0, 100000), Running = Math.Clamp(e.Running, 0, 16), Limit = Math.Clamp(e.Limit, 0, 5), Memory = e.Memory is { } m ? Clean(m) : null };
    // Server unavailability is an expected probe outcome, not an application fault.
    public static bool IsError(AppDiagnosticEvent e) =>
        e.Kind is AppDiagnosticEventKind.ManagedExceptionObserved or AppDiagnosticEventKind.UiHangDetected or AppDiagnosticEventKind.UiHangRecovered ||
        e.Kind == AppDiagnosticEventKind.MemoryWarning && e.Count != 20 ||
        e.Kind is AppDiagnosticEventKind.WorkerExited or AppDiagnosticEventKind.ProbeFinished &&
            e.Code is "Runtime" or "RuntimeApi" or "RuntimeAssets" or "Internal" or "ServiceStopped" or "LowMemory";
    public static AppDiagnosticEvent[] PruneErrors(IEnumerable<AppDiagnosticEvent> entries, DateTimeOffset now) => entries
        .Where(e => e.Timestamp >= now - Retention && e.Timestamp <= now.AddMinutes(1) && IsError(e)).Select(CleanEvent).OrderBy(e => e.Timestamp).TakeLast(MaximumErrors).ToArray();

    public static AppRunDiagnostics Append(AppRunDiagnostics run, AppDiagnosticEvent item) => Clean(run with { Events = [.. run.Events.TakeLast(MaximumEvents - 1), item] }, item.Timestamp);

    public static AppExitHistoryEntry[] Merge(IEnumerable<AppExitHistoryEntry> existing, IEnumerable<AppExitHistoryEntry> incoming, DateTimeOffset now) =>
        DeduplicateNative(existing.Concat(incoming).Where(e => e.Exit.Timestamp >= now - Retention && e.Exit.Timestamp <= now.AddMinutes(1))
            .GroupBy(e => (e.Exit.ProcessRole, e.Exit.ProcessId, e.Exit.Timestamp))
            .Select(group =>
            {
                var latest = group.Last();
                var run = group.Select(e => e.Run).LastOrDefault(r => r is not null);
                var exit = latest.Exit with
                {
                    Platform = latest.Exit.Platform is "Windows" or "Linux" ? latest.Exit.Platform : "Android",
                    ClientVersion = AppExitDiagnostics.IsCode(latest.Exit.ClientVersion) ? latest.Exit.ClientVersion : "unknown",
                    ProcessRole = SafeRole(latest.Exit.ProcessRole),
                    ExceptionType = latest.Exit.ExceptionType is { } type && AppExitDiagnostics.IsCode(type) ? type : null,
                    ManagedFrames = latest.Exit.ManagedFrames?.Where(AppExitDiagnostics.IsCode).Take(8).ToArray(),
                    NativeCrash = group.Select(e => e.Exit.NativeCrash).Where(n => n is not null).OrderBy(n => n!.Availability == "Available" ? 1 : 0).LastOrDefault() is { } native ? NativeCrashDiagnostics.Clean(native) : null,
                    SystemDetail = latest.Exit.SystemDetail is { } detail && IsDetail(detail) ? detail : null
                };
                return new AppExitHistoryEntry(exit, run is null ? null : Clean(run, now));
            })).OrderByDescending(e => e.Exit.Timestamp).Take(MaximumExits).ToArray();

    // Android can report the same native exit twice with slightly different timestamps and status.
    // Collapse only matching, symbolized crashes from the same known process lifetime.
    private static IEnumerable<AppExitHistoryEntry> DeduplicateNative(IEnumerable<AppExitHistoryEntry> entries)
    {
        var retained = new List<AppExitHistoryEntry>();
        foreach (var item in entries.OrderBy(e => e.Exit.Timestamp))
        {
            var match = retained.FindLastIndex(prior => SameNativeExit(prior, item));
            if (match < 0) { retained.Add(item); continue; }
            var earlier = retained[match];
            var latest = item.Exit;
            retained[match] = new(latest with
            {
                Status = latest.Status is > 0 ? latest.Status : earlier.Exit.Status,
                PssKiB = latest.PssKiB is > 0 ? latest.PssKiB : earlier.Exit.PssKiB,
                RssKiB = latest.RssKiB is > 0 ? latest.RssKiB : earlier.Exit.RssKiB,
                SystemDetail = latest.SystemDetail is null or "Unavailable" ? earlier.Exit.SystemDetail : latest.SystemDetail
            }, item.Run ?? earlier.Run);
        }
        return retained;
    }

    private static bool SameNativeExit(AppExitHistoryEntry first, AppExitHistoryEntry second)
    {
        var a = first.Exit; var b = second.Exit;
        return a.Platform == "Android" && b.Platform == "Android" && a.ReasonCode == 5 && b.ReasonCode == 5
            && a.ProcessId is > 0 && a.ProcessId == b.ProcessId && a.ProcessRole == b.ProcessRole
            && first.Run is { } run && second.Run?.StartedAt == run.StartedAt
            && (b.Timestamp - a.Timestamp).Duration() <= TimeSpan.FromSeconds(2)
            && a.NativeCrash is { Availability: "Available", Frames: { Length: > 0 } af } an
            && b.NativeCrash is { Availability: "Available", Frames: { Length: > 0 } bf } bn
            && an.Signal == bn.Signal && an.SignalCode == bn.SignalCode && af.SequenceEqual(bf);
    }

    public static AppRunDiagnostics? MatchRun(IEnumerable<AppRunDiagnostics> runs, int pid, long timestamp) =>
        runs.Where(run => run.Pid == pid && run.StartedAt <= timestamp).OrderByDescending(run => run.StartedAt).FirstOrDefault();

    public static string Format(string version, string device, AppExitHistoryEntry[] entries, AppRunDiagnostics? current, DateTimeOffset now, AppDiagnosticEvent[]? errors = null, TimeZoneInfo? zone = null, string platform = "Android", int? androidApiLevel = null)
    {
        zone ??= TimeZoneInfo.Local;
        var text = new StringBuilder($"Отчёт об ошибках\nDi-Tunnel {platform} {version}\nУстройство: {device}\nЧасовой пояс: {zone.Id}\nИстория за 3 дня\n");
        if (platform == "Android" && androidApiLevel is > 0 and < 30)
            text.AppendLine("Системная история завершений недоступна на Android ниже 11/API 30. Нулевое число записей не исключает завершений.");
        var history = Merge([], entries, now);
        var abnormal = history.Where(e => RequiresAttention(e.Exit)).ToArray();
        text.AppendLine($"Завершений: {history.Length}; требующих внимания: {abnormal.Length}");
        var cached = history.Where(e => IsCachedUiStop(e.Exit)).ToArray();
        if (cached.Length > 0)
        {
            text.AppendLine($"Фоновых завершений интерфейса: {cached.Length}");
            text.AppendLine($"Последнее фоновое завершение: {AppExitDiagnostics.LocalTime(cached[0].Exit.Timestamp, zone)} | {AppExitDiagnostics.ReasonName(cached[0].Exit.ReasonCode)}");
            text.AppendLine("Android остановил кэшированный интерфейс. Эта запись не подтверждает сбой VPN.");
        }
        foreach (var item in abnormal.Take(5))
        {
            text.Append('\n').AppendLine(item.Exit.ToDisplayString(zone));
            if (item.Run is { } run) AppendContext(text, run, zone);
        }
        if (abnormal.Length > 5) text.AppendLine($"Более ранних завершений: {abnormal.Length - 5}");
        if (current is not null)
        {
            text.AppendLine("\nТекущий запуск:");
            AppendContext(text, Clean(current, now), zone);
        }
        var retainedErrors = PruneErrors(errors ?? [], now);
        var hangs = retainedErrors.Where(e => e.Kind is AppDiagnosticEventKind.UiHangDetected or AppDiagnosticEventKind.UiHangRecovered).TakeLast(12).ToArray();
        if (hangs.Length > 0)
        {
            text.AppendLine("\nЗависания интерфейса (за 3 дня):");
            foreach (var hang in hangs)
                text.AppendLine($"{AppExitDiagnostics.LocalTime(hang.Timestamp, zone)} | {(hang.Kind == AppDiagnosticEventKind.UiHangDetected ? "UI не отвечает, не менее" : "UI восстановился через")} {hang.DurationMilliseconds / 1000.0:0.0} с | VPN: {hang.Code}");
        }
        var groups = retainedErrors.Where(e => e.Kind is not (AppDiagnosticEventKind.UiHangDetected or AppDiagnosticEventKind.UiHangRecovered)).GroupBy(e => (e.Kind, e.Stage, e.Code, e.ExceptionType,
            MemoryLevel: e.Kind == AppDiagnosticEventKind.MemoryWarning ? e.Count : 0)).OrderByDescending(g => g.Max(e => e.Timestamp)).Take(12).ToArray();
        text.AppendLine($"\nВажные ошибки за 3 дня: {groups.Sum(g => g.Count())}");
        foreach (var group in groups)
        {
            var last = group.Last();
            text.AppendLine($"{AppExitDiagnostics.LocalTime(last.Timestamp, zone)} | {last.Kind} | {last.Stage} | {last.Code}" +
                MemoryWarningText(last) +
                (last.ExceptionType is { } type ? $" | {type}" : "") + $" | повторений: {group.Count()}");
        }
        return text.ToString().TrimEnd();
    }

    private static void AppendContext(StringBuilder text, AppRunDiagnostics run, TimeZoneInfo zone)
    {
        var memory = run.Events.LastOrDefault(e => e.Memory is not null)?.Memory;
        if (memory is not null)
        {
            text.AppendLine(memory.TotalMiB > 0
                ? $"Память МиБ: доступно={memory.AvailableMiB}; managed={memory.ManagedMiB}; PSS приложения={memory.AppPssKiB / 1024}; low={memory.LowMemory}"
                : $"Память МиБ: managed={memory.ManagedMiB}; RSS={memory.ResidentMiB}");
            if (memory.TotalMiB > 0 && memory.SampledProcessCount is { } sampled)
            {
                static string Pss(long? kib) => kib is { } value ? (value / 1024).ToString(CultureInfo.InvariantCulture) : "н/д";
                text.AppendLine($"PSS по процессам (МиБ): UI={Pss(memory.MainPssKiB > 0 ? memory.MainPssKiB : null)}; VPN={Pss(memory.VpnPssKiB)}; helpers={Pss(memory.HelperPssKiB)}; samples={sampled}/{memory.ProcessCount}");
                var measured = run.Events.Select(e => e.Memory).OfType<AppMemorySnapshot>().Where(m => m.SampledProcessCount is > 0).ToArray();
                if (measured.Length > 0)
                    text.AppendLine($"Пиковый PSS за сохранённые снимки (МиБ): UI={Pss(measured.Where(m => m.MainPssKiB > 0).Select(m => (long?)m.MainPssKiB).Max())}; VPN={Pss(measured.Select(m => m.VpnPssKiB).Max())}");
            }
            text.AppendLine($"Время снимка памяти: {AppExitDiagnostics.LocalTime(run.Events.Last(e => e.Memory is not null).Timestamp, zone)}");
        }
        var operation = run.Events.LastOrDefault(e => e.Kind is AppDiagnosticEventKind.ProbeStarted or AppDiagnosticEventKind.ProbeFinished or AppDiagnosticEventKind.ProbeBatchStarted or AppDiagnosticEventKind.ProbeBatchFinished or AppDiagnosticEventKind.VpnStateChanged);
        if (operation is not null)
            text.AppendLine($"Последняя операция: {AppExitDiagnostics.LocalTime(operation.Timestamp, zone)} | {operation.Kind} | {operation.Stage} | {operation.Code}; активно={operation.Running}; лимит={operation.Limit}");
        foreach (var item in run.Events.Where(IsError).TakeLast(2))
            text.AppendLine($"Контекст: {AppExitDiagnostics.LocalTime(item.Timestamp, zone)} | {item.Kind} | {item.Stage} | {item.Code}" + MemoryWarningText(item) + (item.ExceptionType is { } type ? $" | {type}" : ""));
    }

    private static string MemoryWarningText(AppDiagnosticEvent item) => item.Kind != AppDiagnosticEventKind.MemoryWarning ? "" :
        $" | уровень: {item.Count} ({item.Count switch
        {
            5 => "RunningModerate", 10 => "RunningLow", 15 => "RunningCritical", 20 => "UiHidden",
            40 => "Background", 60 => "Moderate", 80 => "Complete", _ => "Unknown"
        }})";

    public static byte[] SerializeBounded(AppExitHistoryState state, DateTimeOffset now)
    {
        state = new(1, state.CurrentRun is { } run ? Clean(run, now) : null, Merge([], state.Exits ?? [], now), PruneErrors(state.Errors ?? [], now));
        while (true)
        {
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(state, DiTunnel.Core.DiTunnelJsonContext.Default.AppExitHistoryState);
            if (bytes.Length <= MaximumFileBytes) return bytes;
            if (state.Exits.Length > 0) state = state with { Exits = state.Exits[..^1] };
            else if (state.Errors is { Length: > 0 }) state = state with { Errors = state.Errors[1..] };
            else throw new InvalidOperationException("Diagnostic journal exceeded its fixed size.");
        }
    }
}
