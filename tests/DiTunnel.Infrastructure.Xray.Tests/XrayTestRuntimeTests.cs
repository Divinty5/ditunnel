namespace DiTunnel.Infrastructure.Xray.Tests;

public sealed class XrayTestRuntimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CleanCheckoutUsesPinnedRuntimeAndHonoursExplicitOverride(bool windows)
    {
        var root = Path.Combine(Path.GetTempPath(), "ditunnel-runtime-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "eng"));
        try
        {
            File.WriteAllText(Path.Combine(root, "eng", "xray-version.json"), "{\"version\":\"26.11.9\"}");
            var runtime = windows ? Path.Combine(root, ".tools", "xray", "26.11.9", "windows-x64", "xray.exe")
                : Path.Combine(root, ".tools", "linux-runtime", "linux-x64", "xray");
            Assert.Throws<FileNotFoundException>(() => XrayTestRuntime.Resolve(root, null, windows));
            Directory.CreateDirectory(Path.GetDirectoryName(runtime)!);
            File.WriteAllBytes(runtime, []);
            Assert.Equal(runtime, XrayTestRuntime.Resolve(root, null, windows));
            var configured = Path.Combine(root, "explicit-runtime");
            File.WriteAllBytes(configured, []);
            Assert.Equal(configured, XrayTestRuntime.Resolve(root, configured, windows));
            File.Delete(configured);
            Assert.Throws<FileNotFoundException>(() => XrayTestRuntime.Resolve(root, configured, windows));
        }
        finally { Directory.Delete(root, true); }
    }
}
