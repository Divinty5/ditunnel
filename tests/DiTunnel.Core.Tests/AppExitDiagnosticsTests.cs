using DiTunnel.Core.Connection;

namespace DiTunnel.Core.Tests;

public sealed class AppExitDiagnosticsTests
{
    [Fact]
    public void ExpectedHelperDeathsAndStalePidRecordsAreNotApplicationCrashes()
    {
        AppExitDiagnostics.Candidate[] entries = [new("sample.app:awgprobe", 1, 200, 2), new("sample.app", 2, 100, 5), new("sample.app", 3, 150, 10)];
        Assert.Equal(2, AppExitDiagnostics.SelectOwnExit(entries, "sample.app", 0, 0)!.Pid);
        Assert.Equal(3, AppExitDiagnostics.SelectOwnExit(entries, "sample.app", 3, 140)!.Pid);
        Assert.Null(AppExitDiagnostics.SelectOwnExit(entries, "sample.app", 2, 101));
        Assert.Null(AppExitDiagnostics.SelectOwnExit(entries.Take(1), "sample.app", 0, 0));
    }
    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public void ExitReportContainsGeneratedDetailsWithoutExceptionMessages(string platform)
    {
        var exception = new ObjectDisposedException("synthetic-private-profile", "https://example.test/secret?key=synthetic");
        var report = new AppExitDiagnostics(platform, "0.7.2-hy2.11", DateTimeOffset.UnixEpoch, -1,
            AppExitDiagnostics.ExceptionCode(exception)).ToDisplayString();
        Assert.Contains("Причина завершения: ManagedCrash", report);
        Assert.Contains("System.ObjectDisposedException", report);
        Assert.DoesNotContain("synthetic", report);
        Assert.DoesNotContain("https://", report);
        Assert.DoesNotContain("Профиль:", report);
    }

    [Theory]
    [InlineData(3, "LowMemory")]
    [InlineData(4, "Crash")]
    [InlineData(5, "NativeCrash")]
    [InlineData(12, "DependencyDied")]
    [InlineData(0, "Unknown")]
    public void SystemExitCodesHaveSharedNames(int reason, string expected) => Assert.Equal(expected, AppExitDiagnostics.ReasonName(reason));

    [Fact]
    public void InvalidExceptionMetadataIsOmitted()
    {
        var report = new AppExitDiagnostics("Android", "test", DateTimeOffset.UnixEpoch, 0, "https://example.test/private").ToDisplayString();
        Assert.DoesNotContain("https://", report);
        Assert.DoesNotContain("Тип исключения:", report);
        Assert.True(AppExitDiagnostics.IsCode("0.7.2-hy2.11"));
    }
}
