using DiTunnel.Core.Connection;

namespace DiTunnel.Core.Tests;

public sealed class CachedUiExitTests
{
    [Theory]
    [InlineData(3, 0)]
    [InlineData(13, 0)]
    [InlineData(2, 9)]
    public void CachedUiStopsAreCompactButForegroundAndWorkerFailuresRemainVisible(int reason, int signal)
    {
        var now = DateTimeOffset.UtcNow;
        var cached = new AppExitDiagnostics("Android", "test", now, reason, ProcessId: 1,
            ProcessRole: "Main", Status: signal, Importance: 400);
        Assert.True(AppExitHistory.IsCachedUiStop(cached));
        Assert.False(AppExitHistory.RequiresAttention(cached));
        var crash = cached with { ReasonCode = 5 };
        var foreground = cached with { ReasonCode = 3, Importance = 100, ProcessId = 2 };
        var worker = cached with { ReasonCode = 3, ProcessRole = "Probe", ProcessId = 3 };
        foreach (var actionable in new[] { crash, foreground, worker, cached with { ReasonCode = 9 }, cached with { ReasonCode = 17 } })
            Assert.True(AppExitHistory.RequiresAttention(actionable));
        Assert.False(AppExitHistory.RequiresConservativeProbes(cached));
        Assert.True(AppExitHistory.RequiresConservativeProbes(worker));
        var report = AppExitHistory.Format("test", "synthetic", [new(cached), new(foreground), new(worker)], null, now);
        Assert.Contains("Завершений: 3; требующих внимания: 2", report);
        Assert.Contains("Фоновых завершений интерфейса: 1", report);
        Assert.Contains("Процесс: Probe", report);
        Assert.Contains("Важность процесса: 100", report);
    }
}
