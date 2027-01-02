using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

public static class AndroidVpnResumePolicyProvider
{
    // Configured in AndroidApp.OnCreate in every process, including :vpn.
    public static Func<AndroidVpnNetworkSettings>? ReadCurrent { get; set; }
}
