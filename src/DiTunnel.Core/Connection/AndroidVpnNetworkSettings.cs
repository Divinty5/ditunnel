namespace DiTunnel.Core.Connection;

// A snapshot of local, non-credential network settings read at system startup.
public sealed record AndroidVpnNetworkSettings(SplitTunnelPolicy Split, bool BlockAds, bool Ipv4Only,
    IReadOnlyList<string> ContextAdApplications);
