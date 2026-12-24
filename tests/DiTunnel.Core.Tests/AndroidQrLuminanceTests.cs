using DiTunnel.Core.Profiles;

namespace DiTunnel.Core.Tests;

public sealed class AndroidQrLuminanceTests
{
    [Fact]
    public void CopiesPaddedRowsWithoutReadingLastRowPadding()
    {
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 },
            QrLuminance.CopyPlane(new byte[] { 1, 2, 3, 99, 4, 5, 6 }, 3, 2, 4, 1));
    }

    [Fact]
    public void HandlesPixelStrideAndRowStride()
    {
        Assert.Equal(new byte[] { 1, 2, 3, 4 },
            QrLuminance.CopyPlane(new byte[] { 1, 88, 2, 88, 99, 3, 88, 4 }, 2, 2, 5, 2));
    }

    [Fact]
    public void RejectsTruncatedAndOverlappingRows()
    {
        Assert.Throws<ArgumentException>(() => QrLuminance.CopyPlane(new byte[5], 3, 2, 3, 1));
        Assert.Throws<ArgumentException>(() => QrLuminance.CopyPlane(new byte[8], 3, 2, 2, 1));
    }

    [Fact]
    public void RotatesRectangularFrameClockwise()
    {
        Assert.Equal(new byte[] { 4, 1, 5, 2, 6, 3 },
            QrLuminance.RotateClockwise(new byte[] { 1, 2, 3, 4, 5, 6 }, 3, 2));
    }
}
