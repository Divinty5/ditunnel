namespace DiTunnel.App.Tests;

public sealed class LinuxBackgroundCloseTests
{
    [Fact]
    public void UpgradeOffersBackgroundChoiceButLaterExplicitExitPreferenceIsPreserved()
    {
        var root = Path.Combine(Path.GetTempPath(), "ditunnel-close-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "settings.json");
        try
        {
            File.WriteAllText(file, "{\"CloseAction\":\"exit\"}");
            var old = UserSettings.Load(file);
            Assert.True(old.EnableLinuxBackgroundClose());
            Assert.Equal("ask", old.CloseAction);
            old.Save(file);
            var updated = UserSettings.Load(file);
            updated.CloseAction = "exit"; // A deliberate choice after the new option was offered.
            updated.Save(file);
            var reopened = UserSettings.Load(file);
            Assert.False(reopened.EnableLinuxBackgroundClose());
            Assert.Equal("exit", reopened.CloseAction);
            Assert.True(AppPlatform.Linux.SupportsBackgroundWindow);
            Assert.False(AppPlatform.Linux.SupportsHideToTray); // GNOME without tray remains supported.
            Assert.False(AppPlatform.Android.SupportsBackgroundWindow);
        }
        finally { File.Delete(file); Directory.Delete(root); }
    }
}
