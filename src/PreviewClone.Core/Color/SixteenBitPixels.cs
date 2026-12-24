using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Color;

/// <summary>
/// 16-bit integer pixels (<see cref="PixelFormatKind.Rgba16Straight"/> and <see cref="PixelFormatKind.Gray16"/>): what a
/// 16-bit PNG or TIFF holds. The values are encoded exactly like the 8-bit formats (sRGB transfer curve, 65535 = SDR white),
/// so they are neither linear nor HDR. This class converts them for consumers that need 8-bit or linear values and burns
/// markup into them without touching the pixels the markup does not cover.
/// </summary>
public static class SixteenBitPixels
{
    private const int SegmentBits = 8;
    private const int FractionBits = 23 - SegmentBits;
    private const int FirstExponent = -13;
    private const float FirstTabulated = 1f / (1 << -FirstExponent);

    /// <summary>Narrows a 16-bit value to 8 bits, rounding to nearest.</summary>
    /// <param name="value">The 16-bit value.</param>
    /// <returns>The 8-bit value.</returns>
    public static byte ToByte(ushort value) => (byte)(((value * 255u) + 32767u) / 65535u);

    /// <summary>Widens an 8-bit value so that 255 becomes 65535 and <see cref="ToByte"/> returns it unchanged.</summary>
    /// <param name="value">The 8-bit value.</param>
    /// <returns>The 16-bit value.</returns>
    public static ushort FromByte(byte value) => (ushort)(value * 257);

    /// <summary>Converts a 16-bit sRGB-encoded value to linear light.</summary>
    /// <param name="value">The encoded value.</param>
    /// <returns>The linear value in [0, 1].</returns>
    public static float ToLinear(ushort value) => Tables.Linear[value];

    /// <summary>
    /// Encodes a linear value with the sRGB transfer curve as 16 bits, clamped to [0, 1] (NaN becomes 0). The error is below
    /// 1/20 of a 16-bit step before rounding, so <see cref="ToLinear"/> round-trips every value.
    /// </summary>
    /// <param name="linear">The linear value.</param>
    /// <returns>The encoded value.</returns>
    public static ushort FromLinear(float linear)
    {
        if (!(linear > 0f))
        {
            return 0;
        }

        if (linear >= 1f)
        {
            return ushort.MaxValue;
        }

        if (linear < FirstTabulated)
        {
            return (ushort)((linear * (12.92f * 65535f)) + 0.5f);
        }

        // Interpolates between 256 points per power of two.
        var offset = BitConverter.SingleToInt32Bits(linear) - BitConverter.SingleToInt32Bits(FirstTabulated);
        var index = offset >> FractionBits;
        var fraction = (offset & ((1 << FractionBits) - 1)) * (1f / (1 << FractionBits));
        var table = Tables.Encoded;
        return (ushort)(table[index] + ((table[index + 1] - table[index]) * fraction) + 0.5f);
    }

    /// <summary>
    /// Returns an 8-bit rendition for consumers that only display or analyse pixels: <see cref="PixelFormatKind.Gray16"/>
    /// becomes <see cref="PixelFormatKind.Gray8"/>, <see cref="PixelFormatKind.Rgba16Straight"/> becomes
    /// <see cref="PixelFormatKind.Bgra8Premultiplied"/>. Frames in any other format are returned as they are. Never write the
    /// result into a file that can hold 16 bits.
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <returns>The 8-bit frame, or <paramref name="frame"/> itself.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="frame"/> is <see langword="null"/>.</exception>
    public static ImageFrameBuffer ToEightBit(ImageFrameBuffer frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!frame.Format.IsInteger16())
        {
            return frame;
        }

