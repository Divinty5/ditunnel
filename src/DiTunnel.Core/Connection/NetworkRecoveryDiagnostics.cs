namespace DiTunnel.Core.Connection;

public enum RecoveryNetworkTransport { Unknown, Mobile, Wifi, Ethernet, Other }

public readonly record struct NetworkRecoveryState(bool SawVpn, bool? VpnRemoved = null,
    RecoveryNetworkTransport Transport = RecoveryNetworkTransport.Unknown, bool? NetworkChanged = null,
    bool? Validated = null, long? FirstValidatedMilliseconds = null)
{
    public NetworkRecoveryState Observe(bool? vpnPresent, long? previousPhysicalHandle, long? currentPhysicalHandle,
        RecoveryNetworkTransport transport, bool? validated, long milliseconds)
    {
        var sawVpn = SawVpn || vpnPresent == true;
        var physical = currentPhysicalHandle.HasValue;
        return new(sawVpn, sawVpn && vpnPresent.HasValue ? !vpnPresent.Value : null,
            physical ? transport : RecoveryNetworkTransport.Unknown,
            physical && previousPhysicalHandle.HasValue ? previousPhysicalHandle != currentPhysicalHandle : null,
            physical ? validated : null,
            FirstValidatedMilliseconds ?? (physical && validated == true ? milliseconds : null));
    }
}

// Only booleans, elapsed times and a transport category are included in reports.
// Network handles are compared in memory, never formatted or persisted.
public sealed record NetworkRecoveryDiagnostics(DateTimeOffset StartedAt, long? StopMilliseconds,
    bool? StopAcknowledged, bool? VpnNetworkRemoved, RecoveryNetworkTransport Transport,
    bool? NetworkChanged, bool? Validated, long? FirstValidatedMilliseconds, long ObservedMilliseconds,
    bool ObservationFinished, bool Interrupted, bool? XrayStopped = null)
{
    private static string Answer(bool? value) => value switch { true => "да", false => "нет", _ => "неизвестно" };
    public string ToDisplayString() =>
        $"Отключение: {StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}\n"
        + $"Остановка VPN (включая ожидание завершения): {(StopMilliseconds is { } stop ? $"{stop} мс" : "не завершена")}\n"
        + $"Ответ STOPPED: {Answer(StopAcknowledged)}\n"
        + $"Успешный ответ stopXray: {Answer(XrayStopped)}\n"
        + $"VPN-сеть исчезла из событий Android: {Answer(VpnNetworkRemoved)}\n"
        + $"Физическая сеть по умолчанию: {Transport switch { RecoveryNetworkTransport.Mobile => "Mobile", RecoveryNetworkTransport.Wifi => "Wi-Fi", RecoveryNetworkTransport.Ethernet => "Ethernet", RecoveryNetworkTransport.Other => "другая", _ => "не определена" }}\n"
        + $"Смена идентификатора физической сети: {Answer(NetworkChanged)}\n"
        + $"Интернет подтверждён Android (VALIDATED): {Answer(Validated)}\n"
        + $"Первое подтверждение физической сети: {(FirstValidatedMilliseconds is { } first ? $"{first} мс" : "не наблюдалось")}\n"
        + $"Наблюдение: {ObservedMilliseconds} мс ({(Interrupted ? "прервано новым подключением" : ObservationFinished ? "завершено" : "продолжается")})";
}
