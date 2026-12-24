using System.Buffers.Binary;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Color;

/// <summary>
/// Markup colours on HDR / float images. Markup is authored in sRGB (<see cref="ColorRgba"/>, the Markup toolbar and the
/// PDF annotation exchange); float frames (<see cref="PixelFormatKind.Rgba16Float"/> / <see cref="PixelFormatKind.Rgba32Float"/>)
/// hold premultiplied linear scRGB in which 1.0 is SDR (diffuse) white. To look the same on an HDR image as on an SDR image
/// a markup colour must therefore be decoded with the exact sRGB transfer function and placed at its SDR-white level, never
/// written as its raw sRGB code value. This class does that for single colours and for whole markup layers rasterized in
/// 8-bit sRGB (the anti-aliased coverage of the layer is kept as alpha).
/// </summary>
public static class LinearMarkupBlend
{
    /// <summary>
    /// Returns the linear scRGB value of an sRGB markup colour, SDR-white referenced (sRGB white maps to 1.0), with straight
    /// alpha in [0, 1].
    /// </summary>
    /// <param name="color">The sRGB-encoded colour.</param>
    /// <returns>The linear red, green, blue and alpha.</returns>
    public static (float R, float G, float B, float A) ToScRgb(ColorRgba color)
        => (ColorSpaces.SrgbByteToLinear(color.R), ColorSpaces.SrgbByteToLinear(color.G), ColorSpaces.SrgbByteToLinear(color.B), color.A / 255f);

    /// <summary>Returns whether every pixel of an 8-bit layer is fully transparent.</summary>
    /// <param name="layer">The BGRA8 layer.</param>
    /// <returns><see langword="true"/> when no alpha byte is non-zero.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="layer"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="layer"/> is not a BGRA8 buffer.</exception>
    public static bool IsFullyTransparent(ImageFrameBuffer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (layer.Format is not (PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight))
        {
            throw new ArgumentException($"Markup layers must be BGRA8, not {layer.Format}.", nameof(layer));
        }

        for (var y = 0; y < layer.Height; y++)
        {
            var row = layer.GetRowReadOnly(y);
            for (var x = 3; x < layer.RowBytes; x += 4)
            {
                if (row[x] != 0)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Composites an 8-bit sRGB markup layer over a float frame in linear light. For every covered pixel the markup colour
    /// is un-premultiplied, converted to linear scRGB (<see cref="ToScRgb"/>) and blended source-over:
    /// <c>out = linear(markup)·a + base·(1 − a)</c>, <c>outA = a + baseA·(1 − a)</c> (the base is premultiplied scRGB).
    /// Uncovered pixels are copied bit for bit, so values above 1.0 (HDR highlights) survive.
    /// </summary>
    /// <param name="linearBase">The float frame (<see cref="PixelFormatKind.Rgba16Float"/> or <see cref="PixelFormatKind.Rgba32Float"/>).</param>
    /// <param name="markup">The markup layer (<see cref="PixelFormatKind.Bgra8Premultiplied"/> or <see cref="PixelFormatKind.Bgra8Straight"/>), same size.</param>
    /// <returns>A new frame in the base's format, with the base's resolution and frame delay; <paramref name="linearBase"/> is not modified.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The formats or sizes do not match the contract.</exception>
    public static ImageFrameBuffer CompositeOver(ImageFrameBuffer linearBase, ImageFrameBuffer markup)
    {
        ArgumentNullException.ThrowIfNull(linearBase);
        ArgumentNullException.ThrowIfNull(markup);
        if (!linearBase.Format.IsFloatingPoint())
        {
            throw new ArgumentException("The base frame must be a float (linear scRGB) frame.", nameof(linearBase));
        }

        if (markup.Format is not (PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight))
        {
            throw new ArgumentException($"Markup layers must be BGRA8, not {markup.Format}.", nameof(markup));
        }

        if (markup.Width != linearBase.Width || markup.Height != linearBase.Height)
        {
            throw new ArgumentException("The markup layer must be the size of the frame.", nameof(markup));
        }

        var output = linearBase.Clone();
        var premultiplied = markup.Format == PixelFormatKind.Bgra8Premultiplied;
        var half = linearBase.Format == PixelFormatKind.Rgba16Float;
        var channelBytes = half ? 2 : 4;
        var pixelBytes = channelBytes * 4;
        for (var y = 0; y < output.Height; y++)
        {
            var source = markup.GetRowReadOnly(y);
            var target = output.GetRow(y);
            for (var x = 0; x < output.Width; x++)
            {
                var m = source.Slice(x * 4, 4);
                var a8 = m[3];
                if (a8 == 0)
                {
                    continue;
                }

                var a = a8 / 255f;
                var px = target.Slice(x * pixelBytes, pixelBytes);

                // Markup bytes are B, G, R, A; float pixels are R, G, B, A.
                var r = Linearise(m[2], a8, premultiplied);
                var g = Linearise(m[1], a8, premultiplied);
                var b = Linearise(m[0], a8, premultiplied);
                var keep = 1f - a;
                Write(px, 0, half, (r * a) + (Read(px, 0, half) * keep));
                Write(px, channelBytes, half, (g * a) + (Read(px, channelBytes, half) * keep));
                Write(px, 2 * channelBytes, half, (b * a) + (Read(px, 2 * channelBytes, half) * keep));
                Write(px, 3 * channelBytes, half, a + (Read(px, 3 * channelBytes, half) * keep));
            }
        }

        return output;
    }

    /// <summary>Returns the linear value of one markup channel (straight alpha).</summary>
    private static float Linearise(byte value, byte alpha, bool premultiplied)
    {
        if (!premultiplied || alpha == 255)
        {
            return ColorSpaces.SrgbByteToLinear(value);
        }

        var straight = Math.Min(1.0, value / (double)alpha);
        return (float)ColorSpaces.SrgbToLinear(straight);
    }

    private static float Read(ReadOnlySpan<byte> pixel, int offset, bool half)
        => half ? (float)BinaryPrimitives.ReadHalfLittleEndian(pixel[offset..]) : BinaryPrimitives.ReadSingleLittleEndian(pixel[offset..]);

    private static void Write(Span<byte> pixel, int offset, bool half, float value)
    {
        if (half)
        {
            BinaryPrimitives.WriteHalfLittleEndian(pixel[offset..], (Half)value);
        }
        else
        {
            BinaryPrimitives.WriteSingleLittleEndian(pixel[offset..], value);
        }
    }
}
