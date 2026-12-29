using System.Text;
using System.Text.Json;
using DiTunnel.Core;
using DiTunnel.Core.Connection;

namespace DiTunnel.Core.Tests;

public sealed class AppExitHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public void HistoryDeduplicatesAndExpiresInThreeDays(string platform)
    {
        var old = new AppExitHistoryEntry(new(platform, "test", Now.AddDays(-4), 3, ProcessId: 1));
        var entries = Enumerable.Range(0, 30).Select(i => new AppExitHistoryEntry(new(platform, "test", Now.AddMinutes(-i), 0, ProcessId: i + 2))).ToArray();
        var result = AppExitHistory.Merge([old, .. entries], entries, Now);
        Assert.Equal(20, result.Length);
        Assert.DoesNotContain(result, e => e.Exit.ProcessId == 1);
        Assert.Equal(Now, result[0].Exit.Timestamp);
    }

    [Fact]
    public void ErrorsExpireIndependentlyAndUserCancellationIsNotAnError()
    {
        var entries = Enumerable.Range(0, 140).Select(i => new AppDiagnosticEvent(Now.AddSeconds(-i), AppDiagnosticEventKind.WorkerExited, "Runtime", Stage: "Xray"));
        var result = AppExitHistory.PruneErrors(entries.Append(new(Now.AddDays(-4), AppDiagnosticEventKind.WorkerExited, "Runtime"))
            .Append(new(Now, AppDiagnosticEventKind.ProbeFinished, "Cancelled")), Now);
        Assert.Equal(100, result.Length);
        Assert.All(result, e => Assert.Equal("Runtime", e.Code));
    }

    [Fact]
    public void ReusedPidMatchesOnlyRunsWhichHadAlreadyStarted()
    {
        AppRunDiagnostics[] runs = [new(10, 100, "old", []), new(10, 300, "new", [])];
        Assert.Equal("old", AppExitHistory.MatchRun(runs, 10, 200)!.Version);
        Assert.Equal("new", AppExitHistory.MatchRun(runs, 10, 400)!.Version);
        Assert.Null(AppExitHistory.MatchRun(runs, 11, 400));
        Assert.Null(AppExitHistory.MatchRun(runs, 10, 50));
    }

    [Fact]
    public void JournalAndReportAreBoundedAndDoNotIncludeRawSecrets()
    {
        const string secret = "https://example.test/secret?key=private";
        var events = Enumerable.Range(0, 100).Select(i => new AppDiagnosticEvent(Now.AddSeconds(-100 + i), AppDiagnosticEventKind.ProbeFinished,
            secret, Stage: secret, Memory: new(8000, 400, 200, true, 250, 400000, 900000, 4))).ToArray();
        var run = new AppRunDiagnostics(1, Now.AddMinutes(-5).ToUnixTimeMilliseconds(), "test", events);
        var exits = Enumerable.Range(0, 20).Select(i => new AppExitHistoryEntry(new("Android", "test", Now.AddMinutes(-i), 3, ProcessId: i + 1), run)).ToArray();
        var bytes = AppExitHistory.SerializeBounded(new(1, run, exits, events), Now);
        Assert.InRange(bytes.Length, 1, AppExitHistory.MaximumFileBytes);
        Assert.DoesNotContain(secret, Encoding.UTF8.GetString(bytes));
        var restored = JsonSerializer.Deserialize(bytes, DiTunnelJsonContext.Default.AppExitHistoryState)!;
        Assert.Equal(48, restored.CurrentRun!.Events.Length);
        var report = AppExitHistory.Format("test", "synthetic", restored.Exits, restored.CurrentRun, Now, restored.Errors);
        Assert.DoesNotContain(secret, report);
        Assert.Contains("за 3 дня", report);
        Assert.Contains("доступно=400", report);
    }

    [Theory]
    [InlineData(7, "2026-12-04 19:00:00 +07:00")]
    [InlineData(-3, "2026-12-04 09:00:00 -03:00")]
    public void LocalTimeIncludesOffsetAndHistoryStillUsesAbsoluteInstants(int hours, string expected)
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Synthetic", TimeSpan.FromHours(hours), "Synthetic", "Synthetic");
        var exit = new AppExitDiagnostics("Android", "test", Now, 0, ProcessId: 9, Status: 11, Importance: 100, PssKiB: 12345);
        var report = AppExitHistory.Format("test", "synthetic", [new(exit)], new(1, 0, "test", [new(Now, AppDiagnosticEventKind.MemoryWarning)]), Now, zone: zone);
        Assert.Contains(expected, report);
        Assert.DoesNotContain("Время UTC", report);
        Assert.Contains("Код завершения/сигнал: 11", report);
        Assert.Contains("Android не уточнил", report);
        Assert.Equal("Unknown", AppExitDiagnostics.ReasonName(exit.ReasonCode));
    }

    [Fact]
    public void DescriptionsAreReducedToFixedHintsAndNormalWorkerShutdownIsExcluded()
    {
        Assert.Equal("MemoryPressure", AppExitDiagnostics.DescriptionCode("lmkd killed private-profile https://example.test/key"));
        Assert.Equal("Unavailable", AppExitDiagnostics.DescriptionCode("private profile xyz"));
        Assert.False(AppExitHistory.KeepHelper(2));
        Assert.False(AppExitHistory.KeepHelper(1));
        Assert.True(AppExitHistory.KeepHelper(3));
        Assert.Equal("Other", AppExitDiagnostics.ReasonName(13));
        Assert.Equal("PackageUpdated", AppExitDiagnostics.ReasonName(16));
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public void MemoryWarningsKeepDistinctLevelsAndTimestampedContext(string platform)
    {
        var zone = TimeZoneInfo.Utc;
        AppDiagnosticEvent[] events = [
            new(Now.AddMinutes(-3), AppDiagnosticEventKind.MemorySample, Memory: new(8000, 3000, 200, false, 100)),
            new(Now.AddMinutes(-2), AppDiagnosticEventKind.MemoryWarning, Count: 40),
            new(Now.AddMinutes(-1), AppDiagnosticEventKind.MemoryWarning, Count: 80),
            new(Now, AppDiagnosticEventKind.MemoryWarning, Count: 80),
            new(Now, AppDiagnosticEventKind.MemoryWarning, Count: 20)];
        var run = new AppRunDiagnostics(1, Now.AddHours(-1).ToUnixTimeMilliseconds(), "test", events);
        var report = AppExitHistory.Format("test", "synthetic", [], run, Now, events, zone, platform);
        Assert.Contains("Важные ошибки за 3 дня: 3", report);
        Assert.Contains("уровень: 40 (Background) | повторений: 1", report);
        Assert.Contains("уровень: 80 (Complete) | повторений: 2", report);
        Assert.DoesNotContain("UiHidden", report);
        Assert.Contains("Время снимка памяти: 2026-12-04 11:57:00 +00:00", report);
        Assert.Contains("Контекст: 2026-12-04 11:59:00 +00:00 | MemoryWarning", report);
        Assert.Contains("уровень: 80 (Complete)", report);
        // An unknown/new trim level is preserved numerically, not guessed.
        var unknown = AppExitHistory.Format("test", "synthetic", [], null, Now,
            [new(Now, AppDiagnosticEventKind.MemoryWarning, Count: 45)], zone, platform);
        Assert.Contains("уровень: 45 (Unknown)", unknown);
    }

    [Theory]
    [InlineData(29, true)]
    [InlineData(30, false)]
    [InlineData(36, false)]
    public void OldAndroidExplainsMissingSystemExitHistory(int api, bool unsupported)
    {
        var report = AppExitHistory.Format("test", "synthetic", [], null, Now, androidApiLevel: api);
        Assert.Equal(unsupported, report.Contains("Системная история завершений недоступна"));
    }

    [Fact]
    public void CachedResourceLimitRemainsActionable()
    {
        var exit = new AppExitDiagnostics("Android", "test", Now, 9, ProcessId: 1, Importance: 400);
        Assert.True(AppExitHistory.RequiresAttention(exit));
        var report = AppExitHistory.Format("test", "synthetic", [new(exit)], null, Now);
        Assert.Contains("Завершений: 1; требующих внимания: 1", report);
        Assert.Contains("Причина завершения: ResourceLimit", report);
        Assert.DoesNotContain("Фоновых завершений интерфейса", report);
    }
    [Fact]
    public void NeighboringMatchingNativeExitsCollapseOnlyForSameKnownLifetime()
    {
        var run = new AppRunDiagnostics(13, Now.AddMinutes(-1).ToUnixTimeMilliseconds(), "test", []);
        var native = new NativeCrashDiagnostics("Available", 11, 1, Frames: [new("libmonodroid.so", 0x1234, "abcdef")]);
        var first = new AppExitDiagnostics("Android", "test", Now.AddSeconds(-1), 5, ProcessId: 13,
            Status: 0, PssKiB: 50000, NativeCrash: native);
        var second = first with { Timestamp = Now, Status = 11, PssKiB = null };
        var merged = Assert.Single(AppExitHistory.Merge([new(first, run)], [new(second, run)], Now));
        Assert.Equal(11, merged.Exit.Status);
        Assert.Equal(50000, merged.Exit.PssKiB);
        Assert.Equal(2, AppExitHistory.Merge([new(first, run)], [new(second, run with { StartedAt = run.StartedAt + 1 })], Now).Length);
        Assert.Equal(2, AppExitHistory.Merge([new(first, run)], [new(second, null)], Now).Length);
        Assert.Equal(2, AppExitHistory.Merge([new(first, run)], [new(second with { ProcessId = 14 }, run)], Now).Length);
        Assert.Equal(2, AppExitHistory.Merge([new(first, run)], [new(second with { NativeCrash = native with { Frames = [new("libfoo.so", 1, "ab")] } }, run)], Now).Length);
        Assert.Equal(2, AppExitHistory.Merge([new(first with { Timestamp = Now.AddSeconds(-4) }, run)], [new(second, run)], Now).Length);
    }

    [Fact]
    public void SeparateMemorySamplesArePreservedInReportAndLegacySamplesStillLoad()
    {
        var sample = new AppMemorySnapshot(8000, 2000, 100, false, 70, 120000, 340000, 3,
            VpnPssKiB: 180000, HelperPssKiB: 40000, SampledProcessCount: 3);
        var previous = sample with { VpnPssKiB = 200000 };
        var run = new AppRunDiagnostics(1, Now.AddMinutes(-1).ToUnixTimeMilliseconds(), "test",
            [new(Now.AddSeconds(-5), AppDiagnosticEventKind.MemorySample, Memory: previous),
             new(Now, AppDiagnosticEventKind.MemorySample, Memory: sample)]);
        var encoded = AppExitHistory.SerializeBounded(new(1, run, []), Now);
        var restored = JsonSerializer.Deserialize(encoded, DiTunnelJsonContext.Default.AppExitHistoryState)!;
        Assert.Equal(180000, restored.CurrentRun!.Events.Last().Memory!.VpnPssKiB);
        var report = AppExitHistory.Format("test", "synthetic", [], restored.CurrentRun, Now);
        Assert.Contains("VPN", report);
        Assert.Contains("UI", report);
        Assert.Null(AppExitHistory.Clean(new AppMemorySnapshot(8000, 2000, 100, false, 70)).VpnPssKiB);
    }
}
