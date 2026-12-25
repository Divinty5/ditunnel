using Android.Net;
using DiTunnel.Core.Connection;
using System.Diagnostics;

namespace DiTunnel.Platform.Android;

// Read-only observer. Nothing in this class participates in deciding when to
// connect, disconnect, bind sockets, or retry. Callbacks record metadata only.
internal sealed class AndroidNetworkRecoveryDiagnostics : IDisposable
{
    private readonly object gate = new();
    private readonly Queue<NetworkRecoveryDiagnostics> history = new();
    private readonly ConnectivityManager? manager;
    private readonly DefaultCallback? callback;
    private DefaultNetwork? current;
    private bool? vpnPresent;
    private Observation? active;

    internal AndroidNetworkRecoveryDiagnostics(ConnectivityManager? manager)
    {
        this.manager = manager;
        if (manager is null) return;
        var candidate = new DefaultCallback(this);
        try { manager.RegisterDefaultNetworkCallback(candidate); callback = candidate; }
        catch { candidate.Dispose(); } // Optional diagnostics must never prevent VPN startup.
    }

    internal void Begin(long? physicalHandle)
    {
        lock (gate)
        {
            FinishLocked(interrupted: true);
            active = new Observation(physicalHandle, vpnPresent == true);
            UpdateLocked();
        }
    }

    internal void Acknowledge(bool acknowledged, bool? xrayStopped = null)
    {
        lock (gate) if (active is { } observation)
        {
            observation.StopAcknowledged = acknowledged;
            observation.XrayStopped = xrayStopped;
        }
    }

    internal void StopFinished(bool completed)
    {
        Observation? observation;
        lock (gate)
        {
            observation = active;
            if (observation is null) return;
            if (completed) observation.StopMilliseconds = observation.Watch.ElapsedMilliseconds;
            UpdateLocked();
        }
        _ = FinishAfterWindowAsync(observation);
    }

    private async Task FinishAfterWindowAsync(Observation observation)
    {
        await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        lock (gate)
            if (ReferenceEquals(active, observation)) FinishLocked(interrupted: false);
    }

    internal void Interrupt()
    {
        lock (gate) FinishLocked(interrupted: true);
    }

    internal void ObserveVpn(bool present)
    {
        lock (gate) { vpnPresent = present; UpdateLocked(); }
    }

    private void ObserveDefault(DefaultNetwork? value, long lostHandle = 0)
    {
        lock (gate)
        {
            if (lostHandle != 0 && current?.Handle != lostHandle) return;
            current = value;
            UpdateLocked();
        }
    }

    private void UpdateLocked()
    {
        if (active is not { } observation) return;
        observation.State = observation.State.Observe(vpnPresent, observation.PhysicalHandle,
            current?.Physical == true ? current.Handle : null, current?.Transport ?? RecoveryNetworkTransport.Unknown,
            current?.Validated, observation.Watch.ElapsedMilliseconds);
    }

    private void FinishLocked(bool interrupted)
    {
        if (active is not { } observation) return;
        history.Enqueue(observation.Snapshot(finished: true, interrupted));
        while (history.Count > 3) history.Dequeue();
        active = null;
    }

    internal string Report
    {
        get
        {
            lock (gate)
            {
                var records = history.ToList();
                if (active is { } observation) records.Add(observation.Snapshot(finished: false, interrupted: false));
                if (records.Count == 0) return "";
                return "Восстановление сети после VPN\n" + string.Join("\n\n",
                    records.TakeLast(3).Reverse().Select(record => record.ToDisplayString()));
            }
        }
    }

    public void Dispose()
    {
        Interrupt();
        if (callback is null) return;
        try { manager?.UnregisterNetworkCallback(callback); } catch { }
        callback.Dispose();
    }

    private sealed record DefaultNetwork(long Handle, bool Physical, bool Validated, RecoveryNetworkTransport Transport);

    private sealed class DefaultCallback(AndroidNetworkRecoveryDiagnostics owner) : ConnectivityManager.NetworkCallback
    {
        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities capabilities)
        {
            var physical = capabilities.HasCapability(NetCapability.NotVpn)
                && capabilities.HasCapability(NetCapability.Internet);
            var transport = capabilities.HasTransport(TransportType.Cellular) ? RecoveryNetworkTransport.Mobile
                : capabilities.HasTransport(TransportType.Wifi) ? RecoveryNetworkTransport.Wifi
                : capabilities.HasTransport(TransportType.Ethernet) ? RecoveryNetworkTransport.Ethernet
                : RecoveryNetworkTransport.Other;
            owner.ObserveDefault(new(network.NetworkHandle, physical, capabilities.HasCapability(NetCapability.Validated), transport));
        }

        public override void OnLost(Network network) => owner.ObserveDefault(null, network.NetworkHandle);
        public override void OnAvailable(Network network) => owner.ObserveDefault(null);
    }

    private sealed class Observation(long? physicalHandle, bool sawVpn)
    {
        public readonly Stopwatch Watch = Stopwatch.StartNew();
        public readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
        public readonly long? PhysicalHandle = physicalHandle;
        public NetworkRecoveryState State = new(sawVpn);
        public bool? StopAcknowledged;
        public bool? XrayStopped;
        public long? StopMilliseconds;
        public NetworkRecoveryDiagnostics Snapshot(bool finished, bool interrupted) => new(StartedAt, StopMilliseconds,
            StopAcknowledged, State.VpnRemoved, State.Transport, State.NetworkChanged, State.Validated, State.FirstValidatedMilliseconds,
            Watch.ElapsedMilliseconds, finished, interrupted, XrayStopped);
    }
}
