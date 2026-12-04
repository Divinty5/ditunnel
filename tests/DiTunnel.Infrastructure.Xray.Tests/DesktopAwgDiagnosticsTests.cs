using DiTunnel.Core.Connection;
using DiTunnel.Infrastructure.Xray;

namespace DiTunnel.Infrastructure.Xray.Tests;

public sealed class DesktopAwgDiagnosticsTests
{
    [Theory]
    [InlineData("Windows")]
    [InlineData("Linux")]
    public async Task CurrentAttemptKeepsConfirmedHandshakeIfSidecarBecomesUnreadable(string platform)
    {
        var root = Path.Combine(Path.GetTempPath(), "ditunnel-awg-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var ready = Path.Combine(root, "ready");
        try
        {
            File.WriteAllText(ready + ".status", "{\"version\":1,\"pid\":42,\"confirmed\":true,\"milliseconds\":201,\"sent\":6,\"received\":1,\"errors\":0,\"renewals\":0}");
            var confirmed = await DesktopAwgDiagnostics.WaitAsync(ready, 42, () => true, platform, CancellationToken.None);
            File.Delete(ready + ".status");
            var current = new ConnectionAttemptHistory().Record(ProbePolicy.Success(400, "HTTPS", "HTTPS", true, platform: platform), 2);
            var result = DesktopAwgDiagnostics.Attach(current, DesktopAwgDiagnostics.Read(ready, 42), confirmed);
            Assert.Equal(confirmed, result.Diagnostics!.AwgHandshake);
            Assert.Equal(2, result.Diagnostics.Connection!.Attempt);
            var failed = ProbePolicy.Failure(new TimeoutException(), "HTTPS", "HTTPS", 900, platform);
            result = DesktopAwgDiagnostics.Attach(failed, null, confirmed);
            Assert.False(result.Diagnostics!.ProfileConfirmed);
            Assert.Equal("Timeout", result.Diagnostics.ErrorType);
            Assert.Equal("HTTPS", result.Diagnostics.Stage);
            Assert.Null(result.Milliseconds);
            Assert.True(result.Diagnostics.AwgHandshake!.Confirmed);
            // A newer reading wins; the fallback is not a cache across helpers or sessions.
            var newer = confirmed with { Milliseconds = 202 };
            Assert.Equal(newer, DesktopAwgDiagnostics.Attach(result, newer, confirmed).Diagnostics!.AwgHandshake);
            Assert.Null(DesktopAwgDiagnostics.Attach(failed, null).Diagnostics!.AwgHandshake);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SnapshotRequiresVersionAndActualOwnerPidAndCannotReuseEarlierSuccess()
    {
        var root = Path.Combine(Path.GetTempPath(), "ditunnel-awg-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var ready = Path.Combine(root, "ready");
        try
        {
            File.WriteAllText(ready + ".status", "{\"version\":1,\"pid\":42,\"confirmed\":true,\"milliseconds\":201,\"sent\":6,\"received\":1,\"errors\":0,\"renewals\":0}");
            Assert.True(DesktopAwgDiagnostics.Read(ready, 42)!.Confirmed);
            Assert.Null(DesktopAwgDiagnostics.Read(ready, 43));
            File.WriteAllText(ready + ".status", "invalid partial update");
            Assert.Null(DesktopAwgDiagnostics.Read(ready, 42));
            var failure = ProbePolicy.Failure(new TimeoutException(), "Handshake AWG", "HTTPS", 18000, "Windows");
            Assert.False(DesktopAwgDiagnostics.Attach(failure, DesktopAwgDiagnostics.Read(ready, 42)).Diagnostics!.ProfileConfirmed);
            Assert.Null(DesktopAwgDiagnostics.Attach(failure, null).Diagnostics!.AwgHandshake);
        }
        finally { Directory.Delete(root, true); }
    }
}
