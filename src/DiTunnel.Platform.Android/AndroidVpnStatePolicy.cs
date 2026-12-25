using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

// A late STOPPED from a previous service must not acknowledge the current STOP.
internal sealed class AndroidStopRequest
{
    private readonly TaskCompletionSource<bool?> reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    internal Task<bool?> Reply => reply.Task;
    internal bool Confirm(string id, bool? xrayStopped) => id == Id && reply.TrySetResult(xrayStopped);
}

internal static class AndroidVpnStatePolicy
{
    internal static VpnConnectionState Observed(bool active, bool recovering, bool processAlive, bool systemVpnActive) =>
        active && processAlive && systemVpnActive ? VpnConnectionState.Connected
            : recovering && processAlive ? VpnConnectionState.Reconnecting : VpnConnectionState.Disconnected;

    internal static VpnStatus Reconcile(VpnStatus cached, VpnStatus observed, bool operationPending)
    {
        if (operationPending) return cached;
        if (cached.State == observed.State) return cached;
        if (cached.State == VpnConnectionState.Error && observed.State == VpnConnectionState.Disconnected) return cached;
        return observed;
    }

    // A broadcast can be delivered after a newer network session has updated the snapshot.
    internal static bool ShouldAcceptServiceReport(VpnConnectionState reported, VpnConnectionState observed) =>
        reported == observed || reported == VpnConnectionState.Error && observed != VpnConnectionState.Connected;
}
