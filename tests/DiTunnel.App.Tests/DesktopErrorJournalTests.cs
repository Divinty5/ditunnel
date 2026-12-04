using DiTunnel.Core.Connection;
using System.IO.Compression;

namespace DiTunnel.App.Tests;

[CollectionDefinition("ErrorJournal", DisableParallelization = true)]
public class ErrorJournalCollection { }

[Collection("ErrorJournal")]
public sealed class DesktopErrorJournalTests
{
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
}
