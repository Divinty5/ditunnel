using DiTunnel.Core.Profiles;

namespace DiTunnel.Core.Connection;

public interface IProfileVpnEngine : IAsyncDisposable
{
    VpnStatus Status { get; }
    ImportedProfile? ActiveProfile => null;
    event EventHandler<VpnStatus>? StatusChanged;
    bool RequiresAdministrator { get; }
    bool IsNetworkProtectionActive => false;
    // A single owner must perform health checks and schedule reconnects. UI and
    // widgets consume Status instead of starting a second recovery loop.
    bool ManagesTunnelHealth => false;
    string NetworkRecoveryReport => "";
    bool HasNetworkJourneyDiagnostics => false;
    string NetworkJourneyReport => "";
    string FullNetworkJourneyReport => NetworkJourneyReport;
    Task ConnectAsync(ImportedProfile profile, CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    async Task SwitchAsync(ImportedProfile profile, CancellationToken cancellationToken = default)
    {
        await DisconnectAsync(cancellationToken);
        await ConnectAsync(profile, cancellationToken);
    }
}
