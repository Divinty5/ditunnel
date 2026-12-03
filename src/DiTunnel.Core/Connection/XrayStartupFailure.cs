namespace DiTunnel.Core.Connection;

public enum XrayStartupReason { Unknown, InvalidConfiguration, UnsupportedFlow, UnsupportedEncryption, UnsupportedFingerprint, InvalidRealityKey, MissingAssets, PortInUse, CoreBusy }

// Match fixed core phrases and return only generated categories. The original
// error can contain UUIDs, addresses, paths and keys and must never escape here.
public static class XrayStartupFailure
{
    public static XrayStartupReason Classify(string? error)
    {
        if (string.IsNullOrEmpty(error)) return XrayStartupReason.Unknown;
        bool Has(string value) => error.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("address already in use") || Has("only one usage of each socket address")) return XrayStartupReason.PortInUse;
        if (Has("already running")) return XrayStartupReason.CoreBusy;
        if (Has("failed to load geoip") || Has("failed to load geosite") || Has("failed to open file") && (Has("geoip.dat") || Has("geosite.dat"))) return XrayStartupReason.MissingAssets;
        if (Has("\"flow\" doesn't support") || Has("unsupported flow")) return XrayStartupReason.UnsupportedFlow;
        if (Has("unsupported \"encryption\"") || Has("invalid encryption")) return XrayStartupReason.UnsupportedEncryption;
        if (Has("unknown \"fingerprint\"") || Has("unknown fingerprint")) return XrayStartupReason.UnsupportedFingerprint;
        if (Has("reality") && (Has("invalid \"publickey\"") || Has("invalid public key"))) return XrayStartupReason.InvalidRealityKey;
        if (Has("failed to parse json config") || Has("failed to build outbound") || Has("failed to load config") || Has("invalid config")) return XrayStartupReason.InvalidConfiguration;
        return XrayStartupReason.Unknown;
    }

    public static bool IsConfiguration(XrayStartupReason reason) => reason is XrayStartupReason.InvalidConfiguration
        or XrayStartupReason.UnsupportedFlow or XrayStartupReason.UnsupportedEncryption or XrayStartupReason.UnsupportedFingerprint or XrayStartupReason.InvalidRealityKey;
}

public sealed class XrayStartupException(XrayStartupReason reason)
    : ProbeFailureException("Xray", XrayStartupFailure.IsConfiguration(reason) ? "Configuration" : reason == XrayStartupReason.MissingAssets ? "RuntimeAssets" : "Runtime")
{
    public XrayStartupReason Reason { get; } = reason;
}
