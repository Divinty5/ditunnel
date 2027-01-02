using DiTunnel.Core.Connection;

namespace DiTunnel.Core.Tests;

public sealed class XrayAssetCacheTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("xray-assets-test-").FullName;

    [Fact]
    public void ReplacesNonemptyCorruptAssetOfSameLength()
    {
        var path = Path.Combine(directory, "geoip.dat");
        byte[] expected = [1, 2, 3, 4];
        File.WriteAllBytes(path, [1, 9, 3, 4]);
        XrayAssetCache.Ensure(path, () => new MemoryStream(expected));
        Assert.Equal(expected, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(directory));
    }

    [Fact]
    public void ReplacesStaleAssetWhenResourceChangesAndKeepsVerifiedCopy()
    {
        var path = Path.Combine(directory, "geosite.dat");
        byte[] first = [1, 2, 3], second = [3, 2, 1, 0];
        XrayAssetCache.Ensure(path, () => new MemoryStream(first));
        XrayAssetCache.Ensure(path, () => new MemoryStream(second));
        Assert.Equal(second, File.ReadAllBytes(path));

        int opens = 0;
        XrayAssetCache.Ensure(path, () => { opens++; return new MemoryStream(second); });
        Assert.Equal(1, opens);
        Assert.Single(Directory.GetFiles(directory));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterruptedCopyNeverInstallsPartialFile(bool existing)
    {
        var path = Path.Combine(directory, "geoip.dat");
        byte[] old = [1, 2, 3], expected = [4, 5, 6, 7];
        if (existing) File.WriteAllBytes(path, old);
        int opens = 0;
        Assert.Throws<IOException>(() => XrayAssetCache.Ensure(path,
            () => ++opens == 1 ? new MemoryStream(expected) : new InterruptedStream(expected)));

        Assert.Equal(existing, File.Exists(path));
        if (existing) Assert.Equal(old, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));

        XrayAssetCache.Ensure(path, () => new MemoryStream(expected));
        Assert.Equal(expected, File.ReadAllBytes(path));
    }

    [Fact]
    public void ResourceChangingDuringCopyPreservesPreviousAsset()
    {
        var path = Path.Combine(directory, "geosite.dat");
        byte[] old = [1, 2, 3];
        File.WriteAllBytes(path, old);
        var opens = 0;
        Assert.Throws<IOException>(() => XrayAssetCache.Ensure(path,
            () => new MemoryStream(++opens == 1 ? [4, 5, 6] : [4, 5, 7])));
        Assert.Equal(old, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public void CancelledCopyPreservesPreviousAsset()
    {
        var path = Path.Combine(directory, "geoip.dat");
        byte[] old = [1, 2, 3], expected = [4, 5, 6, 7];
        File.WriteAllBytes(path, old);
        using var cancel = new CancellationTokenSource();
        var opens = 0;
        Assert.Throws<OperationCanceledException>(() => XrayAssetCache.Ensure(path,
            () => ++opens == 1 ? new MemoryStream(expected) : new CancellingStream(expected, cancel), cancel.Token));
        Assert.Equal(old, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    private sealed class CancellingStream(byte[] content, CancellationTokenSource cancel) : MemoryStream(content)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            var result = base.Read(buffer, offset, Math.Min(count, 1));
            cancel.Cancel();
            return result;
        }
    }

    private sealed class InterruptedStream(byte[] content) : MemoryStream(content)
    {
        private bool started;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (started) throw new IOException("Synthetic interrupted copy.");
            started = true;
            return base.Read(buffer, offset, Math.Min(count, 1));
        }
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
