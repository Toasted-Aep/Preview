using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Color;

/// <summary>
/// Converts <see cref="ImageFrameBuffer"/> rows to and from interleaved straight-alpha linear-light RGBA floats (the
/// working representation of the CPU reference pipelines).
/// </summary>
/// <remarks>
/// BGRA8 values are sRGB-encoded (premultiplied formats are un-premultiplied in the encoded domain, as D2D/PDFium store
/// them); Gray8 is an sRGB-encoded gray with opaque alpha; the 16-bit integer formats are encoded the same way with straight
/// alpha; float formats are premultiplied linear scRGB.
/// </remarks>
internal static class PixelRows
{
    /// <summary>Decodes row <paramref name="y"/> into <paramref name="rgba"/> (4 floats per pixel: R, G, B, A).</summary>
    public static void Read(ImageFrameBuffer buffer, int y, Span<float> rgba)
    {
        var row = buffer.GetRowReadOnly(y);
        var w = buffer.Width;
        switch (buffer.Format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
            case PixelFormatKind.Bgra8Straight:
                var premultiplied = buffer.Format == PixelFormatKind.Bgra8Premultiplied;
                for (var x = 0; x < w; x++)
                {
                    var i = x * 4;
                    var a = row[i + 3];
                    byte b = row[i], g = row[i + 1], r = row[i + 2];
                    var o = x * 4;
                    if (premultiplied && a is > 0 and < 255)
                    {
                        var k = 255.0 / a;
                        rgba[o] = (float)ColorSpaces.SrgbToLinear(Math.Min(1.0, r * k / 255.0));
                        rgba[o + 1] = (float)ColorSpaces.SrgbToLinear(Math.Min(1.0, g * k / 255.0));
                        rgba[o + 2] = (float)ColorSpaces.SrgbToLinear(Math.Min(1.0, b * k / 255.0));
                    }
                    else
                    {
                        rgba[o] = ColorSpaces.SrgbByteToLinear(r);
                        rgba[o + 1] = ColorSpaces.SrgbByteToLinear(g);
                        rgba[o + 2] = ColorSpaces.SrgbByteToLinear(b);
                    }

                    rgba[o + 3] = a / 255f;
                }

                break;
            case PixelFormatKind.Gray8:
                for (var x = 0; x < w; x++)
                {
                    var v = ColorSpaces.SrgbByteToLinear(row[x]);
                    var o = x * 4;
                    rgba[o] = v;
                    rgba[o + 1] = v;
                    rgba[o + 2] = v;
                    rgba[o + 3] = 1f;
                }

                break;
            case PixelFormatKind.Rgba16Straight:
                var rgba16 = MemoryMarshal.Cast<byte, ushort>(row);
                for (var i = 0; i < w * 4; i += 4)
                {
                    rgba[i] = SixteenBitPixels.ToLinear(rgba16[i]);
                    rgba[i + 1] = SixteenBitPixels.ToLinear(rgba16[i + 1]);
                    rgba[i + 2] = SixteenBitPixels.ToLinear(rgba16[i + 2]);
                    rgba[i + 3] = rgba16[i + 3] / 65535f;
                }

                break;
            case PixelFormatKind.Gray16:
                var gray16 = MemoryMarshal.Cast<byte, ushort>(row);
                for (var x = 0; x < w; x++)
                {
                    var o = x * 4;
                    rgba[o] = rgba[o + 1] = rgba[o + 2] = SixteenBitPixels.ToLinear(gray16[x]);
                    rgba[o + 3] = 1f;
                }

                break;
            case PixelFormatKind.Rgba16Float:
                var halves = MemoryMarshal.Cast<byte, Half>(row);
                for (var i = 0; i < w * 4; i += 4)
                {
                    Unpremultiply((float)halves[i], (float)halves[i + 1], (float)halves[i + 2], (float)halves[i + 3], rgba.Slice(i, 4));
                }

                break;
            case PixelFormatKind.Rgba32Float:
                var floats = MemoryMarshal.Cast<byte, float>(row);
                for (var i = 0; i < w * 4; i += 4)
                {
                    Unpremultiply(floats[i], floats[i + 1], floats[i + 2], floats[i + 3], rgba.Slice(i, 4));
                }

                break;
            default:
                throw new NotSupportedException($"Pixel format {buffer.Format} is not supported.");
        }
    }

