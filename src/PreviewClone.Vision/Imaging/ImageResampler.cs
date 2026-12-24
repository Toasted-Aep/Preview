namespace PreviewClone.Vision.Imaging;

/// <summary>Resampling helpers for interleaved byte images and single-channel float planes.</summary>
internal static class ImageResampler
{
    /// <summary>Returns the size that fits <paramref name="width"/> × <paramref name="height"/> into a square of
    /// <paramref name="maxSide"/> pixels, keeping the aspect ratio (never upscales).</summary>
    /// <param name="width">The source width.</param>
    /// <param name="height">The source height.</param>
    /// <param name="maxSide">The longest allowed side.</param>
    /// <returns>The fitted size (each side at least 1).</returns>
    public static (int Width, int Height) FitWithin(int width, int height, int maxSide)
    {
        var longest = Math.Max(width, height);
        if (longest <= maxSide)
        {
            return (width, height);
        }

        var scale = (double)maxSide / longest;
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>Downscales (box/area average) or copies an interleaved byte image; upscaling falls back to bilinear.</summary>
    /// <param name="src">The source bytes (<paramref name="channels"/> per pixel, no padding).</param>
    /// <param name="width">The source width.</param>
    /// <param name="height">The source height.</param>
    /// <param name="channels">Bytes per pixel.</param>
    /// <param name="dstWidth">The target width.</param>
    /// <param name="dstHeight">The target height.</param>
    /// <returns>The resampled bytes.</returns>
    public static byte[] ResizeArea(byte[] src, int width, int height, int channels, int dstWidth, int dstHeight)
    {
        if (dstWidth == width && dstHeight == height)
        {
            return (byte[])src.Clone();
        }

        if (dstWidth > width || dstHeight > height)
        {
            return ResizeBilinear(src, width, height, channels, dstWidth, dstHeight);
        }

        var dst = new byte[(long)dstWidth * dstHeight * channels];
        var sx = (double)width / dstWidth;
        var sy = (double)height / dstHeight;
        Parallel.For(0, dstHeight, () => new double[channels], (dy, _, acc) =>
        {
            var y0 = dy * sy;
            var y1 = y0 + sy;
            for (var dx = 0; dx < dstWidth; dx++)
            {
                var x0 = dx * sx;
                var x1 = x0 + sx;
                Array.Clear(acc);
                double total = 0;
                for (var y = (int)y0; y < Math.Min(height, (int)Math.Ceiling(y1)); y++)
                {
                    var wy = Math.Min(y + 1, y1) - Math.Max(y, y0);
                    if (wy <= 0)
                    {
                        continue;
                    }

                    var row = y * width * channels;
                    for (var x = (int)x0; x < Math.Min(width, (int)Math.Ceiling(x1)); x++)
                    {
                        var wxy = (Math.Min(x + 1, x1) - Math.Max(x, x0)) * wy;
                        if (wxy <= 0)
                        {
                            continue;
                        }

                        var i = row + (x * channels);
                        for (var c = 0; c < channels; c++)
                        {
                            acc[c] += src[i + c] * wxy;
                        }

                        total += wxy;
                    }
                }

                var o = ((dy * dstWidth) + dx) * channels;
                for (var c = 0; c < channels; c++)
                {
                    dst[o + c] = (byte)Math.Clamp((int)((acc[c] / total) + 0.5), 0, 255);
                }
            }

            return acc;
        }, _ => { });
        return dst;
    }

    /// <summary>Bilinear resampling of an interleaved byte image (pixel centres aligned).</summary>
    /// <param name="src">The source bytes.</param>
    /// <param name="width">The source width.</param>
    /// <param name="height">The source height.</param>
    /// <param name="channels">Bytes per pixel.</param>
    /// <param name="dstWidth">The target width.</param>
    /// <param name="dstHeight">The target height.</param>
    /// <returns>The resampled bytes.</returns>
    public static byte[] ResizeBilinear(byte[] src, int width, int height, int channels, int dstWidth, int dstHeight)
    {
        var dst = new byte[(long)dstWidth * dstHeight * channels];
        var sx = (double)width / dstWidth;
        var sy = (double)height / dstHeight;
        Parallel.For(0, dstHeight, dy =>
        {
            var fy = Math.Clamp(((dy + 0.5) * sy) - 0.5, 0, height - 1);
            var y0 = (int)fy;
            var y1 = Math.Min(y0 + 1, height - 1);
            var ty = fy - y0;
            for (var dx = 0; dx < dstWidth; dx++)
            {
                var fx = Math.Clamp(((dx + 0.5) * sx) - 0.5, 0, width - 1);
                var x0 = (int)fx;
                var x1 = Math.Min(x0 + 1, width - 1);
                var tx = fx - x0;
                var o = ((dy * dstWidth) + dx) * channels;
                for (var c = 0; c < channels; c++)
                {
                    var a = src[(((y0 * width) + x0) * channels) + c];
                    var b = src[(((y0 * width) + x1) * channels) + c];
                    var d = src[(((y1 * width) + x0) * channels) + c];
                    var e = src[(((y1 * width) + x1) * channels) + c];
                    var top = a + ((b - a) * tx);
                    var bottom = d + ((e - d) * tx);
                    dst[o + c] = (byte)Math.Clamp((int)(top + ((bottom - top) * ty) + 0.5), 0, 255);
                }
            }
        });
        return dst;
    }

    /// <summary>Bilinear resampling of a single-channel float plane (pixel centres aligned).</summary>
    /// <param name="src">The source plane.</param>
    /// <param name="width">The source width.</param>
    /// <param name="height">The source height.</param>
    /// <param name="dstWidth">The target width.</param>
    /// <param name="dstHeight">The target height.</param>
    /// <returns>The resampled plane.</returns>
    public static float[] ResizeBilinear(float[] src, int width, int height, int dstWidth, int dstHeight)
    {
        if (dstWidth == width && dstHeight == height)
        {
            return (float[])src.Clone();
        }

        var dst = new float[(long)dstWidth * dstHeight];
        var sx = (double)width / dstWidth;
        var sy = (double)height / dstHeight;
        Parallel.For(0, dstHeight, dy =>
        {
            var fy = Math.Clamp(((dy + 0.5) * sy) - 0.5, 0, height - 1);
            var y0 = (int)fy;
            var y1 = Math.Min(y0 + 1, height - 1);
            var ty = (float)(fy - y0);
            var row = dy * dstWidth;
            for (var dx = 0; dx < dstWidth; dx++)
            {
                var fx = Math.Clamp(((dx + 0.5) * sx) - 0.5, 0, width - 1);
                var x0 = (int)fx;
                var x1 = Math.Min(x0 + 1, width - 1);
                var tx = (float)(fx - x0);
                var top = src[(y0 * width) + x0] + ((src[(y0 * width) + x1] - src[(y0 * width) + x0]) * tx);
                var bottom = src[(y1 * width) + x0] + ((src[(y1 * width) + x1] - src[(y1 * width) + x0]) * tx);
                dst[row + dx] = top + ((bottom - top) * ty);
            }
        });
        return dst;
    }

    /// <summary>Converts a [0, 1] float plane into Gray8 alpha bytes.</summary>
    /// <param name="plane">The plane.</param>
    /// <returns>The bytes.</returns>
    public static byte[] ToBytes(float[] plane)
    {
        var bytes = new byte[plane.LongLength];
        for (long i = 0; i < plane.LongLength; i++)
        {
            var v = plane[i];
            bytes[i] = v >= 1 ? (byte)255 : v > 0 ? (byte)((v * 255) + 0.5f) : (byte)0;
        }

        return bytes;
    }
}
