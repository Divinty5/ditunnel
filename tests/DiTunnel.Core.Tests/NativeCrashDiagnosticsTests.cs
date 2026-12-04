using DiTunnel.Core.Connection;
using System.Text;

namespace DiTunnel.Core.Tests;

public sealed class NativeCrashDiagnosticsTests
{
    private static byte[] Var(ulong n) { var bytes = new List<byte>(); do { var b = (byte)(n & 127); n >>= 7; bytes.Add((byte)(b | (n > 0 ? 128 : 0))); } while (n > 0); return bytes.ToArray(); }
    private static byte[] Number(int field, ulong n) => [..Var((ulong)field << 3), ..Var(n)];
    private static byte[] Message(int field, byte[] data) => [..Var(((ulong)field << 3) | 2), ..Var((ulong)data.Length), ..data];
    private static byte[] Text(int field, string data) => Message(field, Encoding.UTF8.GetBytes(data));
    private static byte[] Trace(int pid = 42)
    {
        byte[] frame = [ ..Number(1, 0x1234), ..Text(6, "/data/app/private-token/lib/arm64/libgojni.so"), ..Text(8, "abcd1234"), ..Text(4, "private secret symbol"), ..Text(20, "future unknown field") ];
        byte[] thread = [ ..Text(2, "private thread name"), ..Message(4, frame), ..Text(5, "private memory dump") ];
        return [..Number(5, (ulong)pid), ..Number(6, 43), ..Message(10, [..Number(1,11), ..Number(3,1)]), ..Text(14,"abort https://example.test/secret?key=private"), ..Message(16, [..Number(1,44), ..Message(2,thread)]), ..Message(16, [..Number(1,43), ..Message(2,thread)]), ..Text(18,"private logs")];
    }
    [Fact]
    public void ReadsOnlyCrashingThreadAndSafeModuleOffsets()
    {
        using var stream = new MemoryStream(Trace());
        var result = NativeCrashDiagnostics.Read(stream, 42);
        Assert.Equal("Available", result.Availability);
        Assert.Equal("SIGSEGV", result.SignalName);
        var frame = Assert.Single(result.Frames!);
        Assert.Equal("libgojni.so", frame.Module);
        Assert.Equal(0x1234UL, frame.RelativePc);
        Assert.Equal("abcd1234", frame.BuildId);
        var report = new AppExitDiagnostics("Android", "test", DateTimeOffset.UtcNow, 5, NativeCrash: result).ToDisplayString();
        Assert.Contains("libgojni.so +0x1234", report);
        Assert.DoesNotContain("private", report);
        Assert.DoesNotContain("https:", report);
    }
    [Fact]
    public void RejectsWrongPidTruncatedMalformedAndOversizedTraces()
    {
        Assert.Equal("Malformed", NativeCrashDiagnostics.Read(new MemoryStream(Trace()), 99).Availability);
        Assert.Equal("Malformed", NativeCrashDiagnostics.Read(new MemoryStream([0xff,0xff,0xff]), 42).Availability);
        var trace = Trace();
        Assert.Equal("Malformed", NativeCrashDiagnostics.Read(new MemoryStream(trace[..^1]),42).Availability);
        Assert.Equal("TooLarge", NativeCrashDiagnostics.Read(new MemoryStream(new byte[NativeCrashDiagnostics.MaximumTraceBytes+1]),42).Availability);
    }
    [Fact]
    public void MergeKeepsEarlierDetailsIfAndroidHasRotatedTheTraceAway()
    {
        var now = DateTimeOffset.UtcNow;
        var full = new AppExitDiagnostics("Android","test",now,5,ProcessId:42,NativeCrash:NativeCrashDiagnostics.Read(new MemoryStream(Trace()),42));
        var result = AppExitHistory.Merge([new(full)], [new(full with {NativeCrash=NativeCrashDiagnostics.Unavailable})], now);
        Assert.Equal("Available", Assert.Single(result).Exit.NativeCrash!.Availability);
    }
}
