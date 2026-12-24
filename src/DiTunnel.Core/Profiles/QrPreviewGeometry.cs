namespace DiTunnel.Core.Profiles;

public readonly record struct QrPreviewGeometry(float ScaleX, float ScaleY, int RotationDegrees)
{
    // TextureView already applies sensor orientation. Its default fit independently
    // stretches both axes. Restore the natural oriented image proportions before
    // rotating for the display, and use the same physical scale for both axes.
    public static QrPreviewGeometry Calculate(int bufferWidth, int bufferHeight,
        int viewWidth, int viewHeight, int sensorOrientation, int displayRotation)
    {
        if (bufferWidth <= 0 || bufferHeight <= 0 || viewWidth <= 0 || viewHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(bufferWidth));
        if (sensorOrientation is not (0 or 90 or 180 or 270) || displayRotation is not (0 or 90 or 180 or 270))
            throw new ArgumentOutOfRangeException(nameof(sensorOrientation));

        var sensorSwapsAxes = sensorOrientation is 90 or 270;
        var naturalWidth = sensorSwapsAxes ? bufferHeight : bufferWidth;
        var naturalHeight = sensorSwapsAxes ? bufferWidth : bufferHeight;
        var displaySwapsAxes = displayRotation is 90 or 270;
        var screenWidth = displaySwapsAxes ? naturalHeight : naturalWidth;
        var screenHeight = displaySwapsAxes ? naturalWidth : naturalHeight;
        var cropScale = Math.Max(viewWidth / (float)screenWidth, viewHeight / (float)screenHeight);
        return new(cropScale * naturalWidth / viewWidth,
                   cropScale * naturalHeight / viewHeight,
                   -displayRotation);
    }
}