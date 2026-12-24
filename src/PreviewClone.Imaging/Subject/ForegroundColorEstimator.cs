using System.Buffers;
using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Subject;

/// <summary>
/// Re-estimates the foreground colour of partially covered pixels after a subject mask is applied, so that soft edges
/// (hair, anti-aliased outlines, the guided-filter matte band) do not carry a fringe of the old background colour onto the
/// new one.
/// </summary>
/// <remarks>
/// Implements the two-level blur-fusion estimator of Forte &amp; Pitié, "Approximate Fast Foreground Colour Estimation"
/// (ICIP 2021): with <c>I = αF + (1 − α)B</c>, local foreground and background colours are estimated by alpha-weighted box
/// blurs (radius 45 px, then 3 px) and the foreground is corrected by the compositing residual. Only pixels whose mask
/// value is strictly between 0 and 255 and whose source pixel is opaque are rewritten; the work is done in independent
/// tiles around those pixels, so memory stays bounded for large photos.
/// </remarks>
public static class ForegroundColorEstimator
{
    /// <summary>The radius of the first (coarse) blur level, in pixels.</summary>
    public const int CoarseRadius = 45;

    /// <summary>The radius of the second (fine) blur level, in pixels.</summary>
    public const int FineRadius = 3;

    private const int TileSize = 256;
    private const int Margin = CoarseRadius + FineRadius;
    private const float Epsilon = 1e-5f;

    /// <summary>
    /// Rewrites the partially covered pixels of <paramref name="destination"/> as the estimated foreground colour times the
    /// mask (premultiplied; straight for 16-bit integer frames), using the unmasked colours of <paramref name="source"/>.
    /// </summary>
    /// <param name="source">The unmasked frame: <see cref="PixelFormatKind.Bgra8Premultiplied"/>,
    /// <see cref="PixelFormatKind.Rgba16Float"/> or <see cref="PixelFormatKind.Rgba32Float"/> (premultiplied), or
    /// <see cref="PixelFormatKind.Rgba16Straight"/>.</param>
    /// <param name="destination">The masked frame of the same size and format (written in place).</param>
    /// <param name="alpha">The mask at frame size (255 = subject).</param>
    /// <exception cref="ArgumentException">The frames differ in size or format, the format is unsupported, or the mask has
    /// the wrong length.</exception>
    public static void Apply(ImageFrameBuffer source, ImageFrameBuffer destination, ReadOnlySpan<byte> alpha)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (source.Width != destination.Width || source.Height != destination.Height || source.Format != destination.Format)
        {
            throw new ArgumentException("The source and destination frames must have the same size and format.", nameof(destination));
        }

        if (source.Format is not (PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Rgba16Straight or PixelFormatKind.Rgba16Float or PixelFormatKind.Rgba32Float))
        {
            throw new ArgumentException($"Unsupported pixel format {source.Format}.", nameof(source));
        }

        var width = source.Width;
        var height = source.Height;
        if (alpha.Length != width * height)
        {
            throw new ArgumentException("The mask must have one byte per pixel.", nameof(alpha));
        }

        var tilesX = (width + TileSize - 1) / TileSize;
        var tilesY = (height + TileSize - 1) / TileSize;
        var tiles = new List<(int X, int Y)>();
        for (var ty = 0; ty < tilesY; ty++)
        {
            for (var tx = 0; tx < tilesX; tx++)
            {
                if (HasPartialPixel(alpha, width, tx * TileSize, ty * TileSize, Math.Min(width, (tx + 1) * TileSize), Math.Min(height, (ty + 1) * TileSize)))
                {
                    tiles.Add((tx, ty));
                }
            }
        }

        if (tiles.Count == 0)
        {
            return;
        }

