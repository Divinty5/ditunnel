using DiTunnel.App.ViewModels;
using DiTunnel.Core.Connection;

namespace DiTunnel.App.Tests;

public sealed class AndroidSplitDraftValidationTests
{
    [Fact]
    public void DraftCanRejectMixedActiveRulesWithoutDiscardingOtherMode()
    {
        var settings = new UserSettings { SplitTunnelMode = SplitTunnelMode.BypassSelected };
        var draft = new SplitTunnelRulesDraft(settings);
        draft.Capture(SplitTunnelMode.BypassSelected, "direct.example", ["com.example.direct"]);
        draft.Capture(SplitTunnelMode.ProxySelected, "proxy.example", ["com.example.proxy"]);

        Assert.True(AndroidSplitTunnelPolicy.HasMixedProxySelectedRules(draft.PolicyFor(SplitTunnelMode.ProxySelected)));
        Assert.False(AndroidSplitTunnelPolicy.HasMixedProxySelectedRules(draft.PolicyFor(SplitTunnelMode.BypassSelected)));
        Assert.False(AndroidSplitTunnelPolicy.HasMixedProxySelectedRules(draft.PolicyFor(SplitTunnelMode.ProxyAll)));
        Assert.Equal(SplitTunnelMode.BypassSelected, settings.SplitTunnelMode);

        draft.Capture(SplitTunnelMode.ProxySelected, "", ["com.example.proxy"]);
        AndroidSplitTunnelPolicy.Validate(draft.PolicyFor(SplitTunnelMode.ProxySelected));
        draft.ApplyTo(settings, SplitTunnelMode.ProxySelected);
        Assert.Equal(["com.example.proxy"], settings.GetSplitTunnelRules(SplitTunnelMode.ProxySelected).Processes);
        Assert.Equal(["direct.example"], settings.GetSplitTunnelRules(SplitTunnelMode.BypassSelected).Domains);
    }
}
