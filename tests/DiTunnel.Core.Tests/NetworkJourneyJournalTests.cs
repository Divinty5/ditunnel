using DiTunnel.Core.Connection;

namespace DiTunnel.Core.Tests;

public sealed class NetworkJourneyJournalTests
{
    private static readonly JourneyNetworkState Mobile = new(RecoveryNetworkTransport.Mobile, true, true, false, true);
    [Fact]
    public async Task RecordsTransitionsAndBindingsWithoutPersistingNetworkHandles()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".journey");
        try
        {
            var j = new NetworkJourneyJournal(path);
            const long handle = 789123456789;
            j.Observe(handle, Mobile);
            j.Observe(handle, Mobile);
            j.Observe(handle, Mobile with { Validated = false });
            j.Bound(handle, Mobile with { Validated = false });
            j.Lost(handle);
            j.Observe(handle + 1, Mobile);
            j.Recovery();
            j.Status(new(VpnConnectionState.Reconnecting, "secret-profile-url"));
            j.Status(new(VpnConnectionState.Reconnecting, "another-secret"));
            await j.FlushAsync();
            var text = j.Report();
            Assert.Contains("сеть #1: появилась", text);
            Assert.Contains("VALIDATED=нет", text);
            Assert.Contains("VPN выбрал сеть #1", text);
            Assert.Contains("нет наблюдаемых физических сетей", text);
            Assert.Contains("сеть #2: появилась", text);
            Assert.Contains("запрошено восстановление", text);
            Assert.Single(text.Split('\n'), x => x.Contains("VPN: Reconnecting"));
            Assert.Single(text.Split('\n'), x => x.Contains("сеть #1: появилась"));
            Assert.DoesNotContain(handle.ToString(), File.ReadAllText(path));
            Assert.DoesNotContain("secret", text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RetainsBoundedRecentEventsAcrossProcessRestartAndMergesServiceLog()
    {
        var ui = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".journey");
        var vpn = ui + ".vpn";
        var now = DateTimeOffset.Now;
        try
        {
            var old = new NetworkJourneyJournal(ui, () => now.AddDays(-4));
            old.Observe(123, Mobile);
            await old.FlushAsync();
            var j = new NetworkJourneyJournal(ui, () => now);
            for (int i = 0; i < NetworkJourneyJournal.MaximumEntries + 30; i++) j.Observe(i + 1000, Mobile);
            await j.FlushAsync();
            Assert.True(File.ReadAllLines(ui).Length <= NetworkJourneyJournal.MaximumEntries);
            var service = new NetworkJourneyJournal(vpn, () => now);
            service.Bound(987654321, Mobile with { Transport = RecoveryNetworkTransport.Wifi });
            await service.FlushAsync();
            var restarted = new NetworkJourneyJournal(ui, () => now);
            await restarted.FlushAsync();
            var report = restarted.Report(vpn);
            Assert.Contains("VPN | VPN выбрал сеть #1 · Wi-Fi", report);
            Assert.DoesNotContain("987654321", report);
            Assert.DoesNotContain(now.AddDays(-4).ToString("yyyy-MM-dd"), report);
            Assert.True(File.ReadAllLines(ui).Length <= NetworkJourneyJournal.MaximumEntries);
        }
        finally { File.Delete(ui); File.Delete(vpn); }
    }

    [Fact]
    public async Task StorageFailureDoesNotPreventInMemoryDiagnostics()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "missing.log");
        var j = new NetworkJourneyJournal(path);
        j.Observe(1, Mobile);
        await j.FlushAsync();
        Assert.Contains("Mobile", j.Report());
    }
    [Fact]
    public async Task CompactReportShowsOnlyLatest48WithoutDiscardingFullJournal()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".journey");
        try
        {
            var j = new NetworkJourneyJournal(path);
            for (int i = 0; i < 80; i++) j.Observe(i + 1000, Mobile);
            await j.FlushAsync();
            var compact = j.Report(maximumReportEntries: 48);
            var full = j.Report();
            Assert.Equal(48, compact.Split('\n').Count(line => line.Contains(" | UI | ")));
            Assert.True(full.Split('\n').Count(line => line.Contains(" | UI | ")) > 48);
            Assert.Contains("48", compact);
        }
        finally { File.Delete(path); }
    }
}
