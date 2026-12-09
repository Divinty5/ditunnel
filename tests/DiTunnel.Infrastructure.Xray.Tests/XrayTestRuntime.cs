using System.Text.Json;

namespace DiTunnel.Infrastructure.Xray.Tests;

internal static class XrayTestRuntime
{
    public static string Find()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DiTunnel.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return Resolve(root.FullName, Environment.GetEnvironmentVariable("DITUNNEL_TEST_XRAY"), OperatingSystem.IsWindows());
    }

    internal static string Resolve(string root, string? configured, bool windows)
    {
        string runtime;
        if (configured is not null) runtime = configured;
        else if (windows)
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "eng", "xray-version.json")));
            var version = manifest.RootElement.GetProperty("version").GetString()!;
            runtime = Path.Combine(root, ".tools", "xray", version, "windows-x64", "xray.exe");
        }
        else runtime = Path.Combine(root, ".tools", "linux-runtime", "linux-x64", "xray");
        if (!File.Exists(runtime)) throw new FileNotFoundException("Prepare the pinned Xray runtime or set DITUNNEL_TEST_XRAY to an existing executable.", runtime);
        return runtime;
    }
}
