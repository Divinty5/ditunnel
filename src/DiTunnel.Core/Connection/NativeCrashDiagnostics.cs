using System.Text;

namespace DiTunnel.Core.Connection;

public sealed record NativeCrashFrame(string Module, ulong RelativePc, string BuildId);
public sealed record NativeCrashDiagnostics(string Availability, int Signal = 0, int SignalCode = 0, string MemoryError = "Unknown", NativeCrashFrame[]? Frames = null)
{
    public const int MaximumTraceBytes = 2 * 1024 * 1024;
    public static NativeCrashDiagnostics Unavailable { get; } = new("Unavailable");
    public string SignalName => Signal switch { 4 => "SIGILL", 5 => "SIGTRAP", 6 => "SIGABRT", 7 => "SIGBUS", 8 => "SIGFPE", 11 => "SIGSEGV", 31 => "SIGSYS", _ => "Signal" };
    public static NativeCrashDiagnostics Clean(NativeCrashDiagnostics item) => new(
        item.Availability is "Available" or "TooLarge" or "Malformed" or "Unsupported" ? item.Availability : "Unavailable",
        Math.Clamp(item.Signal, 0, 64), Math.Clamp(item.SignalCode, -128, 128),
        item.MemoryError is "UseAfterFree" or "DoubleFree" or "InvalidFree" or "BufferOverflow" or "BufferUnderflow" ? item.MemoryError : "Unknown",
        item.Frames?.OfType<NativeCrashFrame>().Take(8).Select(f => new NativeCrashFrame(ModuleName(f.Module ?? ""), Math.Min(f.RelativePc, 1UL << 48),
            f.BuildId is { Length: <= 128 } && f.BuildId.All(char.IsAsciiHexDigit) ? f.BuildId : "")).ToArray());
    internal static string ModuleName(string path)
    {
        var name = path.Replace('\\', '/').Split('/').Last();
        if (name is "linker" or "linker64" or "[vdso]" or "base.apk") return name;
        return name.Length <= 96 && name.StartsWith("lib", StringComparison.Ordinal) && name.EndsWith(".so", StringComparison.Ordinal)
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ? name : "unknown";
    }

    // ApplicationExitInfo returns an AOSP Tombstone protobuf on API 31+.
    // Select fields only: no registers, absolute pointers, abort messages,
    // command lines, log buffers, FD paths, memory mappings or memory dumps.
    // Schema: android.googlesource.com/platform/system/core/+/main/debuggerd/proto/tombstone.proto
    public static NativeCrashDiagnostics Read(Stream stream, int expectedPid)
    {
        try { return ReadCore(stream, expectedPid); }
        catch (IOException) { return Unavailable; }
    }
    private static NativeCrashDiagnostics ReadCore(Stream stream, int expectedPid)
    {
        using var buffer = new MemoryStream();
        var block = new byte[8192];
        int read;
        while ((read = stream.Read(block, 0, Math.Min(block.Length, MaximumTraceBytes + 1 - (int)buffer.Length))) > 0)
        {
            buffer.Write(block, 0, read);
            if (buffer.Length > MaximumTraceBytes) return new("TooLarge");
        }
        try { return Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), expectedPid); }
        catch (Exception error) when (error is FormatException or OverflowException or ArgumentException) { return new("Malformed"); }
    }
    private static NativeCrashDiagnostics Parse(ReadOnlySpan<byte> data, int expectedPid)
    {
        var input = new Wire(data);
        ulong pid = 0, tid = 0;
        var signal = 0; var code = 0; var memory = "Unknown";
        while (input.Next(out var field, out var number, out var bytes))
        {
            if (field == 5) pid = number;
            else if (field == 6) tid = number;
            else if (field == 10)
            {
                var detail = new Wire(bytes);
                while (detail.Next(out var f, out var n, out _))
                    if (f == 1) signal = checked((int)n); else if (f == 3) code = unchecked((int)n);
            }
            else if (field == 15)
            {
                var cause = new Wire(bytes);
                while (cause.Next(out var f, out _, out var value))
                    if (f == 2)
                    {
                        var detail = new Wire(value);
                        while (detail.Next(out var e, out var n, out _))
                            if (e == 2) memory = n switch { 1 => "UseAfterFree", 2 => "DoubleFree", 3 => "InvalidFree", 4 => "BufferOverflow", 5 => "BufferUnderflow", _ => "Unknown" };
                    }
            }
        }
        if (pid != (ulong)expectedPid || tid == 0 || signal is < 1 or > 64) return new("Malformed");
        var frames = new List<NativeCrashFrame>();
        input = new Wire(data);
        while (input.Next(out var field, out _, out var bytes))
        {
            if (field != 16) continue;
            var entry = new Wire(bytes); ulong key = 0; ReadOnlySpan<byte> thread = default;
            while (entry.Next(out var f, out var n, out var value))
                if (f == 1) key = n; else if (f == 2) thread = value;
            if (key != tid) continue;
            var detail = new Wire(thread);
            while (detail.Next(out var f, out _, out var value))
            {
                if (f != 4 || frames.Count >= 8) continue;
                var frame = new Wire(value); ulong pc = 0; var module = "unknown"; var buildId = "";
                while (frame.Next(out var e, out var n, out var text))
                {
                    if (e == 1) pc = n;
                    else if (e == 6 && text.Length <= 4096) module = ModuleName(Encoding.UTF8.GetString(text));
                    else if (e == 8 && text.Length <= 128) buildId = Encoding.UTF8.GetString(text);
                }
                frames.Add(new(module, pc, buildId));
            }
            break;
        }
        return Clean(new("Available", signal, code, memory, frames.ToArray()));
    }
    private ref struct Wire(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> data = data;
        private int offset;
        private ulong Varint()
        {
            ulong value = 0;
            for (var shift = 0; shift < 70; shift += 7)
            {
                if (offset >= data.Length) throw new FormatException();
                var next = data[offset++];
                if (shift == 63 && next > 1) throw new FormatException();
                value |= (ulong)(next & 127) << shift;
                if (next < 128) return value;
            }
            throw new FormatException();
        }
        public bool Next(out int field, out ulong number, out ReadOnlySpan<byte> bytes)
        {
            field = 0; number = 0; bytes = default;
            if (offset == data.Length) return false;
            var tag = Varint(); field = checked((int)(tag >> 3));
            if (field == 0) throw new FormatException();
            int size;
            switch (tag & 7)
            {
                case 0: number = Varint(); return true;
                case 1: size = 8; break;
                case 2: size = checked((int)Varint()); break;
                case 5: size = 4; break;
                default: throw new FormatException();
            }
            if (size > data.Length - offset) throw new FormatException();
            if ((tag & 7) == 2) bytes = data.Slice(offset, size);
            offset += size;
            return true;
        }
    }
}
