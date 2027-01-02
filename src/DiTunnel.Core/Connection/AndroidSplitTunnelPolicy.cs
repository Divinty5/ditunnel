namespace DiTunnel.Core.Connection;

public sealed class AndroidSplitTunnelConfigurationException(string message)
    : ProbeFailureException("Профиль", "Configuration", message);

public static class AndroidSplitTunnelPolicy
{
    public const string MixedRulesMessage = "В Android в режиме «Только выбранные через VPN» выберите либо домены/IP, либо приложения, но не оба списка одновременно.";
    public const string MissingApplicationsMessage = "Ни одно из выбранных для VPN приложений не установлено. Проверьте список приложений в настройках.";

    public static bool HasApplications(SplitTunnelPolicy policy) =>
        policy.Processes.Any(value => !string.IsNullOrWhiteSpace(value));

    public static bool HasMixedProxySelectedRules(SplitTunnelPolicy policy) =>
        policy.Mode == SplitTunnelMode.ProxySelected && HasApplications(policy)
        && policy.Domains.Any(value => !string.IsNullOrWhiteSpace(value));

    public static void Validate(SplitTunnelPolicy policy)
    {
        if (HasMixedProxySelectedRules(policy))
            throw new AndroidSplitTunnelConfigurationException(MixedRulesMessage);
    }

    public static SplitTunnelPolicy ForXray(SplitTunnelPolicy policy)
    {
        Validate(policy);
        // Android's application allow-list already limits traffic reaching TUN.
        if (policy.Mode == SplitTunnelMode.ProxySelected && HasApplications(policy))
            return SplitTunnelPolicy.Default;
        return new(policy.Mode, policy.Domains, []);
    }

    public static void ValidateSelectedApplications(SplitTunnelPolicy policy, int added)
    {
        if (policy.Mode == SplitTunnelMode.ProxySelected && HasApplications(policy) && added == 0)
            throw new AndroidSplitTunnelConfigurationException(MissingApplicationsMessage);
    }
}
