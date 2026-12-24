using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;

namespace PreviewClone.Vault.Capture;

/// <summary>
/// A single-channel float image (0 = black, 1 = white) used by the capture pipeline. Continuous coordinates: pixel
/// <c>(x, y)</c> covers <c>[x, x + 1) × [y, y + 1)</c>, so its centre is at <c>(x + 0.5, y + 0.5)</c>.
/// </summary>
internal sealed class GrayImage
{
    /// <summary>Initializes a black image.</summary>
    /// <param name="width">The width (&gt; 0).</param>
    /// <param name="height">The height (&gt; 0).</param>
    public GrayImage(int width, int height)
        : this(width, height, new float[checked(width * height)])
    {
    }

    /// <summary>Initializes an image over existing data.</summary>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="data">Row-major data of <c>width × height</c> values.</param>
    public GrayImage(int width, int height, float[] data)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (data.Length != width * height)
        {
            throw new ArgumentException("The data size does not match the dimensions.", nameof(data));
        }

        Width = width;
        Height = height;
        Data = data;
    }

    /// <summary>Gets the width.</summary>
    public int Width { get; }

    /// <summary>Gets the height.</summary>
    public int Height { get; }

    /// <summary>Gets the row-major pixel data.</summary>
    public float[] Data { get; }

    /// <summary>Gets or sets a pixel.</summary>
    /// <param name="x">The column.</param>
    /// <param name="y">The row.</param>
    public float this[int x, int y]
    {
        get => Data[(y * Width) + x];
        set => Data[(y * Width) + x] = value;
    }

    /// <summary>
    /// Converts a frame to gray (Rec. 709 luma of the sRGB-encoded colour, transparent pixels composited over white), averaging
    /// <c>factor × factor</c> blocks when the frame has more than <paramref name="maxPixels"/> pixels.
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <param name="maxPixels">The pixel budget.</param>
    /// <param name="factor">The integer downscale factor applied (1 = full resolution).</param>
    /// <returns>The gray image.</returns>
    public static GrayImage FromFrame(ImageFrameBuffer frame, long maxPixels, out int factor)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var pixels = (long)frame.Width * frame.Height;
        factor = pixels <= maxPixels ? 1 : (int)Math.Ceiling(Math.Sqrt(pixels / (double)maxPixels));
        var f = factor;
        var full = new float[frame.Width];
        var w = Math.Max(1, frame.Width / f);
        var h = Math.Max(1, frame.Height / f);
        var result = new GrayImage(w, h);
        var acc = new double[w];
        for (var y = 0; y < h; y++)
        {
            Array.Clear(acc);
            for (var dy = 0; dy < f; dy++)
            {
                ConvertRow(frame, Math.Min(frame.Height - 1, (y * f) + dy), full);
                for (var x = 0; x < w; x++)
                {
                    for (var dx = 0; dx < f; dx++)
                    {
                        acc[x] += full[Math.Min(frame.Width - 1, (x * f) + dx)];
                    }
                }
            }

            var scale = 1.0 / (f * f);
            for (var x = 0; x < w; x++)
            {
                result.Data[(y * w) + x] = (float)(acc[x] * scale);
            }
        }

        return result;
    }

    /// <summary>Samples with bilinear interpolation at continuous coordinates (edge pixels are replicated).</summary>
    /// <param name="x">The x coordinate.</param>
    /// <param name="y">The y coordinate.</param>
    /// <returns>The value.</returns>
    public float Sample(double x, double y)
    {
        var fx = x - 0.5;
        var fy = y - 0.5;
        var x0 = (int)Math.Floor(fx);
        var y0 = (int)Math.Floor(fy);
        var tx = (float)(fx - x0);
        var ty = (float)(fy - y0);
        var xa = Math.Clamp(x0, 0, Width - 1);
        var xb = Math.Clamp(x0 + 1, 0, Width - 1);
        var ya = Math.Clamp(y0, 0, Height - 1);
        var yb = Math.Clamp(y0 + 1, 0, Height - 1);
        var top = Data[(ya * Width) + xa] + ((Data[(ya * Width) + xb] - Data[(ya * Width) + xa]) * tx);
        var bottom = Data[(yb * Width) + xa] + ((Data[(yb * Width) + xb] - Data[(yb * Width) + xa]) * tx);
        return top + ((bottom - top) * ty);
    }

    /// <summary>Returns a copy reduced by averaging <paramref name="factor"/> × <paramref name="factor"/> blocks.</summary>
    /// <param name="factor">The integer factor (≥ 1).</param>
    /// <returns>The reduced image.</returns>
    public GrayImage Downscale(int factor)
    {
        if (factor <= 1)
        {
            return new GrayImage(Width, Height, (float[])Data.Clone());
        }

        var w = Math.Max(1, Width / factor);
        var h = Math.Max(1, Height / factor);
        var result = new GrayImage(w, h);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                double sum = 0;
                for (var dy = 0; dy < factor; dy++)
                {
                    var row = Math.Min(Height - 1, (y * factor) + dy) * Width;
                    for (var dx = 0; dx < factor; dx++)
                    {
                        sum += Data[row + Math.Min(Width - 1, (x * factor) + dx)];
                    }
                }

                result.Data[(y * w) + x] = (float)(sum / (factor * factor));
            }
        }

        return result;
    }

    /// <summary>Returns a Gaussian-blurred copy (separable kernel, radius 3σ, edges replicated).</summary>
    /// <param name="sigma">The standard deviation in pixels (≤ 0 returns a copy).</param>
    /// <returns>The blurred image.</returns>
    public GrayImage GaussianBlur(double sigma)
    {
        var copy = new GrayImage(Width, Height, (float[])Data.Clone());
        if (!(sigma > 0))
        {
            return copy;
        }

        var radius = Math.Max(1, (int)Math.Ceiling(3 * sigma));
        var kernel = new float[(2 * radius) + 1];
        double total = 0;
        for (var i = -radius; i <= radius; i++)
        {
            total += kernel[i + radius] = (float)Math.Exp(-(i * i) / (2 * sigma * sigma));
        }

        for (var i = 0; i < kernel.Length; i++)
        {
            kernel[i] = (float)(kernel[i] / total);
        }

        var temp = new float[Data.Length];
        for (var y = 0; y < Height; y++)
        {
            var row = y * Width;
            for (var x = 0; x < Width; x++)
            {
                float sum = 0;
                for (var k = -radius; k <= radius; k++)
                {
                    sum += copy.Data[row + Math.Clamp(x + k, 0, Width - 1)] * kernel[k + radius];
                }

                temp[row + x] = sum;
            }
        }

        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                float sum = 0;
                for (var k = -radius; k <= radius; k++)
                {
                    sum += temp[(Math.Clamp(y + k, 0, Height - 1) * Width) + x] * kernel[k + radius];
                }

                copy.Data[(y * Width) + x] = sum;
            }
        }

        return copy;
    }

    /// <summary>Returns Otsu's threshold of the values (256 bins over [0, 1]) and the separation of the class means.</summary>
    /// <param name="separation">The difference between the bright and dark class means.</param>
    /// <returns>The threshold.</returns>
    public double OtsuThreshold(out double separation)
    {
        var histogram = new long[256];
        foreach (var v in Data)
        {
            histogram[Math.Clamp((int)(v * 255 + 0.5f), 0, 255)]++;
        }

        double total = Data.Length, sumAll = 0;
        for (var i = 0; i < 256; i++)
        {
            sumAll += i * (double)histogram[i];
        }

        double weightB = 0, sumB = 0, best = -1;
        var threshold = 128;
        separation = 0;
        for (var t = 0; t < 256; t++)
        {
            weightB += histogram[t];
            if (weightB == 0)
            {
                continue;
            }

            var weightF = total - weightB;
            if (weightF == 0)
            {
                break;
            }

            sumB += t * (double)histogram[t];
            var meanB = sumB / weightB;
            var meanF = (sumAll - sumB) / weightF;
            var between = weightB * weightF * (meanB - meanF) * (meanB - meanF);
            if (between > best)
            {
                best = between;
                threshold = t;
                separation = (meanF - meanB) / 255.0;
            }
        }

        return (threshold + 0.5) / 255.0;
    }

    private static void ConvertRow(ImageFrameBuffer frame, int y, float[] output)
    {
        var row = frame.GetRowReadOnly(y);
        switch (frame.Format)
        {
            case PixelFormatKind.Gray8:
                for (var x = 0; x < frame.Width; x++)
                {
                    output[x] = row[x] / 255f;
                }

                break;
            case PixelFormatKind.Bgra8Premultiplied:
                for (var x = 0; x < frame.Width; x++)
                {
                    var o = x * 4;
                    var white = 255 - row[o + 3];
                    output[x] = Luma(row[o + 2] + white, row[o + 1] + white, row[o] + white) / 255f;
                }

                break;
            case PixelFormatKind.Bgra8Straight:
                for (var x = 0; x < frame.Width; x++)
                {
                    var o = x * 4;
                    var a = row[o + 3] / 255f;
                    var white = 255 * (1 - a);
                    output[x] = Luma((row[o + 2] * a) + white, (row[o + 1] * a) + white, (row[o] * a) + white) / 255f;
                }

                break;
            case PixelFormatKind.Gray16:
                var gray = MemoryMarshal.Cast<byte, ushort>(row[..(frame.Width * 2)]);
                for (var x = 0; x < frame.Width; x++)
                {
                    output[x] = gray[x] / 65535f;
                }

                break;
            case PixelFormatKind.Rgba16Straight:
                var values = MemoryMarshal.Cast<byte, ushort>(row[..(frame.Width * 8)]);
                for (var x = 0; x < frame.Width; x++)
                {
                    var a = values[(x * 4) + 3] / 65535f;
                    output[x] = (Luma(values[x * 4], values[(x * 4) + 1], values[(x * 4) + 2]) / 65535f * a) + (1 - a);
                }

                break;
            case PixelFormatKind.Rgba16Float:
                var halves = MemoryMarshal.Cast<byte, Half>(row[..(frame.Width * 8)]);
                for (var x = 0; x < frame.Width; x++)
                {
                    output[x] = LinearToGray((float)halves[x * 4], (float)halves[(x * 4) + 1], (float)halves[(x * 4) + 2], (float)halves[(x * 4) + 3]);
                }

                break;
            case PixelFormatKind.Rgba32Float:
                var floats = MemoryMarshal.Cast<byte, float>(row[..(frame.Width * 16)]);
                for (var x = 0; x < frame.Width; x++)
                {
                    output[x] = LinearToGray(floats[x * 4], floats[(x * 4) + 1], floats[(x * 4) + 2], floats[(x * 4) + 3]);
                }

                break;
            default:
                throw new NotSupportedException($"Pixel format {frame.Format} is not supported.");
        }
    }

    private static float Luma(float r, float g, float b) => (0.2126f * r) + (0.7152f * g) + (0.0722f * b);

    private static float LinearToGray(float r, float g, float b, float a)
    {
        // Premultiplied linear scRGB over white, then sRGB-encoded so thresholds match the 8-bit path.
        var white = 1 - Math.Clamp(float.IsFinite(a) ? a : 1, 0, 1);
        var y = Math.Clamp(Luma(Finite(r) + white, Finite(g) + white, Finite(b) + white), 0, 1);
        return y <= 0.0031308f ? 12.92f * y : (1.055f * MathF.Pow(y, 1 / 2.4f)) - 0.055f;
    }

    private static float Finite(float v) => float.IsFinite(v) ? v : 0;
}
