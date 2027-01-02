using DiTunnel.App;
using DiTunnel.Linux;
using DiTunnel.Platform.Linux.Desktop;

namespace DiTunnel.Platform.Linux.Tests;

public sealed class PackagingTests
{
    [Fact]
    public void AutostartIsIdempotentAndPreservesForeignEntries()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            LinuxAutostart.SetEnabled(directory, true);
            var path = Path.Combine(directory, "autostart", "org.divinty5.DiTunnel.desktop");
            var content = File.ReadAllText(path);
            Assert.Contains("Exec=/usr/bin/di-tunnel --autostart", content);
            LinuxAutostart.SetEnabled(directory, true);
            Assert.Equal(content, File.ReadAllText(path));
            LinuxAutostart.SetEnabled(directory, false);
            LinuxAutostart.SetEnabled(directory, false);
            Assert.False(File.Exists(path));
            File.WriteAllText(path, "[Desktop Entry]\nName=Foreign\n");
            Assert.Throws<IOException>(() => LinuxAutostart.SetEnabled(directory, true));
            Assert.Throws<IOException>(() => LinuxAutostart.SetEnabled(directory, false));
            Assert.Contains("Foreign", File.ReadAllText(path));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("wrong.deb")]
    [InlineData("Di-Tunnel-0.6.0-linux-amd64.deb.sha256")]
    public void ChecksumForAnotherAssetIsRejected(string name) =>
        Assert.Throws<InvalidDataException>(() => LinuxUpdateInstaller.ParseChecksum(new string('a', 64) + "  " + name, "Di-Tunnel-0.6.0-linux-amd64.deb"));

    [Fact]
    public void NamedChecksumIsRequiredAndAmbiguousChecksumsAreRejected()
    {
        const string name = "Di-Tunnel-0.6.0-linux-amd64.deb";
        var hash = new string('a', 64);
        Assert.Equal(hash, LinuxUpdateInstaller.ParseChecksum(hash + "  " + name + "\n", name));
        Assert.Throws<InvalidDataException>(() => LinuxUpdateInstaller.ParseChecksum(hash, name));
        Assert.Throws<InvalidDataException>(() => LinuxUpdateInstaller.ParseChecksum(hash + "  " + name + "\n" + hash + "  " + name, name));
    }

    [Theory]
    [InlineData("0.7.6", "installed 0.7.6", true)]
    [InlineData("0.7.6", "installed 0.7.6-1", false)]
    [InlineData("0.7.6-wi-fi.2", "installed 0.7.6-wi-fi.2-1", true)]
    [InlineData("0.7.6-wi-fi.2", "installed 0.7.6-wi-fi.2", true)]
    [InlineData("0.7.6-wi-fi.2", "installed 0.7.6-wi-fi.1-1", false)]
    [InlineData("0.7.6-wi-fi.2", "unpacked 0.7.6-wi-fi.2-1", false)]
    [InlineData("0.7.7-audit.1", "installed 1:0.7.7-70032+audit.1", true)]
    [InlineData("0.7.7-wi-fi.2", "installed 1:0.7.7-70032+wi+fi.2", true)]
    [InlineData("0.7.7-audit.1", "installed 1:0.7.7-70032+filter.2", false)]
    [InlineData("0.8.0", "installed 1:0.8.0-70033", true)]
    [InlineData("0.8.0", "installed 1:0.8.0-70033+rc.1", false)]
    public void UpdateConfirmsTheCorrectInstalledDebianVersion(string label, string status, bool expected)
    {
        Assert.True(ReleaseVersion.TryParse(label, out var release));
        Assert.Equal(expected, LinuxUpdateInstaller.MatchesInstalledVersion(status, release));
    }
    [Fact]
    public void UpdateRequiresExactDownloadedPackageVersion()
    {
        Assert.True(ReleaseVersion.TryParse("0.7.7-audit.1", out var release));
        Assert.False(LinuxUpdateInstaller.MatchesInstalledVersion("installed 1:0.7.7-70031+audit.1", release, "1:0.7.7-70032+audit.1"));
        Assert.True(LinuxUpdateInstaller.MatchesInstalledVersion("installed 1:0.7.7-70032+audit.1", release, "1:0.7.7-70032+audit.1"));
    }
}
