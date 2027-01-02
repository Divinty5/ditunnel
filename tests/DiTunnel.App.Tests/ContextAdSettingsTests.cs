namespace DiTunnel.App.Tests;

public sealed class ContextAdSettingsTests
{
    [Fact]
    public void SelectionPersistsAndUpdatesOnlyActiveAndroidNetworkFingerprint()
    {
        var settings = new UserSettings { BlockAdsEnabled = true };
        var android = settings.NetworkSettingsFingerprint(AppPlatform.Android);
        var windows = settings.NetworkSettingsFingerprint(AppPlatform.Windows);
        settings.ContextAdApplications = ["com.example.second", "com.example.first"];
        Assert.NotEqual(android, settings.NetworkSettingsFingerprint(AppPlatform.Android));
        Assert.Equal(windows, settings.NetworkSettingsFingerprint(AppPlatform.Windows));
        var selected = settings.NetworkSettingsFingerprint(AppPlatform.Android);
        settings.ContextAdApplications.Reverse();
        Assert.Equal(selected, settings.NetworkSettingsFingerprint(AppPlatform.Android));
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            settings.Save(path);
            var loaded = UserSettings.Load(path);
            Assert.Equal(settings.ContextAdApplications, loaded.ContextAdApplications);
            Assert.Equal(selected, loaded.NetworkSettingsFingerprint(AppPlatform.Android));
        }
        finally { Directory.Delete(dir, true); }
        settings.BlockAdsEnabled = false;
        var disabled = settings.NetworkSettingsFingerprint(AppPlatform.Android);
        settings.ContextAdApplications.Clear();
        Assert.Equal(disabled, settings.NetworkSettingsFingerprint(AppPlatform.Android));
    }
}
