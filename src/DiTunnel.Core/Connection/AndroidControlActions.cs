namespace DiTunnel.Core.Connection;

public static class AndroidControlActions
{
    public const string Toggle = "com.divintyinteractive.ditunnel.control.TOGGLE";
    public const string Disconnect = "com.divintyinteractive.ditunnel.control.DISCONNECT";

    // A stop action must cancel the engine operation before waiting for a gate
    // owned by that very operation. An explicit stop is never a toggle.
    public static bool ShouldDisconnectBeforeGate(string? action, VpnConnectionState state) =>
        action == Disconnect || action == Toggle &&
        state is VpnConnectionState.Connecting or VpnConnectionState.Reconnecting;

    // Legacy notification stops and OS revocation do not carry the controller's
    // internal STOP acknowledgement. Ignore delayed reports from an old process.
    public static bool IsCurrentExternalStop(string? requestId, int reportingPid, int currentPid) =>
        requestId is null && reportingPid > 0 && reportingPid == currentPid;
}
