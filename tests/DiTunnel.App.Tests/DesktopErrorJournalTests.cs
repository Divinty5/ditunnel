using DiTunnel.Core.Connection;
using System.IO.Compression;

namespace DiTunnel.App.Tests;

[CollectionDefinition("ErrorJournal", DisableParallelization = true)]
public class ErrorJournalCollection { }

[Collection("ErrorJournal")]
public sealed class DesktopErrorJournalTests
{
    [Fact]
    public void TrayFailureIsDistinguishableWithoutNativeExceptionText()
    {
        var directory = Directory.CreateTempSubdirectory("dt-tray-");
        try
        {
            using var journal = new DesktopErrorJournal("Windows", directory.FullName);
            Views.MainWindow.RecordTrayFailure(new InvalidOperationException("private profile text"));
            var report = journal.Report();
            Assert.Contains("Tray", report);
            Assert.DoesNotContain("private profile text", report);
            journal.Complete();
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Linux")]
    public void NormalExitAndManagedCrashHaveDifferentPersistentEvidence(string platform)
    {
        var root = Path.Combine(Path.GetTempPath(), "ditunnel-journal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using (var normal = new DesktopErrorJournal(platform, root)) normal.Complete();
            using (var fatal = new DesktopErrorJournal(platform, root))
            {
                Assert.DoesNotContain("Причина завершения:", fatal.Report());
                AppDiagnosticEvents.Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.ProbeFinished, "Timeout"));
                fatal.Capture(new InvalidOperationException("private https://example.test/secret?key=hidden"));
            }
            using var next = new DesktopErrorJournal(platform, root);
            var report = next.Report();
            Assert.Contains("ManagedCrash", report);
            Assert.Contains(platform, report);
            Assert.DoesNotContain("private", report);
            // One last-operation snapshot remains useful before a crash; it
            // must not become a separate operational-error list entry.
            Assert.Equal(1, report.Split("Timeout").Length - 1);
            var state = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(root, "app-diagnostic-history.json")), DiTunnel.Core.DiTunnelJsonContext.Default.AppExitHistoryState)!;
            Assert.DoesNotContain(state.Errors!, e => e.Code == "Timeout");
            var stored = File.ReadAllText(Path.Combine(root, "app-diagnostic-history.json"));
            Assert.DoesNotContain("example.test", stored);
            Assert.True(new FileInfo(Path.Combine(root, "app-diagnostic-history.json")).Length <= AppExitHistory.MaximumFileBytes);
            next.Complete();
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public void HangEvidenceSurvivesForcedExitAndRemainsTextOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), "ditunnel-journal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using (var journal = new DesktopErrorJournal("Windows", root))
            {
                AppDiagnosticEvents.Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.VpnStateChanged, "Error"));
                AppDiagnosticEvents.Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.UiHangDetected, Stage: "UI", DurationMilliseconds: 5000));
                Assert.Contains("VPN: Error", journal.Report());
            }
            using var next = new DesktopErrorJournal("Windows", root);
            string report = next.Report();
            Assert.Contains("Зависания интерфейса", report);
            Assert.Contains("UI не отвечает", report);
            Assert.Contains("VPN: Error", report);
            next.Complete();
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task SlowJournalWriteDoesNotBlockRecordingOrReport()
    {
        var root = Path.Combine(Path.GetTempPath(), "ditunnel-journal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var writing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int calls = 0;
        try
        {
            using var journal = new DesktopErrorJournal("Windows", root, (path, bytes) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    writing.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
                File.WriteAllBytes(path, bytes);
            });
            try
            {
                Assert.True(writing.Wait(TimeSpan.FromSeconds(5)));
                var record = Task.Run(() =>
                {
                    AppDiagnosticEvents.Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.VpnStateChanged, "Error"));
                    return journal.Report();
                });
                Assert.Contains("VpnStateChanged", await record.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            finally { release.Set(); }
            journal.Complete();
        }
        finally { Directory.Delete(root, true); }
    }
}
