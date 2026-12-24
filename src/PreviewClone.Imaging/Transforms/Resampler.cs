using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Transforms;

/// <summary>
/// Separable two-pass resampler for every <see cref="PixelFormatKind"/>. Filtering happens on premultiplied values in
/// the buffer's own encoding (gamma space for 8-bit and 16-bit integers, linear scRGB for float) in single precision; float results are
/// never clipped except alpha, which is kept in [0, 1]. Kernels follow ImageMagick's definitions: Point, Triangle,
/// Catmull-Rom (Bicubic, B = 0, C = 0.5) and Lanczos-3, with the support widened when downsampling.
/// </summary>
/// <remarks>
/// The vertical pass reads horizontally filtered rows from a ring buffer whose size is the vertical kernel footprint,
/// so the extra memory is <c>footprint × targetWidth</c> pixels instead of a full intermediate image.
/// </remarks>
internal static class Resampler
{
    /// <summary>Resamples <paramref name="source"/> to <paramref name="width"/> × <paramref name="height"/>.</summary>
    /// <param name="source">The source.</param>
    /// <param name="width">The target width.</param>
    /// <param name="height">The target height.</param>
    /// <param name="filter">The filter.</param>
    /// <returns>The new buffer (same format, resolution and frame delay).</returns>
    public static ImageFrameBuffer Resize(ImageFrameBuffer source, int width, int height, ResampleFilter filter)
    {
        var result = ImageFrameBuffer.Create(width, height, source.Format, source.DpiX, source.DpiY);
        result.FrameDelay = source.FrameDelay;
        if (filter == ResampleFilter.NearestNeighbor)
        {
            ResizeNearest(source, result);
            return result;
        }

        var horizontal = ComputeContributions(source.Width, width, filter);
        var vertical = ComputeContributions(source.Height, height, filter);
        var ringSize = 1;
        foreach (var c in vertical)
        {
            ringSize = Math.Max(ringSize, c.Weights.Length);
        }

        var ring = ArrayPool<Vector4>.Shared.Rent(ringSize * width);
        var ringRows = new int[ringSize];
        Array.Fill(ringRows, -1);
        var sourceRow = ArrayPool<Vector4>.Shared.Rent(source.Width);
        var outRow = ArrayPool<Vector4>.Shared.Rent(width);
        try
        {
            var ringSpan = ring.AsSpan(0, ringSize * width);
            for (var y = 0; y < height; y++)
            {
                var contribution = vertical[y];
                var accumulator = outRow.AsSpan(0, width);
                accumulator.Clear();
                for (var k = 0; k < contribution.Weights.Length; k++)
                {
                    var sy = contribution.Start + k;
                    var slot = sy % ringSize;
                    var filtered = ringSpan.Slice(slot * width, width);
                    if (ringRows[slot] != sy)
                    {
                        LoadRow(source, sy, sourceRow.AsSpan(0, source.Width));
                        FilterRow(sourceRow.AsSpan(0, source.Width), filtered, horizontal);
                        ringRows[slot] = sy;
                    }

                    var w = contribution.Weights[k];
                    for (var x = 0; x < width; x++)
                    {
                        accumulator[x] += filtered[x] * w;
                    }
                }

                StoreRow(accumulator, result, y);
            }
        }
        finally
        {
            ArrayPool<Vector4>.Shared.Return(ring);
            ArrayPool<Vector4>.Shared.Return(sourceRow);
            ArrayPool<Vector4>.Shared.Return(outRow);
        }

        return result;
    }

    private static void ResizeNearest(ImageFrameBuffer source, ImageFrameBuffer result)
    {
        var bpp = source.BytesPerPixel;
        var map = new int[result.Width];
        for (var x = 0; x < map.Length; x++)
        {
            map[x] = Math.Min(source.Width - 1, (int)(((x + 0.5) * source.Width) / result.Width)) * bpp;
        }

        for (var y = 0; y < result.Height; y++)
        {
            var sy = Math.Min(source.Height - 1, (int)(((y + 0.5) * source.Height) / result.Height));
            var src = source.GetRowReadOnly(sy);
            var dst = result.GetRow(y);
            for (var x = 0; x < map.Length; x++)
            {
                src.Slice(map[x], bpp).CopyTo(dst.Slice(x * bpp, bpp));
            }
        }
    }

