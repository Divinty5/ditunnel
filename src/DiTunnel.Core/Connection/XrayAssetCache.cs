using System.Buffers;
using System.Security.Cryptography;

namespace DiTunnel.Core.Connection;

/// <summary>Installs the exact bundled Xray database, preserving a complete previous copy on failure.</summary>
public static class XrayAssetCache
{
    public static void Ensure(string destination, Func<Stream> openSource, CancellationToken token = default)
    {
        byte[] expected;
        using (var source = openSource())
            expected = Hash(source, token);

        if (File.Exists(destination))
        {
            using var cached = File.OpenRead(destination);
            if (expected.AsSpan().SequenceEqual(Hash(cached, token)))
                return;
        }

        // A unique temporary file in the same directory enables an atomic rename.
        // Cancellation, I/O errors and process interruption must not truncate destination.
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var source = openSource())
            using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var actual = Hash(source, token, target);
                if (!expected.AsSpan().SequenceEqual(actual))
                    throw new IOException("The bundled Xray asset changed while copying.");
                target.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static byte[] Hash(Stream source, CancellationToken token, Stream? copyTo = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = source.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
                copyTo?.Write(buffer, 0, read);
            }
            token.ThrowIfCancellationRequested();
            return hash.GetHashAndReset();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
