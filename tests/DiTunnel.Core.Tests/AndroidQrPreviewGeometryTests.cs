using DiTunnel.Core.Profiles;

namespace DiTunnel.Core.Tests;

public sealed class AndroidQrPreviewGeometryTests
{
    [Theory]
    [InlineData(90, 0, 921, 2048)]
    [InlineData(270, 0, 921, 2048)]
    [InlineData(90, 90, 2048, 921)]
    [InlineData(90, 270, 2048, 921)]
    [InlineData(90, 180, 921, 2048)]
    [InlineData(0, 0, 1920, 1080)]
    [InlineData(0, 90, 1080, 1920)]
    [InlineData(180, 270, 1080, 1920)]
    public void CorrectsDefaultStretchWithoutRepeatingSensorRotation(int sensor, int display, int width, int height)
    {
        var result = QrPreviewGeometry.Calculate(1280, 720, width, height, sensor, display);
        var naturalWidth = sensor is 90 or 270 ? 720 : 1280;
        var naturalHeight = sensor is 90 or 270 ? 1280 : 720;
        var scaleX = width * result.ScaleX / naturalWidth;
        var scaleY = height * result.ScaleY / naturalHeight;
        Assert.Equal(scaleX, scaleY, 5);
        Assert.Equal(-display, result.RotationDegrees);
        var rotated = display is 90 or 270;
        var renderedWidth = rotated ? height * result.ScaleY : width * result.ScaleX;
        var renderedHeight = rotated ? width * result.ScaleX : height * result.ScaleY;
        Assert.True(renderedWidth >= width - .001f);
        Assert.True(renderedHeight >= height - .001f);
        Assert.True(Math.Abs(renderedWidth - width) < .001f || Math.Abs(renderedHeight - height) < .001f);
    }
}