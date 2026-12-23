using DiTunnel.Core.Connection;

namespace DiTunnel.App.Tests;

public sealed class UiResponsivenessMonitorTests
{
    [Fact]
    public void UnresponsiveUiProducesOneDetectionAndOneRecovery()
    {
        var monitor = new UiHeartbeat();
        var initial = monitor.Check(1000, 0, 0);
        Assert.Equal(1L, initial.Send);
        for (long t = 2000; t < 6000; t += 1000)
        {
            var pending = monitor.Check(t, 0, 0);
            Assert.Null(pending.Send);
            Assert.Null(pending.Event);
        }
        var hang = monitor.Check(6000, 0, 0);
        Assert.Equal(AppDiagnosticEventKind.UiHangDetected, hang.Event);
        Assert.Equal(5000, hang.Duration);
        Assert.Null(monitor.Check(7000, 0, 0).Event);
        var recovered = monitor.Check(8000, 1, 7700);
        Assert.Equal(AppDiagnosticEventKind.UiHangRecovered, recovered.Event);
        Assert.Equal(6700, recovered.Duration);
        Assert.Equal(2L, recovered.Send);
        Assert.Null(monitor.Check(9000, 2, 8100).Event);
    }

    [Fact]
    public void SystemWidePauseDoesNotBecomeAUiHang()
    {
        var monitor = new UiHeartbeat();
        monitor.Check(1000, 0, 0);
        monitor.Check(2000, 0, 0);
        Assert.Null(monitor.Check(30000, 0, 0).Event);
        Assert.Null(monitor.Check(31000, 1, 30500).Event);
    }
}
