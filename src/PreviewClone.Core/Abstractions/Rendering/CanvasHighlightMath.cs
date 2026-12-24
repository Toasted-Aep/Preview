using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Rendering;

/// <summary>
/// The CPU reference of <see cref="CanvasHighlightLayer"/> compositing (M2 dark-aware highlights): 16-sample union coverage of
/// convex quads and the display-referred screen blend. The D3D12 canvas renderer evaluates exactly the same sample pattern
/// and formula on the GPU; thumbnails and tests use these methods directly.
/// </summary>
/// <remarks>
/// <para><b>Coverage.</b> Each pixel <c>(x, y)</c> covers the box <c>[x, x+1) × [y, y+1)</c> and is sampled at the 16 points
/// <c>(x + ½ + ox, y + ½ + oy)</c> of <see cref="SampleOffsets"/> (the Direct3D 16× MSAA pattern moved by 1/32 pixel, so every
/// sample has a distinct x and y and no sample lies on an integer or half-integer pixel boundary). A sample is inside a quad
/// when it is on the inner side of all four edges (edges inclusive, either winding). The coverage of a layer is the number of
/// samples inside <em>any</em> of its quads divided by 16, so overlapping and abutting quads count once; an axis-aligned edge
/// is resolved to 1/16 pixel.</para>
/// <para><b>Blend.</b> With <c>k = colour·alpha·coverage</c> (sRGB-encoded colour in [0, 1]) and the un-premultiplied linear
/// page value <c>d</c>: <c>base = clamp(d, 0, 1)</c>, <c>e = sRGB(base)</c>, <c>e' = 1 − (1 − e)(1 − k)</c> and
/// <c>result = linear(e') + (d − base)</c>; the alpha channel is unchanged.</para>
/// </remarks>
public static class CanvasHighlightMath
{
    /// <summary>The number of coverage samples per pixel.</summary>
    public const int SampleCount = 16;

    /// <summary>A coverage mask with every sample set.</summary>
    public const ushort FullMask = 0xFFFF;

    // The Direct3D 16x standard sample pattern in 1/16 pixel units (all x distinct, all y distinct).
    private static readonly sbyte[] PatternX = [1, -1, -3, 4, -5, 2, 5, 3, -2, 0, -4, -6, -8, 7, 6, -7];
    private static readonly sbyte[] PatternY = [1, -3, 2, -1, -2, 5, 3, -5, 6, -7, -6, 4, 0, -4, 7, -8];

    private static readonly PointD[] Offsets = CreateOffsets();

    /// <summary>
    /// Gets the sample offsets from the pixel centre, in pixels: <c>((px + ½) / 16, (py + ½) / 16)</c> for the Direct3D 16×
    /// pattern <c>(px, py)</c>. Bit <c>i</c> of a coverage mask is sample <c>i</c>.
    /// </summary>
    public static IReadOnlyList<PointD> SampleOffsets => Offsets;

    /// <summary>Returns the samples of pixel (<paramref name="x"/>, <paramref name="y"/>) that lie inside a convex quad.</summary>
    /// <param name="quad">The convex quad in pixel coordinates (either winding).</param>
    /// <param name="x">The pixel column.</param>
    /// <param name="y">The pixel row.</param>
    /// <returns>The 16-bit sample mask (0 for a degenerate or non-finite quad).</returns>
    public static ushort CoverageMask(QuadD quad, int x, int y)
    {
        if (!quad.IsFinite)
        {
            return 0;
        }

        var p = quad.ToArray();
        var area2 = 0.0;
        for (var i = 0; i < 4; i++)
        {
            var a = p[i];
            var b = p[(i + 1) & 3];
            area2 += (a.X * b.Y) - (b.X * a.Y);
        }

        if (Math.Abs(area2) < 1e-12)
        {
            return 0;
        }

        var sign = area2 > 0 ? 1.0 : -1.0;
        var mask = 0;
        for (var s = 0; s < SampleCount; s++)
        {
            var sx = x + 0.5 + Offsets[s].X;
            var sy = y + 0.5 + Offsets[s].Y;
            var inside = true;
            for (var i = 0; i < 4 && inside; i++)
            {
                var a = p[i];
                var b = p[(i + 1) & 3];
                var edge = (((b.X - a.X) * (sy - a.Y)) - ((b.Y - a.Y) * (sx - a.X))) * sign;
                inside = edge >= 0;
            }

            if (inside)
            {
                mask |= 1 << s;
            }
        }

        return (ushort)mask;
    }