    /// <summary>Encodes <paramref name="rgba"/> (straight linear RGBA) into row <paramref name="y"/>.</summary>
    public static void Write(ImageFrameBuffer buffer, int y, ReadOnlySpan<float> rgba)
    {
        var row = buffer.GetRow(y);
        var w = buffer.Width;
        switch (buffer.Format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
            case PixelFormatKind.Bgra8Straight:
                var premultiply = buffer.Format == PixelFormatKind.Bgra8Premultiplied;
                for (var x = 0; x < w; x++)
                {
                    var o = x * 4;
                    var a = ToByte(rgba[o + 3]);
                    var r = ColorSpaces.LinearToSrgbByte(rgba[o]);
                    var g = ColorSpaces.LinearToSrgbByte(rgba[o + 1]);
                    var b = ColorSpaces.LinearToSrgbByte(rgba[o + 2]);
                    if (premultiply && a < 255)
                    {
                        r = (byte)(((r * a) + 127) / 255);
                        g = (byte)(((g * a) + 127) / 255);
                        b = (byte)(((b * a) + 127) / 255);
                    }

                    row[o] = b;
                    row[o + 1] = g;
                    row[o + 2] = r;
                    row[o + 3] = a;
                }

                break;
            case PixelFormatKind.Gray8:
                for (var x = 0; x < w; x++)
                {
                    var o = x * 4;
                    row[x] = ColorSpaces.LinearToSrgbByte((0.2126 * rgba[o]) + (0.7152 * rgba[o + 1]) + (0.0722 * rgba[o + 2]));
                }

                break;
            case PixelFormatKind.Rgba16Straight:
                var rgba16 = MemoryMarshal.Cast<byte, ushort>(row);
                for (var i = 0; i < w * 4; i += 4)
                {
                    rgba16[i] = SixteenBitPixels.FromLinear(rgba[i]);
                    rgba16[i + 1] = SixteenBitPixels.FromLinear(rgba[i + 1]);
                    rgba16[i + 2] = SixteenBitPixels.FromLinear(rgba[i + 2]);
                    rgba16[i + 3] = ToUInt16(rgba[i + 3]);
                }

                break;
            case PixelFormatKind.Gray16:
                var gray16 = MemoryMarshal.Cast<byte, ushort>(row);
                for (var x = 0; x < w; x++)
                {
                    var o = x * 4;
                    gray16[x] = SixteenBitPixels.FromLinear((0.2126f * rgba[o]) + (0.7152f * rgba[o + 1]) + (0.0722f * rgba[o + 2]));
                }

                break;
            case PixelFormatKind.Rgba16Float:
                var halves = MemoryMarshal.Cast<byte, Half>(row);
                for (var i = 0; i < w * 4; i += 4)
                {
                    var a = rgba[i + 3];
                    halves[i] = (Half)(rgba[i] * a);
                    halves[i + 1] = (Half)(rgba[i + 1] * a);
                    halves[i + 2] = (Half)(rgba[i + 2] * a);
                    halves[i + 3] = (Half)a;
                }

                break;
            case PixelFormatKind.Rgba32Float:
                var floats = MemoryMarshal.Cast<byte, float>(row);
                for (var i = 0; i < w * 4; i += 4)
                {
                    var a = rgba[i + 3];
                    floats[i] = rgba[i] * a;
                    floats[i + 1] = rgba[i + 1] * a;
                    floats[i + 2] = rgba[i + 2] * a;
                    floats[i + 3] = a;
                }

                break;
            default:
                throw new NotSupportedException($"Pixel format {buffer.Format} is not supported.");
        }
    }

    private static void Unpremultiply(float r, float g, float b, float a, Span<float> dst)
    {
        if (a > 0 && a != 1f)
        {
            var k = 1f / a;
            r *= k;
            g *= k;
            b *= k;
        }

        dst[0] = r;
        dst[1] = g;
        dst[2] = b;
        dst[3] = a;
    }

    private static ushort ToUInt16(float unit)
        => float.IsNaN(unit) ? (ushort)0 : (ushort)Math.Clamp(MathF.Round(unit * 65535f, MidpointRounding.AwayFromZero), 0f, 65535f);

    private static byte ToByte(float unit)
        => float.IsNaN(unit) ? (byte)0 : (byte)Math.Clamp(MathF.Round(unit * 255f, MidpointRounding.AwayFromZero), 0f, 255f);
}
