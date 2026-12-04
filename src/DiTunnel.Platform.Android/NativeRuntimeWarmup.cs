using System.Globalization;
using System.IO.Compression;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace DiTunnel.Platform.Android;

// .NET Android Mono's mutable P/Invoke cache has unlocked readers (dotnet/android#12696).
// Resolve common first-use imports on the Application thread before starting workers.
// This reduces exposure; it cannot protect symbols first used later in the process.
internal sealed class NativeRuntimeWarmup
{
    private readonly object sync = new();
    private bool prepared, rendererPrepared;

    internal void Run(Action platform, Action? renderer, Action<string, Exception> failed)
    {
        lock (sync)
        {
            if (!prepared)
            {
                prepared = true;
                Attempt("Sockets", WarmSockets);
                Attempt("Culture", WarmCulture);
                Attempt("Crypto", WarmCrypto);
                Attempt("Compression", WarmCompression);
                Attempt("Platform", platform);
            }
            if (renderer is not null && !rendererPrepared)
            {
                rendererPrepared = true;
                Attempt("Renderer", renderer);
            }
        }

        void Attempt(string stage, Action action)
        {
            try { action(); }
            catch (Exception error) { failed(stage, error); }
        }
    }

    private static void WarmSockets()
    {
        // No DNS, connect, bind, routes, or traffic. Descriptors are immediately closed.
        using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        tcp.NoDelay = true;
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _ = udp.SafeHandle;
    }

    private static void WarmCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        _ = culture.CompareInfo.Compare("a", "A", CompareOptions.IgnoreCase);
        _ = culture.TextInfo.ToUpper("a");
        _ = DateTimeOffset.UnixEpoch.ToString("O", culture);
        _ = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes("Di-Tunnel"));
    }

    private static void WarmCrypto()
    {
        Span<byte> data = stackalloc byte[32];
        RandomNumberGenerator.Fill(data);
        _ = SHA256.HashData(data);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(data);
        _ = hash.GetHashAndReset();
    }

    private static void WarmCompression()
    {
        using var buffer = new MemoryStream();
        using (var writer = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            writer.Write("Di-Tunnel"u8);
        buffer.Position = 0;
        using var reader = new GZipStream(buffer, CompressionMode.Decompress);
        Span<byte> data = stackalloc byte[9];
        reader.ReadExactly(data);
    }
}