    /// <summary>Loads a source row as premultiplied vectors in the buffer's own encoding.</summary>
    private static void LoadRow(ImageFrameBuffer source, int y, Span<Vector4> row)
    {
        var bytes = source.GetRowReadOnly(y);
        switch (source.Format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
                for (int i = 0, p = 0; i < row.Length; i++, p += 4)
                {
                    row[i] = new Vector4(bytes[p + 2], bytes[p + 1], bytes[p], bytes[p + 3]);
                }

                break;

            case PixelFormatKind.Bgra8Straight:
                for (int i = 0, p = 0; i < row.Length; i++, p += 4)
                {
                    var a = bytes[p + 3] / 255f;
                    row[i] = new Vector4(bytes[p + 2] * a, bytes[p + 1] * a, bytes[p] * a, bytes[p + 3]);
                }

                break;

            case PixelFormatKind.Rgba16Float:
                {
                    var halves = MemoryMarshal.Cast<byte, Half>(bytes);
                    for (int i = 0, p = 0; i < row.Length; i++, p += 4)
                    {
                        row[i] = new Vector4((float)halves[p], (float)halves[p + 1], (float)halves[p + 2], (float)halves[p + 3]);
                    }

                    break;
                }

            case PixelFormatKind.Rgba32Float:
                MemoryMarshal.Cast<byte, Vector4>(bytes)[..row.Length].CopyTo(row);
                break;

            case PixelFormatKind.Gray8:
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = new Vector4(bytes[i], 0, 0, 255);
                }

                break;

            case PixelFormatKind.Rgba16Straight:
                {
                    var values = MemoryMarshal.Cast<byte, ushort>(bytes);
                    for (int i = 0, p = 0; i < row.Length; i++, p += 4)
                    {
                        var a = values[p + 3] / 65535f;
                        row[i] = new Vector4(values[p] * a, values[p + 1] * a, values[p + 2] * a, values[p + 3]);
                    }

                    break;
                }

            case PixelFormatKind.Gray16:
                {
                    var values = MemoryMarshal.Cast<byte, ushort>(bytes);
                    for (var i = 0; i < row.Length; i++)
                    {
                        row[i] = new Vector4(values[i], 0, 0, 65535);
                    }

                    break;
                }
        }
    }

    private static void StoreRow(ReadOnlySpan<Vector4> row, ImageFrameBuffer result, int y)
    {
        var bytes = result.GetRow(y);
        switch (result.Format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
                for (int i = 0, p = 0; i < row.Length; i++, p += 4)
                {
                    var v = row[i];
                    var a = ClampByte(v.W);
                    bytes[p] = Math.Min(ClampByte(v.Z), a);
                    bytes[p + 1] = Math.Min(ClampByte(v.Y), a);
                    bytes[p + 2] = Math.Min(ClampByte(v.X), a);
                    bytes[p + 3] = a;
                }

                break;

            case PixelFormatKind.Bgra8Straight:
                for (int i = 0, p = 0; i < row.Length; i++, p += 4)
                {
                    var v = row[i];
                    var a = ClampByte(v.W);
                    if (a == 0)
                    {
                        bytes[p] = bytes[p + 1] = bytes[p + 2] = bytes[p + 3] = 0;
                        continue;
                    }

                    var inv = 255f / MathF.Max(v.W, 1e-6f);
                    bytes[p] = ClampByte(v.Z * inv);
                    bytes[p + 1] = ClampByte(v.Y * inv);
                    bytes[p + 2] = ClampByte(v.X * inv);
                    bytes[p + 3] = a;
                }

                break;

            case PixelFormatKind.Rgba16Float:
                {
                    var halves = MemoryMarshal.Cast<byte, Half>(bytes);
                    for (int i = 0, p = 0; i < row.Length; i++, p += 4)
                    {
                        var v = row[i];
                        halves[p] = (Half)v.X;
                        halves[p + 1] = (Half)v.Y;
                        halves[p + 2] = (Half)v.Z;
                        halves[p + 3] = (Half)Math.Clamp(v.W, 0f, 1f);
                    }

                    break;
                }

            case PixelFormatKind.Rgba32Float:
                {
                    var floats = MemoryMarshal.Cast<byte, Vector4>(bytes);
                    for (var i = 0; i < row.Length; i++)
                    {
                        var v = row[i];
                        floats[i] = v with { W = Math.Clamp(v.W, 0f, 1f) };
                    }

                    break;
                }

            case PixelFormatKind.Gray8:
                for (var i = 0; i < row.Length; i++)
                {
                    bytes[i] = ClampByte(row[i].X);
                }

                break;

            case PixelFormatKind.Rgba16Straight:
                {
                    var values = MemoryMarshal.Cast<byte, ushort>(bytes);
                    for (int i = 0, p = 0; i < row.Length; i++, p += 4)
                    {
                        var v = row[i];
                        var a = ClampUInt16(v.W);
                        if (a == 0)
                        {
                            values[p] = values[p + 1] = values[p + 2] = values[p + 3] = 0;
                            continue;
                        }

                        var inv = 65535f / v.W;
                        values[p] = ClampUInt16(v.X * inv);
                        values[p + 1] = ClampUInt16(v.Y * inv);
                        values[p + 2] = ClampUInt16(v.Z * inv);
                        values[p + 3] = a;
                    }

                    break;
                }

            case PixelFormatKind.Gray16:
                {
                    var values = MemoryMarshal.Cast<byte, ushort>(bytes);
                    for (var i = 0; i < row.Length; i++)
                    {
                        values[i] = ClampUInt16(row[i].X);
                    }

                    break;
                }
        }
    }

    private static void FilterRow(ReadOnlySpan<Vector4> source, Span<Vector4> destination, Contribution[] contributions)
    {
        for (var x = 0; x < destination.Length; x++)
        {
            var c = contributions[x];
            var sum = Vector4.Zero;
            var taps = source.Slice(c.Start, c.Weights.Length);
            for (var k = 0; k < taps.Length; k++)
            {
                sum += taps[k] * c.Weights[k];
            }

            destination[x] = sum;
        }
    }

    private static ushort ClampUInt16(float v) => v <= 0f ? (ushort)0 : v >= 65535f ? ushort.MaxValue : (ushort)(v + 0.5f);

    private static byte ClampByte(float v) => v <= 0f ? (byte)0 : v >= 255f ? (byte)255 : (byte)(v + 0.5f);

    private static Contribution[] ComputeContributions(int sourceSize, int targetSize, ResampleFilter filter)
    {
        var (support, kernel) = GetKernel(filter);
        var scale = (double)sourceSize / targetSize;
        var filterScale = Math.Max(1.0, scale);
        var radius = support * filterScale;
        var contributions = new Contribution[targetSize];
        for (var i = 0; i < targetSize; i++)
        {
            var center = ((i + 0.5) * scale) - 0.5;
            var start = Math.Max(0, (int)Math.Floor(center - radius + 1e-9));
            var end = Math.Min(sourceSize - 1, (int)Math.Ceiling(center + radius - 1e-9));
            if (end < start)
            {
                end = start = Math.Clamp((int)Math.Round(center), 0, sourceSize - 1);
            }

            var weights = new float[end - start + 1];
            double total = 0;
            for (var j = start; j <= end; j++)
            {
                var w = kernel((j - center) / filterScale);
                weights[j - start] = (float)w;
                total += w;
            }

            if (Math.Abs(total) < 1e-12)
            {
                // Degenerate footprint: fall back to the nearest source sample.
                Array.Clear(weights);
                weights[Math.Clamp((int)Math.Round(center) - start, 0, weights.Length - 1)] = 1f;
            }
            else
            {
                for (var k = 0; k < weights.Length; k++)
                {
                    weights[k] = (float)(weights[k] / total);
                }
            }

            contributions[i] = new Contribution(start, weights);
        }

        return contributions;
    }

    private static (double Support, Func<double, double> Kernel) GetKernel(ResampleFilter filter)
        => filter switch
        {
            ResampleFilter.Bilinear => (1.0, Triangle),
            ResampleFilter.Bicubic => (2.0, CatmullRom),
            ResampleFilter.Lanczos => (3.0, Lanczos3),
            _ => (0.5, Box),
        };

    private static double Box(double x) => x is >= -0.5 and < 0.5 ? 1.0 : 0.0;

    private static double Triangle(double x)
    {
        x = Math.Abs(x);
        return x < 1.0 ? 1.0 - x : 0.0;
    }

    private static double CatmullRom(double x)
    {
        // Keys cubic with a = -0.5 (Mitchell-Netravali B = 0, C = 0.5).
        x = Math.Abs(x);
        if (x < 1.0)
        {
            return (1.5 * x * x * x) - (2.5 * x * x) + 1.0;
        }

        return x < 2.0 ? (-0.5 * x * x * x) + (2.5 * x * x) - (4.0 * x) + 2.0 : 0.0;
    }

    private static double Lanczos3(double x)
    {
        x = Math.Abs(x);
        if (x < 1e-12)
        {
            return 1.0;
        }

        if (x >= 3.0)
        {
            return 0.0;
        }

        var px = Math.PI * x;
        return 3.0 * Math.Sin(px) * Math.Sin(px / 3.0) / (px * px);
    }

    private readonly record struct Contribution(int Start, float[] Weights);
}