    /// <summary>Returns the union coverage mask of several convex quads at one pixel.</summary>
    /// <param name="quads">The quads in pixel coordinates.</param>
    /// <param name="x">The pixel column.</param>
    /// <param name="y">The pixel row.</param>
    /// <returns>The 16-bit sample mask.</returns>
    public static ushort UnionMask(IReadOnlyList<QuadD> quads, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(quads);
        var mask = 0;
        foreach (var quad in quads)
        {
            mask |= CoverageMask(quad, x, y);
            if (mask == FullMask)
            {
                break;
            }
        }

        return (ushort)mask;
    }

    /// <summary>Returns the union coverage (0..1, in steps of 1/16) of several convex quads at one pixel.</summary>
    /// <param name="quads">The quads in pixel coordinates.</param>
    /// <param name="x">The pixel column.</param>
    /// <param name="y">The pixel row.</param>
    /// <returns>The coverage.</returns>
    public static double Coverage(IReadOnlyList<QuadD> quads, int x, int y)
        => BitOperations.PopCount(UnionMask(quads, x, y)) / (double)SampleCount;

    /// <summary>The screen blend of two sRGB-encoded values: <c>1 − (1 − destination)(1 − source)</c>.</summary>
    /// <param name="destinationEncoded">The page value (clamped to [0, 1]).</param>
    /// <param name="sourceEncoded">The source value <c>colour·alpha·coverage</c> (clamped to [0, 1]).</param>
    /// <returns>The blended encoded value in [0, 1].</returns>
    public static double ScreenEncoded(double destinationEncoded, double sourceEncoded)
    {
        var d = Math.Clamp(destinationEncoded, 0, 1);
        var s = Math.Clamp(sourceEncoded, 0, 1);
        return 1 - ((1 - d) * (1 - s));
    }

    /// <summary>
    /// Screen-blends one linear (un-premultiplied, SDR-white-referred) channel in display-referred space: the value is clamped
    /// to [0, 1], sRGB-encoded, screened with <paramref name="sourceEncoded"/>, decoded, and any part outside [0, 1] is added
    /// back unchanged.
    /// </summary>
    /// <param name="destinationLinear">The linear page value.</param>
    /// <param name="sourceEncoded">The encoded source value <c>colour·alpha·coverage</c>.</param>
    /// <returns>The blended linear value.</returns>
    public static double BlendLinear(double destinationLinear, double sourceEncoded)
    {
        if (!double.IsFinite(destinationLinear))
        {
            return destinationLinear;
        }

        var baseValue = Math.Clamp(destinationLinear, 0, 1);
        var excess = destinationLinear - baseValue;
        return ColorSpaces.SrgbToLinear(ScreenEncoded(ColorSpaces.LinearToSrgb(baseValue), sourceEncoded)) + excess;
    }

    /// <summary>The multiply blend of two sRGB-encoded values with a source alpha: <c>destination·(1 − alpha + alpha·colour)</c>.</summary>
    /// <param name="destinationEncoded">The page value (clamped to [0, 1]).</param>
    /// <param name="colorEncoded">The highlight colour channel (clamped to [0, 1]).</param>
    /// <param name="alpha">The highlight's alpha times its coverage (clamped to [0, 1]).</param>
    /// <returns>The blended encoded value in [0, 1].</returns>
    public static double MultiplyEncoded(double destinationEncoded, double colorEncoded, double alpha)
    {
        var a = Math.Clamp(alpha, 0, 1);
        return Math.Clamp(destinationEncoded, 0, 1) * (1 - a + (a * Math.Clamp(colorEncoded, 0, 1)));
    }

    /// <summary>
    /// Composites a highlight layer into a CPU image with the screen blend: <see cref="PixelFormatKind.Rgba16Float"/> (linear
    /// scRGB, premultiplied, like the canvas) or <see cref="PixelFormatKind.Bgra8Premultiplied"/> (sRGB-encoded, premultiplied,
    /// like thumbnails). Fully transparent pixels are left untouched.
    /// </summary>
    /// <param name="target">The image, modified in place.</param>
    /// <param name="layer">The layer.</param>
    /// <param name="toPixels">Maps the layer's quads (view DIPs) to the image's pixel coordinates.</param>
    /// <exception cref="ArgumentException">The image format is not supported.</exception>
    public static void Apply(ImageFrameBuffer target, CanvasHighlightLayer layer, Matrix2D toPixels)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(layer);
        if (target.Format is not (PixelFormatKind.Rgba16Float or PixelFormatKind.Bgra8Premultiplied))
        {
            throw new ArgumentException($"Highlight compositing supports Rgba16Float and Bgra8Premultiplied images, not {target.Format}.", nameof(target));
        }

