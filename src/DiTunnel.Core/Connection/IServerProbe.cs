using DiTunnel.Core.Profiles;

namespace DiTunnel.Core.Connection;

public sealed record ServerProbeResult(double? Milliseconds, string Message, bool IsDeferred = false,
    ProbeDiagnostics? Diagnostics = null);

public sealed record ProbeSocketDiagnostics(int ProtectionAttempts, int ProtectionFailures, int BindingAttempts, int BindingFailures);
public sealed record ProbeConnectionDiagnostics(int Attempt, int Limit, string History = "");
public sealed record ProbeAwgTransportDiagnostics(long SentPackets, long ReceivedPackets, long SendErrors, long SocketRenewals = 0);
public sealed record ProbeHandshakeDiagnostics(bool Confirmed, double Milliseconds, ProbeAwgTransportDiagnostics? Transport = null);

// Generated diagnostics and explicitly requested display names only. Never include
// profile payloads, subscription URLs, keys or native exception messages.
public sealed record ProbeDiagnostics(string Method, string Stage, string ErrorType, double DurationMilliseconds,
    bool ProfileConfirmed, string ClientVersion, string Attempts = "", string Platform = "Android", bool? TransportConfirmed = null,
    string? ProfileName = null, string? SubscriptionName = null, ProbeSocketDiagnostics? Sockets = null,
    ProbeConnectionDiagnostics? Connection = null, ProbeHandshakeDiagnostics? AwgHandshake = null,
    string? ServiceExitReason = null, XrayStartupReason? XrayFailure = null, ProbeConnectionDiagnostics? Check = null)
{
    private static string SingleLine(string value) => string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public string ToDisplayString() => (FormattableString.Invariant(
        $"Di-Tunnel {Platform} {ClientVersion}\n{(ProfileName is { } profile ? $"Профиль: {SingleLine(profile)}\n" : "")}{(SubscriptionName is { } subscription ? $"Подписка: {SingleLine(subscription)}\n" : "")}{(Connection is { } connection ? $"Попытка подключения: {connection.Attempt} из {connection.Limit}\n" : "")}Метод: {Method}\nЭтап: {Stage}\nДлительность: {DurationMilliseconds:F0} мс\nТип ошибки: {ErrorType}\nРабота профиля подтверждена: {(ProfileConfirmed ? "да" : "нет")}\n{(TransportConfirmed is { } transport ? $"Передача через профиль подтверждена: {(transport ? "да" : "нет")}\n" : "")}{(Sockets is { } sockets ? $"Защита сокетов: попыток {sockets.ProtectionAttempts}, ошибок {sockets.ProtectionFailures}\nПривязка сокетов: попыток {sockets.BindingAttempts}, ошибок {sockets.BindingFailures}\n" : "")}{Attempts}").TrimEnd()
        + (AwgHandshake is { } handshake ? FormattableString.Invariant($"\nHandshake AWG подтверждён: {(handshake.Confirmed ? "да" : "нет")}\nДлительность Handshake AWG: {handshake.Milliseconds:F0} мс") : "")
        + (AwgHandshake?.Transport is { } udp ? FormattableString.Invariant($"\nUDP AWG: отправлено {udp.SentPackets}, получено {udp.ReceivedPackets}, ошибок отправки {udp.SendErrors}") : "")
        + (AwgHandshake?.Transport is { } recovery ? FormattableString.Invariant($"\nСмен UDP-сокета AWG: {recovery.SocketRenewals}") : "")
        + (ServiceExitReason is { } reason ? $"\nЗавершение службы: {SingleLine(reason)}" : "")
        + (XrayFailure is { } core ? $"\nПричина отказа Xray: {core}" : "")
        + (Check is { } check ? $"\nПопытка проверки: {check.Attempt} из {check.Limit}\nПопытки проверки:\n{check.History}" : "")
        + (Connection is { History.Length: > 0 } attemptHistory ? $"\nПопытки подключения:\n{attemptHistory.History}" : "")).TrimEnd();

    public string AttemptLine(int attempt) => FormattableString.Invariant($"{attempt}. {SingleLine(Stage)}: {SingleLine(ErrorType)} ({DurationMilliseconds:F0} мс)")
        + (AwgHandshake?.Transport is not { } udp ? "" : FormattableString.Invariant($"; UDP AWG: отправлено {udp.SentPackets}, получено {udp.ReceivedPackets}, ошибок отправки {udp.SendErrors}")
            + (udp.SocketRenewals > 0 ? FormattableString.Invariant($"; смен UDP-сокета AWG: {udp.SocketRenewals}") : ""));
}

public enum ServerProbeMode
{
    Fast,
    Https
}

public interface IServerProbe
{
    Task<ServerProbeResult> ProbeAsync(ImportedProfile profile, CancellationToken cancellationToken = default, ServerProbeMode mode = ServerProbeMode.Fast);
}

public interface IServerBatchProbe : IServerProbe
{
    Task<IReadOnlyList<ServerProbeResult>> ProbeManyAsync(IReadOnlyList<ImportedProfile> profiles, CancellationToken cancellationToken = default, ServerProbeMode mode = ServerProbeMode.Fast);
}

public interface IProgressiveServerProbe : IServerBatchProbe
{
    Task<IReadOnlyList<ServerProbeResult>> ProbeManyAsync(IReadOnlyList<ImportedProfile> profiles,
        IProgress<(int Index, ServerProbeResult Result)> progress, CancellationToken cancellationToken, ServerProbeMode mode);
}

public interface IActiveTunnelProbe
{
    Task<ServerProbeResult> ProbeActiveTunnelAsync(CancellationToken cancellationToken = default);
}