        var mask = alpha.ToArray();
        Parallel.ForEach(tiles, tile => ProcessTile(source, destination, mask, tile.X * TileSize, tile.Y * TileSize));
    }

    private static bool HasPartialPixel(ReadOnlySpan<byte> alpha, int width, int x0, int y0, int x1, int y1)
    {
        for (var y = y0; y < y1; y++)
        {
            var row = alpha.Slice((y * width) + x0, x1 - x0);
            foreach (var m in row)
            {
                if (m is > 0 and < 255)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void ProcessTile(ImageFrameBuffer source, ImageFrameBuffer destination, byte[] mask, int coreX, int coreY)
    {
        var width = source.Width;
        var height = source.Height;
        var coreRight = Math.Min(width, coreX + TileSize);
        var coreBottom = Math.Min(height, coreY + TileSize);
        var px0 = Math.Max(0, coreX - Margin);
        var py0 = Math.Max(0, coreY - Margin);
        var px1 = Math.Min(width, coreRight + Margin);
        var py1 = Math.Min(height, coreBottom + Margin);
        var pw = px1 - px0;
        var ph = py1 - py0;
        var n = pw * ph;
        var clampToOne = !source.Format.IsFloatingPoint();

        // Planes: alpha, 3 image channels, 3 coarse foregrounds, 3 coarse backgrounds, blurred alpha (x2), 3 scratch.
        var pool = ArrayPool<float>.Shared;
        var buffer = pool.Rent(n * 16);
        try
        {
            var planes = buffer.AsSpan(0, n * 16);
            var a = planes.Slice(0, n);
            Span<int> imageOffsets = [n, n * 2, n * 3];
            var blurA = planes.Slice(n * 10, n);
            var blurA2 = planes.Slice(n * 11, n);
            var product = planes.Slice(n * 12, n);
            var blurred = planes.Slice(n * 13, n);
            var scratch = planes.Slice(n * 14, n);
            var estimate = planes.Slice(n * 15, n);
            var coreOpaque = new bool[(coreRight - coreX) * (coreBottom - coreY)];

            for (var y = 0; y < ph; y++)
            {
                var row = source.GetRowReadOnly(py0 + y);
                for (var x = 0; x < pw; x++)
                {
                    var i = (y * pw) + x;
                    a[i] = mask[((py0 + y) * width) + px0 + x] / 255f;
                    ReadStraight(source.Format, row, px0 + x, out var c0, out var c1, out var c2, out var opaque);
                    planes[n + i] = c0;
                    planes[(2 * n) + i] = c1;
                    planes[(3 * n) + i] = c2;
                    var gx = px0 + x;
                    var gy = py0 + y;
                    if (gx >= coreX && gx < coreRight && gy >= coreY && gy < coreBottom)
                    {
                        coreOpaque[((gy - coreY) * (coreRight - coreX)) + (gx - coreX)] = opaque;
                    }
                }
            }

            // Level 1 (coarse): F = B = I.
            BoxBlur(a, blurA, scratch, pw, ph, CoarseRadius);
            for (var c = 0; c < 3; c++)
            {
                var image = planes.Slice(imageOffsets[c], n);
                var foreground = planes.Slice(n * (4 + c), n);
                var background = planes.Slice(n * (7 + c), n);
                Estimate(image, image, image, a, blurA, product, blurred, scratch, foreground, background, pw, ph, CoarseRadius, clampToOne);
            }

            // Level 2 (fine): refine with the coarse estimates; only the core is written back.
            BoxBlur(a, blurA2, scratch, pw, ph, FineRadius);
            for (var c = 0; c < 3; c++)
            {
                var image = planes.Slice(imageOffsets[c], n);
                var foreground = planes.Slice(n * (4 + c), n);
                var background = planes.Slice(n * (7 + c), n);
                Estimate(image, foreground, background, a, blurA2, product, blurred, scratch, estimate, null, pw, ph, FineRadius, clampToOne);
                for (var gy = coreY; gy < coreBottom; gy++)
                {
                    var row = destination.GetRow(gy);
                    for (var gx = coreX; gx < coreRight; gx++)
                    {
                        var m = mask[(gy * width) + gx];
                        if (m is 0 or 255 || !coreOpaque[((gy - coreY) * (coreRight - coreX)) + (gx - coreX)])
                        {
                            continue;
                        }

                        WriteChannel(destination.Format, row, gx, c, estimate[((gy - py0) * pw) + (gx - px0)], m);
                    }
                }
            }
        }
        finally
        {
            pool.Return(buffer);
        }
    }

    /// <summary>One blur-fusion level: <c>F' = F̂ + α(I − αF̂ − (1 − α)B̂)</c> with alpha-weighted blurred F̂ and B̂.</summary>
    private static void Estimate(
        ReadOnlySpan<float> image, ReadOnlySpan<float> foreground, ReadOnlySpan<float> background, ReadOnlySpan<float> a,
        ReadOnlySpan<float> blurA, Span<float> product, Span<float> blurred, Span<float> scratch, Span<float> output,
        Span<float> backgroundOut, int width, int height, int radius, bool clampToOne)
    {
        var n = width * height;
        for (var i = 0; i < n; i++)
        {
            product[i] = foreground[i] * a[i];
        }

        BoxBlur(product, blurred, scratch, width, height, radius);
        for (var i = 0; i < n; i++)
        {
            // output temporarily holds F̂.
            output[i] = blurred[i] / (blurA[i] + Epsilon);
            product[i] = background[i] * (1 - a[i]);
        }

        BoxBlur(product, blurred, scratch, width, height, radius);
        for (var i = 0; i < n; i++)
        {
            var b = blurred[i] / (1 - blurA[i] + Epsilon);
            var f = output[i];
            var alpha = a[i];
            var value = f + (alpha * (image[i] - (alpha * f) - ((1 - alpha) * b)));
            output[i] = clampToOne ? Math.Clamp(value, 0f, 1f) : Math.Max(value, 0f);
            if (!backgroundOut.IsEmpty)
            {
                backgroundOut[i] = b;
            }
        }
    }

    /// <summary>A box blur with a (2r+1)² window, normalised by the number of pixels inside the plane.</summary>
    private static void BoxBlur(ReadOnlySpan<float> source, Span<float> destination, Span<float> scratch, int width, int height, int radius)
    {
        for (var y = 0; y < height; y++)
        {
            var src = source.Slice(y * width, width);
            var dst = scratch.Slice(y * width, width);
            double sum = 0;
            int lo = 0, hi = -1;
            for (var x = 0; x < width; x++)
            {
                var right = Math.Min(width - 1, x + radius);
                while (hi < right)
                {
                    sum += src[++hi];
                }

                while (lo < x - radius)
                {
                    sum -= src[lo++];
                }

                dst[x] = (float)(sum / (hi - lo + 1));
            }
        }

        var columns = ArrayPool<double>.Shared.Rent(width);
        try
        {
            var acc = columns.AsSpan(0, width);
            acc.Clear();
            int top = 0, bottom = -1;
            for (var y = 0; y < height; y++)
            {
                var last = Math.Min(height - 1, y + radius);
                while (bottom < last)
                {
                    var row = scratch.Slice(++bottom * width, width);
                    for (var x = 0; x < width; x++)
                    {
                        acc[x] += row[x];
                    }
                }

                while (top < y - radius)
                {
                    var row = scratch.Slice(top++ * width, width);
                    for (var x = 0; x < width; x++)
                    {
                        acc[x] -= row[x];
                    }
                }

                var count = bottom - top + 1;
                var dst = destination.Slice(y * width, width);
                for (var x = 0; x < width; x++)
                {
                    dst[x] = (float)(acc[x] / count);
                }
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(columns);
        }
    }

    private static void ReadStraight(PixelFormatKind format, ReadOnlySpan<byte> row, int x, out float c0, out float c1, out float c2, out bool opaque)
    {
        switch (format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
            {
                var px = row.Slice(x * 4, 4);
                var alpha = px[3];
                opaque = alpha == 255;
                var scale = alpha == 0 ? 0f : 1f / alpha;
                c0 = px[0] * scale;
                c1 = px[1] * scale;
                c2 = px[2] * scale;
                return;
            }

            case PixelFormatKind.Rgba16Straight:
            {
                var px = MemoryMarshal.Cast<byte, ushort>(row.Slice(x * 8, 8));
                opaque = px[3] == ushort.MaxValue;
                c0 = px[0] / 65535f;
                c1 = px[1] / 65535f;
                c2 = px[2] / 65535f;
                return;
            }

            case PixelFormatKind.Rgba16Float:
            {
                var px = MemoryMarshal.Cast<byte, Half>(row.Slice(x * 8, 8));
                var alpha = (float)px[3];
                opaque = alpha >= 0.999f;
                var scale = alpha <= 0 ? 0f : 1f / alpha;
                c0 = (float)px[0] * scale;
                c1 = (float)px[1] * scale;
                c2 = (float)px[2] * scale;
                return;
            }

            default:
            {
                var px = MemoryMarshal.Cast<byte, float>(row.Slice(x * 16, 16));
                var alpha = px[3];
                opaque = alpha >= 0.999f;
                var scale = alpha <= 0 ? 0f : 1f / alpha;
                c0 = px[0] * scale;
                c1 = px[1] * scale;
                c2 = px[2] * scale;
                return;
            }
        }
    }

    private static void WriteChannel(PixelFormatKind format, Span<byte> row, int x, int channel, float value, byte mask)
    {
        var coverage = mask / 255f;
        switch (format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
                row[(x * 4) + channel] = (byte)Math.Clamp((int)MathF.Round(value * mask), 0, mask);
                break;
            case PixelFormatKind.Rgba16Straight:
                MemoryMarshal.Cast<byte, ushort>(row.Slice(x * 8, 8))[channel] = (ushort)((Math.Clamp(value, 0f, 1f) * 65535f) + 0.5f);
                break;
            case PixelFormatKind.Rgba16Float:
                MemoryMarshal.Cast<byte, Half>(row.Slice(x * 8, 8))[channel] = (Half)(value * coverage);
                break;
            default:
                MemoryMarshal.Cast<byte, float>(row.Slice(x * 16, 16))[channel] = value * coverage;
                break;
        }
    }
}
