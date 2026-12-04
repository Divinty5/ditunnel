using DiTunnel.Core.Connection;
using DiTunnel.Infrastructure.Xray;

namespace DiTunnel.Infrastructure.Xray.Tests;

public sealed class DesktopAwgDiagnosticsTests
{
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
