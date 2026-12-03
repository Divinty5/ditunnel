using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

internal static class AndroidAwgHandshakeRecovery
{
    // Let the protocol retry on each flow first. Retain the same total 18s budget.
    internal static bool ShouldRenew(TimeSpan elapsed, int attemptedRenewals, ProbeAwgTransportDiagnostics? udp) =>
        attemptedRenewals is >= 0 and < 2 && elapsed >= TimeSpan.FromSeconds(6 * (attemptedRenewals + 1))
        && udp is { SentPackets: > 0, ReceivedPackets: 0, SendErrors: 0 };
}
