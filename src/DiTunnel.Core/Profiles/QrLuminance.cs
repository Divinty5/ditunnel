namespace DiTunnel.Core.Profiles;

/// <summary>Extracts the luminance samples from a strided camera plane.</summary>
public static class QrLuminance
{
    public static byte[] CopyPlane(ReadOnlySpan<byte> data, int width, int height, int rowStride, int pixelStride)
    {
        if (width <= 0 || height <= 0 || rowStride <= 0 || pixelStride <= 0 ||
            (long)(width - 1) * pixelStride >= rowStride ||
            (long)(height - 1) * rowStride + (long)(width - 1) * pixelStride >= data.Length)
            throw new ArgumentException("Invalid luminance plane.");
        var result = new byte[checked(width * height)];
        for (var y = 0; y < height; y++)
        {
            if (pixelStride == 1)
                data.Slice(y * rowStride, width).CopyTo(result.AsSpan(y * width, width));
            else
                for (var x = 0; x < width; x++)
                    result[y * width + x] = data[y * rowStride + x * pixelStride];
        }
        return result;
    }

    public static byte[] RotateClockwise(ReadOnlySpan<byte> data, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > data.Length)
            throw new ArgumentException("Invalid luminance frame.");
        var result = new byte[checked(width * height)];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            result[x * height + height - y - 1] = data[y * width + x];
        return result;
    }
}