        var alpha = layer.EffectiveAlpha;
        var source = (R: layer.Color.R / 255.0 * alpha, G: layer.Color.G / 255.0 * alpha, B: layer.Color.B / 255.0 * alpha);
        if (target.Format == PixelFormatKind.Rgba16Float)
        {
            ForEachCovered(target, layer, toPixels, 8, (pixel, coverage) => BlendHalfPixel(MemoryMarshal.Cast<byte, Half>(pixel), source, coverage));
        }
        else
        {
            ForEachCovered(target, layer, toPixels, 4, (pixel, coverage) => BlendBgraPixel(pixel, source, coverage));
        }
    }

    /// <summary>
    /// Composites a highlight layer into a <see cref="PixelFormatKind.Bgra8Premultiplied"/> image with the multiply blend of a
    /// highlight on light paper (the blend PDF viewers use for <c>/Highlight</c> annotations): the colour tints the paper and
    /// black text stays black. Same coverage as <see cref="Apply"/>; the alpha channel is unchanged.
    /// </summary>
    /// <param name="target">The image, modified in place.</param>
    /// <param name="layer">The layer.</param>
    /// <param name="toPixels">Maps the layer's quads to the image's pixel coordinates.</param>
    /// <exception cref="ArgumentException">The image format is not supported.</exception>
    public static void ApplyMultiply(ImageFrameBuffer target, CanvasHighlightLayer layer, Matrix2D toPixels)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(layer);
        if (target.Format is not PixelFormatKind.Bgra8Premultiplied)
        {
            throw new ArgumentException($"Multiply highlight compositing supports Bgra8Premultiplied images, not {target.Format}.", nameof(target));
        }

        var alpha = layer.EffectiveAlpha;
        var (r, g, b) = (layer.Color.R / 255.0, layer.Color.G / 255.0, layer.Color.B / 255.0);
        ForEachCovered(target, layer, toPixels, 4, (pixel, coverage) =>
        {
            // Multiplying by a factor is the same on premultiplied and straight colour.
            pixel[0] = ToByte(MultiplyEncoded(pixel[0] / 255.0, b, alpha * coverage));
            pixel[1] = ToByte(MultiplyEncoded(pixel[1] / 255.0, g, alpha * coverage));
            pixel[2] = ToByte(MultiplyEncoded(pixel[2] / 255.0, r, alpha * coverage));
        });
    }

    private delegate void PixelBlend(Span<byte> pixel, double coverage);

    /// <summary>
    /// Calls <paramref name="blend"/> for every pixel the layer's quads touch, with the union coverage of
    /// <see cref="UnionMask"/>. Axis-aligned rectangles (every text highlight) take a separable path with the same result, so
    /// a page full of highlighted lines stays cheap to composite.
    /// </summary>
    private static void ForEachCovered(ImageFrameBuffer target, CanvasHighlightLayer layer, Matrix2D toPixels, int bytesPerPixel, PixelBlend blend)
    {
        if (!(layer.EffectiveAlpha > 0) || layer.Quads is not { Count: > 0 })
        {
            return;
        }

        var masks = new List<QuadMask>(layer.Quads.Count);
        var (top, bottom) = (int.MaxValue, 0);
        foreach (var quad in layer.Quads)
        {
            if (QuadMask.TryCreate(quad.Transform(toPixels), target.Width, target.Height, out var mask))
            {
                masks.Add(mask);
                top = Math.Min(top, mask.Y0);
                bottom = Math.Max(bottom, mask.Y1);
            }
        }

        if (masks.Count == 0)
        {
            return;
        }

        var rowMask = new ushort[target.Width];
        for (var y = top; y < bottom; y++)
        {
            var (left, right) = (int.MaxValue, 0);
            foreach (var mask in masks)
            {
                if (y >= mask.Y0 && y < mask.Y1)
                {
                    mask.AddRow(rowMask, y);
                    left = Math.Min(left, mask.X0);
                    right = Math.Max(right, mask.X1);
                }
            }

            if (right <= left)
            {
                continue;
            }

            var row = target.GetRow(y);
            for (var x = left; x < right; x++)
            {
                if (rowMask[x] != 0)
                {
                    blend(row.Slice(x * bytesPerPixel, bytesPerPixel), BitOperations.PopCount(rowMask[x]) / (double)SampleCount);
                }
            }

            rowMask.AsSpan(left, right - left).Clear();
        }
    }

    /// <summary>One quad clipped to the image, with precomputed column masks when it is an axis-aligned rectangle.</summary>
    private readonly struct QuadMask
    {
        private readonly QuadD _quad;
        private readonly RectD _rect;
        private readonly ushort[]? _columns;

        private QuadMask(QuadD quad, RectD rect, int x0, int y0, int x1, int y1, ushort[]? columns)
        {
            _quad = quad;
            _rect = rect;
            _columns = columns;
            (X0, Y0, X1, Y1) = (x0, y0, x1, y1);
        }

        public int X0 { get; }

        public int Y0 { get; }

        public int X1 { get; }

        public int Y1 { get; }

        public static bool TryCreate(QuadD quad, int width, int height, out QuadMask mask)
        {
            mask = default;
            if (!quad.IsFinite)
            {
                return false;
            }

            var bounds = quad.Bounds;
            var x0 = (int)Math.Clamp(Math.Floor(bounds.X) - 1, 0, width);
            var y0 = (int)Math.Clamp(Math.Floor(bounds.Y) - 1, 0, height);
            var x1 = (int)Math.Clamp(Math.Ceiling(bounds.Right) + 1, 0, width);
            var y1 = (int)Math.Clamp(Math.Ceiling(bounds.Bottom) + 1, 0, height);
            if (x1 <= x0 || y1 <= y0)
            {
                return false;
            }

            ushort[]? columns = null;
            if (IsAxisAligned(quad))
            {
                if (bounds.Width * bounds.Height < 0.5e-12)
                {
                    return false;
                }

                columns = new ushort[x1 - x0];
                for (var x = x0; x < x1; x++)
                {
                    var bits = 0;
                    for (var s = 0; s < SampleCount; s++)
                    {
                        var sx = x + 0.5 + Offsets[s].X;
                        bits |= sx >= bounds.X && sx <= bounds.Right ? 1 << s : 0;
                    }

                    columns[x - x0] = (ushort)bits;
                }
            }

            mask = new QuadMask(quad, bounds, x0, y0, x1, y1, columns);
            return true;
        }

        public void AddRow(Span<ushort> rowMask, int y)
        {
            if (_columns is null)
            {
                for (var x = X0; x < X1; x++)
                {
                    rowMask[x] |= CoverageMask(_quad, x, y);
                }

                return;
            }

            var bits = 0;
            for (var s = 0; s < SampleCount; s++)
            {
                var sy = y + 0.5 + Offsets[s].Y;
                bits |= sy >= _rect.Y && sy <= _rect.Bottom ? 1 << s : 0;
            }

            if (bits == 0)
            {
                return;
            }

            for (var x = X0; x < X1; x++)
            {
                rowMask[x] |= (ushort)(_columns[x - X0] & bits);
            }
        }

        private static bool IsAxisAligned(QuadD quad)
        {
            var p = quad.ToArray();
            return (p[0].Y == p[1].Y && p[1].X == p[2].X && p[2].Y == p[3].Y && p[3].X == p[0].X)
                || (p[0].X == p[1].X && p[1].Y == p[2].Y && p[2].X == p[3].X && p[3].Y == p[0].Y);
        }
    }

    private static void BlendHalfPixel(Span<Half> pixel, (double R, double G, double B) source, double coverage)
    {
        var a = (double)pixel[3];
        if (!(a > 0))
        {
            return;
        }

        pixel[0] = (Half)(BlendLinear((double)pixel[0] / a, source.R * coverage) * a);
        pixel[1] = (Half)(BlendLinear((double)pixel[1] / a, source.G * coverage) * a);
        pixel[2] = (Half)(BlendLinear((double)pixel[2] / a, source.B * coverage) * a);
    }

    private static void BlendBgraPixel(Span<byte> pixel, (double R, double G, double B) source, double coverage)
    {
        var a = pixel[3];
        if (a == 0)
        {
            return;
        }

        var scale = a / 255.0;
        pixel[0] = ToByte(ScreenEncoded(pixel[0] / 255.0 / scale, source.B * coverage) * scale);
        pixel[1] = ToByte(ScreenEncoded(pixel[1] / 255.0 / scale, source.G * coverage) * scale);
        pixel[2] = ToByte(ScreenEncoded(pixel[2] / 255.0 / scale, source.R * coverage) * scale);
    }

    private static byte ToByte(double value) => (byte)Math.Clamp(Math.Round(value * 255), 0, 255);

    private static PointD[] CreateOffsets()
    {
        var offsets = new PointD[SampleCount];
        for (var i = 0; i < SampleCount; i++)
        {
            offsets[i] = new PointD((PatternX[i] + 0.5) / 16.0, (PatternY[i] + 0.5) / 16.0);
        }

        return offsets;
    }
}