        var isGray = frame.Format == PixelFormatKind.Gray16;
        var result = ImageFrameBuffer.Create(frame.Width, frame.Height, isGray ? PixelFormatKind.Gray8 : PixelFormatKind.Bgra8Premultiplied, frame.DpiX, frame.DpiY);
        result.FrameDelay = frame.FrameDelay;
        ForEachRow(frame, y =>
        {
            if (isGray)
            {
                NarrowGrayRow(frame.GetRowReadOnly(y), result.GetRow(y));
            }
            else
            {
                NarrowRow(frame.GetRowReadOnly(y), result.GetRow(y));
            }
        });
        return result;
    }

    /// <summary>Converts a row of <see cref="PixelFormatKind.Rgba16Straight"/> pixels to <see cref="PixelFormatKind.Bgra8Premultiplied"/>.</summary>
    /// <param name="rgba16">The row bytes (8 per pixel).</param>
    /// <param name="bgra8">Receives 4 bytes per pixel.</param>
    public static void NarrowRow(ReadOnlySpan<byte> rgba16, Span<byte> bgra8)
    {
        var source = MemoryMarshal.Cast<byte, ushort>(rgba16);
        for (int i = 0, p = 0; p + 3 < bgra8.Length; i += 4, p += 4)
        {
            int a = ToByte(source[i + 3]);
            bgra8[p] = Premultiply(ToByte(source[i + 2]), a);
            bgra8[p + 1] = Premultiply(ToByte(source[i + 1]), a);
            bgra8[p + 2] = Premultiply(ToByte(source[i]), a);
            bgra8[p + 3] = (byte)a;
        }
    }

    /// <summary>Converts a row of <see cref="PixelFormatKind.Rgba16Straight"/> pixels to <see cref="PixelFormatKind.Bgra8Straight"/>.</summary>
    /// <param name="rgba16">The row bytes (8 per pixel).</param>
    /// <param name="bgra8">Receives 4 bytes per pixel.</param>
    public static void NarrowStraightRow(ReadOnlySpan<byte> rgba16, Span<byte> bgra8)
    {
        var source = MemoryMarshal.Cast<byte, ushort>(rgba16);
        for (var p = 0; p + 3 < bgra8.Length; p += 4)
        {
            bgra8[p] = ToByte(source[p + 2]);
            bgra8[p + 1] = ToByte(source[p + 1]);
            bgra8[p + 2] = ToByte(source[p]);
            bgra8[p + 3] = ToByte(source[p + 3]);
        }
    }

    /// <summary>Converts a row of <see cref="PixelFormatKind.Gray16"/> pixels to <see cref="PixelFormatKind.Gray8"/>.</summary>
    /// <param name="gray16">The row bytes (2 per pixel).</param>
    /// <param name="gray8">Receives 1 byte per pixel.</param>
    public static void NarrowGrayRow(ReadOnlySpan<byte> gray16, Span<byte> gray8)
    {
        var source = MemoryMarshal.Cast<byte, ushort>(gray16);
        for (var i = 0; i < gray8.Length; i++)
        {
            gray8[i] = ToByte(source[i]);
        }
    }

    /// <summary>
    /// Draws an 8-bit markup layer over a 16-bit frame. The layer is blended in the encoded (sRGB) domain, exactly as it is
    /// drawn on an 8-bit image, so the markup looks the same on both; pixels the layer does not cover keep their 16-bit value
    /// bit for bit.
    /// </summary>
    /// <param name="frame">The frame (<see cref="PixelFormatKind.Rgba16Straight"/> or <see cref="PixelFormatKind.Gray16"/>).</param>
    /// <param name="markup">The markup layer (<see cref="PixelFormatKind.Bgra8Premultiplied"/>), same size.</param>
    /// <returns>A new <see cref="PixelFormatKind.Rgba16Straight"/> frame.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The formats or sizes do not match the contract.</exception>
    public static ImageFrameBuffer CompositeOver(ImageFrameBuffer frame, ImageFrameBuffer markup)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(markup);
        if (!frame.Format.IsInteger16())
        {
            throw new ArgumentException("The frame must hold 16-bit integer pixels.", nameof(frame));
        }

        if (markup.Format != PixelFormatKind.Bgra8Premultiplied)
        {
            throw new ArgumentException($"Markup layers must be premultiplied BGRA8, not {markup.Format}.", nameof(markup));
        }

        if (markup.Width != frame.Width || markup.Height != frame.Height)
        {
            throw new ArgumentException("The markup layer must be the size of the frame.", nameof(markup));
        }

        var output = ToRgba(frame);
        ForEachRow(output, y => BlendRow(markup.GetRowReadOnly(y), MemoryMarshal.Cast<byte, ushort>(output.GetRow(y))));
        return output;
    }

    /// <summary>
    /// Returns a <see cref="PixelFormatKind.Rgba16Straight"/> copy of a 16-bit frame (gray becomes equal, opaque R, G and B).
    /// </summary>
    /// <param name="frame">The 16-bit frame.</param>
    /// <returns>The copy.</returns>
    /// <exception cref="ArgumentException"><paramref name="frame"/> does not hold 16-bit integers.</exception>
    public static ImageFrameBuffer ToRgba(ImageFrameBuffer frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Format == PixelFormatKind.Rgba16Straight)
        {
            return frame.Clone();
        }

        if (frame.Format != PixelFormatKind.Gray16)
        {
            throw new ArgumentException("The frame must hold 16-bit integer pixels.", nameof(frame));
        }

        var result = ImageFrameBuffer.Create(frame.Width, frame.Height, PixelFormatKind.Rgba16Straight, frame.DpiX, frame.DpiY);
        result.FrameDelay = frame.FrameDelay;
        ForEachRow(frame, y =>
        {
            var source = MemoryMarshal.Cast<byte, ushort>(frame.GetRowReadOnly(y));
            var target = MemoryMarshal.Cast<byte, ushort>(result.GetRow(y));
            for (int x = 0, p = 0; x < frame.Width; x++, p += 4)
            {
                target[p] = target[p + 1] = target[p + 2] = source[x];
                target[p + 3] = ushort.MaxValue;
            }
        });
        return result;
    }

    /// <summary>Returns whether any pixel of a 16-bit frame is not fully opaque.</summary>
    /// <param name="frame">The frame.</param>
    /// <returns>Whether the frame has meaningful alpha; <see langword="false"/> for formats without 16-bit integers.</returns>
    public static bool HasTransparency(ImageFrameBuffer frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Format != PixelFormatKind.Rgba16Straight)
        {
            return false;
        }

        for (var y = 0; y < frame.Height; y++)
        {
            var row = MemoryMarshal.Cast<byte, ushort>(frame.GetRowReadOnly(y));
            for (var p = 3; p < row.Length; p += 4)
            {
                if (row[p] != ushort.MaxValue)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void BlendRow(ReadOnlySpan<byte> markup, Span<ushort> target)
    {
        for (var p = 0; p < target.Length; p += 4)
        {
            var a8 = markup[p + 3];
            if (a8 == 0)
            {
                continue;
            }

            // Layer bytes are B, G, R, A (premultiplied); the frame is R, G, B, A (straight).
            if (a8 == 255)
            {
                target[p] = FromByte(markup[p + 2]);
                target[p + 1] = FromByte(markup[p + 1]);
                target[p + 2] = FromByte(markup[p]);
                target[p + 3] = ushort.MaxValue;
                continue;
            }

            var keep = (target[p + 3] / 65535.0) * ((255 - a8) / 255.0);
            var alpha = (a8 / 255.0) + keep;
            target[p] = Blend(markup[p + 2], target[p], keep, alpha);
            target[p + 1] = Blend(markup[p + 1], target[p + 1], keep, alpha);
            target[p + 2] = Blend(markup[p], target[p + 2], keep, alpha);
            target[p + 3] = Round(alpha * 65535.0);
        }

        static ushort Blend(byte layer, ushort below, double keep, double alpha) => Round(((layer * 257.0) + (below * keep)) / alpha);

        static ushort Round(double value) => (ushort)Math.Clamp(value + 0.5, 0.0, 65535.0);
    }

    private static byte Premultiply(byte value, int alpha) => (byte)(((value * alpha) + 127) / 255);

    private static void ForEachRow(ImageFrameBuffer frame, Action<int> action)
    {
        if ((long)frame.Width * frame.Height < 1 << 18)
        {
            for (var y = 0; y < frame.Height; y++)
            {
                action(y);
            }

            return;
        }

        Parallel.For(0, frame.Height, action);
    }

    /// <summary>The conversion tables, built the first time a 16-bit frame needs them.</summary>
    private static class Tables
    {
        internal static readonly float[] Linear = BuildLinear();
        internal static readonly float[] Encoded = BuildEncoded();

        private static float[] BuildLinear()
        {
            var table = new float[65536];
            for (var i = 0; i < table.Length; i++)
            {
                table[i] = (float)ColorSpaces.SrgbToLinear(i / 65535.0);
            }

            return table;
        }

        private static float[] BuildEncoded()
        {
            var table = new float[(-FirstExponent << SegmentBits) + 1];
            var first = BitConverter.SingleToInt32Bits(FirstTabulated);
            for (var i = 0; i < table.Length; i++)
            {
                table[i] = (float)(ColorSpaces.LinearToSrgb(BitConverter.Int32BitsToSingle(first + (i << FractionBits))) * 65535.0);
            }

            return table;
        }
    }
}
