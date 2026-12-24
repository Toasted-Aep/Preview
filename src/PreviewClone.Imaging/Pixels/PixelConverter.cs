using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Pixels;

/// <summary>
/// Converts pixel rows between <see cref="PixelFormatKind"/>s. The common intermediate is linear-light, premultiplied
/// RGBA in a <see cref="Vector4"/> (X = R, Y = G, Z = B, W = A), which is lossless for every supported format:
/// 8-bit and 16-bit integer values are gamma (sRGB) encoded, float formats are linear scRGB and premultiplied (see
/// <see cref="PixelFormatKind"/>). Integer pairs that involve 16 bits stay in the encoded domain
/// (<see cref="SixteenBitConverter"/>).
/// </summary>
internal static class PixelConverter
{
    private const float Inv255 = 1f / 255f;
    private const float Inv65535 = 1f / 65535f;

    /// <summary>Rec. 709 luminance weights (linear light).</summary>
    private static readonly Vector3 LumaWeights = new(0.2126f, 0.7152f, 0.0722f);

    /// <summary>Returns a new buffer holding <paramref name="source"/> converted to <paramref name="target"/>.</summary>
    /// <param name="source">The source buffer.</param>
    /// <param name="target">The target format.</param>
    /// <returns>A tightly packed buffer with the same size, resolution and frame delay.</returns>
    public static ImageFrameBuffer Convert(ImageFrameBuffer source, PixelFormatKind target)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Format == target)
        {
            return source.Clone();
        }

        var result = ImageFrameBuffer.Create(source.Width, source.Height, target, source.DpiX, source.DpiY);
        result.FrameDelay = source.FrameDelay;
        var from = source.Format;

        if (SixteenBitConverter.CanConvert(from, target))
        {
            SixteenBitConverter.Convert(source, result);
            return result;
        }

        if (from == PixelFormatKind.Bgra8Premultiplied && target == PixelFormatKind.Bgra8Straight)
        {
            for (var y = 0; y < source.Height; y++)
            {
                var dst = result.GetRow(y);
                source.GetRowReadOnly(y).CopyTo(dst);
                UnpremultiplyBgra8(dst);
            }

            return result;
        }

        if (from == PixelFormatKind.Bgra8Straight && target == PixelFormatKind.Bgra8Premultiplied)
        {
            for (var y = 0; y < source.Height; y++)
            {
                var dst = result.GetRow(y);
                source.GetRowReadOnly(y).CopyTo(dst);
                PremultiplyBgra8(dst);
            }

            return result;
        }

        if (from == PixelFormatKind.Rgba16Float && target == PixelFormatKind.Rgba32Float)
        {
            for (var y = 0; y < source.Height; y++)
            {
                var src = MemoryMarshal.Cast<byte, Half>(source.GetRowReadOnly(y));
                var dst = MemoryMarshal.Cast<byte, float>(result.GetRow(y));
                for (var i = 0; i < src.Length; i++)
                {
                    dst[i] = (float)src[i];
                }
            }

            return result;
        }

        if (from == PixelFormatKind.Rgba32Float && target == PixelFormatKind.Rgba16Float)
        {
            for (var y = 0; y < source.Height; y++)
            {
                var src = MemoryMarshal.Cast<byte, float>(source.GetRowReadOnly(y));
                var dst = MemoryMarshal.Cast<byte, Half>(result.GetRow(y));
                for (var i = 0; i < src.Length; i++)
                {
                    dst[i] = (Half)src[i];
                }
            }

            return result;
        }

        var rowBuffer = ArrayPool<Vector4>.Shared.Rent(source.Width);
        try
        {
            var row = rowBuffer.AsSpan(0, source.Width);
            for (var y = 0; y < source.Height; y++)
            {
                DecodeRow(from, source.GetRowReadOnly(y), row);
                EncodeRow(target, row, result.GetRow(y));
            }
        }
        finally
        {
            ArrayPool<Vector4>.Shared.Return(rowBuffer);
        }

        return result;
    }

    /// <summary>Decodes one row into linear-light premultiplied RGBA.</summary>
    /// <param name="format">The row's pixel format.</param>
    /// <param name="row">The row bytes (<c>Width × BytesPerPixel</c>).</param>
    /// <param name="destination">Receives one vector per pixel.</param>
    public static void DecodeRow(PixelFormatKind format, ReadOnlySpan<byte> row, Span<Vector4> destination)
    {
        switch (format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
                for (int i = 0, p = 0; i < destination.Length; i++, p += 4)
                {
                    var a8 = row[p + 3];
                    if (a8 == 0)
                    {
                        destination[i] = Vector4.Zero;
                        continue;
                    }

                    var a = a8 * Inv255;
                    if (a8 == 255)
                    {
                        destination[i] = new Vector4(ColorTransfer.SrgbToLinear(row[p + 2]), ColorTransfer.SrgbToLinear(row[p + 1]), ColorTransfer.SrgbToLinear(row[p]), 1f);
                        continue;
                    }

                    float invA = 1f / a8;
                    destination[i] = new Vector4(
                        ColorTransfer.SrgbToLinear(MathF.Min(1f, row[p + 2] * invA)) * a,
                        ColorTransfer.SrgbToLinear(MathF.Min(1f, row[p + 1] * invA)) * a,
                        ColorTransfer.SrgbToLinear(MathF.Min(1f, row[p] * invA)) * a,
                        a);
                }

                break;

            case PixelFormatKind.Bgra8Straight:
                for (int i = 0, p = 0; i < destination.Length; i++, p += 4)
                {
                    var a = row[p + 3] * Inv255;
                    destination[i] = new Vector4(
                        ColorTransfer.SrgbToLinear(row[p + 2]) * a,
                        ColorTransfer.SrgbToLinear(row[p + 1]) * a,
                        ColorTransfer.SrgbToLinear(row[p]) * a,
                        a);
                }

                break;

            case PixelFormatKind.Rgba16Float:
                {
                    var halves = MemoryMarshal.Cast<byte, Half>(row);
                    for (int i = 0, p = 0; i < destination.Length; i++, p += 4)
                    {
                        destination[i] = new Vector4((float)halves[p], (float)halves[p + 1], (float)halves[p + 2], (float)halves[p + 3]);
                    }

                    break;
                }

            case PixelFormatKind.Rgba32Float:
                MemoryMarshal.Cast<byte, Vector4>(row)[..destination.Length].CopyTo(destination);
                break;

            case PixelFormatKind.Gray8:
                for (var i = 0; i < destination.Length; i++)
                {
                    var g = ColorTransfer.SrgbToLinear(row[i]);
                    destination[i] = new Vector4(g, g, g, 1f);
                }

                break;

            case PixelFormatKind.Rgba16Straight:
                {
                    var values = MemoryMarshal.Cast<byte, ushort>(row);
                    for (int i = 0, p = 0; i < destination.Length; i++, p += 4)
                    {
                        var a = values[p + 3] * Inv65535;
                        destination[i] = new Vector4(
                            SixteenBitPixels.ToLinear(values[p]) * a,
                            SixteenBitPixels.ToLinear(values[p + 1]) * a,
                            SixteenBitPixels.ToLinear(values[p + 2]) * a,
                            a);
                    }

                    break;
                }

            case PixelFormatKind.Gray16:
                {
                    var values = MemoryMarshal.Cast<byte, ushort>(row);
                    for (var i = 0; i < destination.Length; i++)
                    {
                        var g = SixteenBitPixels.ToLinear(values[i]);
                        destination[i] = new Vector4(g, g, g, 1f);
                    }

                    break;
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown pixel format.");
        }
    }

    /// <summary>Encodes linear-light premultiplied RGBA into one row of <paramref name="format"/>.</summary>
    /// <param name="format">The target pixel format.</param>
    /// <param name="source">One vector per pixel.</param>
    /// <param name="row">Receives the row bytes (<c>Width × BytesPerPixel</c>).</param>
    public static void EncodeRow(PixelFormatKind format, ReadOnlySpan<Vector4> source, Span<byte> row)
    {
        switch (format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
                for (int i = 0, p = 0; i < source.Length; i++, p += 4)
                {
                    var v = source[i];
                    var a8 = ColorTransfer.ToByte(v.W);
                    if (a8 == 0)
                    {
                        row[p] = row[p + 1] = row[p + 2] = row[p + 3] = 0;
                        continue;
                    }

                    var invA = 1f / MathF.Min(1f, v.W);
                    row[p] = Premultiply(ColorTransfer.LinearToSrgb8(v.Z * invA), a8);
                    row[p + 1] = Premultiply(ColorTransfer.LinearToSrgb8(v.Y * invA), a8);
                    row[p + 2] = Premultiply(ColorTransfer.LinearToSrgb8(v.X * invA), a8);
                    row[p + 3] = a8;
                }

                break;

            case PixelFormatKind.Bgra8Straight:
                for (int i = 0, p = 0; i < source.Length; i++, p += 4)
                {
                    var v = source[i];
                    var a8 = ColorTransfer.ToByte(v.W);
                    if (a8 == 0)
                    {
                        row[p] = row[p + 1] = row[p + 2] = row[p + 3] = 0;
                        continue;
                    }

                    var invA = 1f / MathF.Min(1f, v.W);
                    row[p] = ColorTransfer.LinearToSrgb8(v.Z * invA);
                    row[p + 1] = ColorTransfer.LinearToSrgb8(v.Y * invA);
                    row[p + 2] = ColorTransfer.LinearToSrgb8(v.X * invA);
                    row[p + 3] = a8;
                }

                break;

            case PixelFormatKind.Rgba16Float:
                {
                    var halves = MemoryMarshal.Cast<byte, Half>(row);
                    for (int i = 0, p = 0; i < source.Length; i++, p += 4)
                    {
                        var v = source[i];
                        halves[p] = (Half)v.X;
                        halves[p + 1] = (Half)v.Y;
                        halves[p + 2] = (Half)v.Z;
                        halves[p + 3] = (Half)v.W;
                    }

                    break;
                }

            case PixelFormatKind.Rgba32Float:
                source.CopyTo(MemoryMarshal.Cast<byte, Vector4>(row));
                break;

            case PixelFormatKind.Gray8:
                for (var i = 0; i < source.Length; i++)
                {
                    var v = source[i];
                    row[i] = ColorTransfer.LinearToSrgb8(Vector3.Dot(new Vector3(v.X, v.Y, v.Z), LumaWeights));
                }

                break;

            case PixelFormatKind.Rgba16Straight:
                {
                    var values = MemoryMarshal.Cast<byte, ushort>(row);
                    for (int i = 0, p = 0; i < source.Length; i++, p += 4)
                    {
                        var v = source[i];
                        var alpha = MathF.Min(1f, v.W);
                        if (!(alpha > 0f))
                        {
                            values[p] = values[p + 1] = values[p + 2] = values[p + 3] = 0;
                            continue;
                        }

                        var invA = 1f / alpha;
                        values[p] = SixteenBitPixels.FromLinear(v.X * invA);
                        values[p + 1] = SixteenBitPixels.FromLinear(v.Y * invA);
                        values[p + 2] = SixteenBitPixels.FromLinear(v.Z * invA);
                        values[p + 3] = (ushort)((alpha * 65535f) + 0.5f);
                    }

                    break;
                }

            case PixelFormatKind.Gray16:
                {
                    var values = MemoryMarshal.Cast<byte, ushort>(row);
                    for (var i = 0; i < source.Length; i++)
                    {
                        var v = source[i];
                        values[i] = SixteenBitPixels.FromLinear(Vector3.Dot(new Vector3(v.X, v.Y, v.Z), LumaWeights));
                    }

                    break;
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown pixel format.");
        }
    }

    /// <summary>Premultiplies straight BGRA8 pixels in place (rounding to nearest).</summary>
    /// <param name="bgra">The pixels.</param>
    public static void PremultiplyBgra8(Span<byte> bgra)
    {
        for (var p = 0; p + 3 < bgra.Length; p += 4)
        {
            var a = bgra[p + 3];
            if (a == 255)
            {
                continue;
            }

            if (a == 0)
            {
                bgra[p] = bgra[p + 1] = bgra[p + 2] = 0;
                continue;
            }

            bgra[p] = Premultiply(bgra[p], a);
            bgra[p + 1] = Premultiply(bgra[p + 1], a);
            bgra[p + 2] = Premultiply(bgra[p + 2], a);
        }
    }

    /// <summary>Converts premultiplied BGRA8 pixels to straight alpha in place (rounding to nearest).</summary>
    /// <param name="bgra">The pixels.</param>
    public static void UnpremultiplyBgra8(Span<byte> bgra)
    {
        for (var p = 0; p + 3 < bgra.Length; p += 4)
        {
            var a = bgra[p + 3];
            if (a == 255)
            {
                continue;
            }

            if (a == 0)
            {
                bgra[p] = bgra[p + 1] = bgra[p + 2] = 0;
                continue;
            }

            var half = a / 2;
            bgra[p] = (byte)Math.Min(255, ((bgra[p] * 255) + half) / a);
            bgra[p + 1] = (byte)Math.Min(255, ((bgra[p + 1] * 255) + half) / a);
            bgra[p + 2] = (byte)Math.Min(255, ((bgra[p + 2] * 255) + half) / a);
        }
    }

    /// <summary>Premultiplies straight float RGBA values in place.</summary>
    /// <param name="rgba">The interleaved values.</param>
    public static void PremultiplyRgbaFloat(Span<float> rgba)
    {
        for (var p = 0; p + 3 < rgba.Length; p += 4)
        {
            var a = rgba[p + 3];
            if (a == 1f)
            {
                continue;
            }

            rgba[p] *= a;
            rgba[p + 1] *= a;
            rgba[p + 2] *= a;
        }
    }

    /// <summary>Premultiplies an 8-bit channel value by an 8-bit alpha with rounding.</summary>
    /// <param name="value">The straight value.</param>
    /// <param name="alpha">The alpha.</param>
    /// <returns>The premultiplied value.</returns>
    public static byte Premultiply(byte value, byte alpha) => (byte)(((value * alpha) + 127) / 255);
}
