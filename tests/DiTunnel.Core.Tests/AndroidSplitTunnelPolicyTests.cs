using DiTunnel.Core.Connection;
using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class AndroidSplitTunnelPolicyTests
{
    [Theory]
    [InlineData("example.invalid")]
    [InlineData("192.0.2.42")]
    [InlineData("2001:db8::1")]
    public void MixedProxySelectedRulesAreExplicitlyRejected(string domain)
    {
        var policy = new SplitTunnelPolicy(SplitTunnelMode.ProxySelected, [domain], ["com.example.app"]);
        var error = Assert.Throws<AndroidSplitTunnelConfigurationException>(() => AndroidSplitTunnelPolicy.ForXray(policy));
        Assert.Equal(AndroidSplitTunnelPolicy.MixedRulesMessage, error.Message);
        Assert.False(AndroidConnectionAttempts.CanRetry(error));
        var result = AndroidProbePolicy.StartupFailure(error, "Profile", 0);
        Assert.Equal(AndroidSplitTunnelPolicy.MixedRulesMessage, result.Message);
        Assert.Equal("Configuration", result.Diagnostics!.ErrorType);
        Assert.False(result.IsDeferred);
    }

    [Fact]
    public void ApplicationOnlyAllowListRoutesAdmittedTunTrafficThroughVpn()
    {
        var policy = new SplitTunnelPolicy(SplitTunnelMode.ProxySelected, [], ["com.example.app"]);
        Assert.Equal(SplitTunnelPolicy.Default, AndroidSplitTunnelPolicy.ForXray(policy));
    }

    [Theory]
    [InlineData(SplitTunnelMode.ProxySelected)]
    [InlineData(SplitTunnelMode.BypassSelected)]
    public void DomainRulesAreRetainedWhenAndroidTunSelectionDoesNotConflict(SplitTunnelMode mode)
    {
        string[] domains = ["example.invalid", "192.0.2.42"];
        var policy = new SplitTunnelPolicy(mode, domains, mode == SplitTunnelMode.BypassSelected ? ["com.example.app"] : []);
        var xray = AndroidSplitTunnelPolicy.ForXray(policy);
        Assert.Equal(mode, xray.Mode);
        Assert.Equal(domains, xray.Domains);
        Assert.Empty(xray.Processes);
    }

    [Fact]
    public void InactiveProxyAllRulesAndBlankEntriesDoNotTriggerValidation()
    {
        AndroidSplitTunnelPolicy.Validate(new(SplitTunnelMode.ProxyAll, ["example.invalid"], ["com.example.app"]));
        var policy = new SplitTunnelPolicy(SplitTunnelMode.ProxySelected, ["example.invalid"], ["  "]);
        Assert.Equal(SplitTunnelMode.ProxySelected, AndroidSplitTunnelPolicy.ForXray(policy).Mode);
    }

    [Fact]
    public void RemovedAppsCannotLeaveServiceAsOnlyAllowedApplication()
    {
        var policy = new SplitTunnelPolicy(SplitTunnelMode.ProxySelected, [], ["com.example.removed", "com.example.app"]);
        Assert.Throws<AndroidSplitTunnelConfigurationException>(() => AndroidSplitTunnelPolicy.ValidateSelectedApplications(policy, 0));
        AndroidSplitTunnelPolicy.ValidateSelectedApplications(policy, 1);
        AndroidSplitTunnelPolicy.ValidateSelectedApplications(policy with { Mode = SplitTunnelMode.BypassSelected }, 0);
        AndroidSplitTunnelPolicy.ValidateSelectedApplications(policy with { Processes = [] }, 0);
    }
}
