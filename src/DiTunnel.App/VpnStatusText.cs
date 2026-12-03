using DiTunnel.Core.Connection;

namespace DiTunnel.App;

// Shared by the main screen and Android widgets; translation remains at the UI boundary.
public static class VpnStatusText
{
    public static string ForState(VpnConnectionState state) => state switch
    {
        VpnConnectionState.Connecting or VpnConnectionState.Reconnecting => "Подключаем VPN…",
        VpnConnectionState.Connected => "VPN подключён",
        VpnConnectionState.Disconnecting => "Отключаем VPN…",
        VpnConnectionState.Error => "Не удалось подключиться",
        _ => "VPN отключён"
    };
}
