using DiTunnel.Core.Connection;

namespace DiTunnel.App.Tests;

public sealed class AndroidResumeSettingsTests
{
    [Fact]
    public void SystemResumeReadsMostRecentlyPersistedPolicyInsteadOfOldSnapshot()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var settings = new UserSettings
            {
                SplitTunnelMode = SplitTunnelMode.BypassSelected, BlockAdsEnabled = true, Ipv4Only = true,
                ContextAdApplications = ["com.example.initial"]
            };
            settings.SetSplitTunnelRules(SplitTunnelMode.BypassSelected, ["example.test"], ["com.example.initial"]);
            settings.Save(path);
            var prior = UserSettings.ReadAndroidNetworkSettings(path);
            Assert.True(prior.BlockAds);
            Assert.True(prior.Ipv4Only);
            Assert.Equal(new[] { "example.test" }, prior.Split.Domains);
            settings.BlockAdsEnabled = false;
            settings.Ipv4Only = false;
            settings.ContextAdApplications = ["com.example.next"];
            settings.SetSplitTunnelRules(SplitTunnelMode.BypassSelected, ["other.test"], ["com.example.next"]);
            settings.Save(path);
            var current = UserSettings.ReadAndroidNetworkSettings(path);
            Assert.False(current.BlockAds);
            Assert.False(current.Ipv4Only);
            Assert.Equal(new[] { "other.test" }, current.Split.Domains);
            Assert.Equal(new[] { "com.example.next" }, current.Split.Processes);
            Assert.Equal(new[] { "com.example.next" }, current.ContextAdApplications);
            Assert.True(prior.BlockAds);
            Assert.Equal(new[] { "com.example.initial" }, prior.Split.Processes);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{broken")]
    [InlineData("{\"SplitTunnelMode\":999}")]
    public void SystemResumeDoesNotSilentlyDefaultUnreadablePolicy(string content)
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, content);
            Assert.ThrowsAny<Exception>(() => UserSettings.ReadAndroidNetworkSettings(path));
        }
        finally { Directory.Delete(dir, true); }
    }
}
