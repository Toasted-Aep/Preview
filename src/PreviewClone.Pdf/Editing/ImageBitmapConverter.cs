using System.Buffers.Binary;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Editing;

/// <summary>
/// Converts <see cref="ImageFrameBuffer"/>s into the sample layouts <c>FPDFBitmap_CreateEx</c> accepts: 8-bit gray, 24-bit
/// BGR (opaque images) or 32-bit straight-alpha BGRA (images with transparency, which PDFium turns into an /SMask). PDFium
/// has no 16-bit layout, so 16-bit frames are rounded to 8 bits here (the export says so).
/// </summary>
internal static class ImageBitmapConverter
{
    /// <summary>Converts a frame. Pure managed code: safe to call on any thread.</summary>
    /// <param name="frame">The frame.</param>
    /// <returns>The PDFium-ready samples.</returns>
    public static PdfiumBitmapData Convert(ImageFrameBuffer frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Format == PixelFormatKind.Gray16)
        {
            frame = SixteenBitPixels.ToEightBit(frame);
        }

        if (frame.Format == PixelFormatKind.Gray8)
        {
            var grayStride = Align4(frame.Width);
            var gray = new byte[(long)grayStride * frame.Height];
            for (var y = 0; y < frame.Height; y++)
            {
                frame.GetRowReadOnly(y)[..frame.Width].CopyTo(gray.AsSpan(y * grayStride, frame.Width));
            }

            return new PdfiumBitmapData(frame.Width, frame.Height, PdfiumConstants.BitmapGray, grayStride, gray);
        }

        // First pass: straight-alpha BGRA rows.
        var bgra = new byte[(long)frame.Width * 4 * frame.Height];
        var opaque = true;
        for (var y = 0; y < frame.Height; y++)
        {
            var target = bgra.AsSpan(y * frame.Width * 4, frame.Width * 4);
            ConvertRow(frame, frame.GetRowReadOnly(y), target);
            for (var x = 3; x < target.Length && opaque; x += 4)
            {
                opaque = target[x] == 255;
            }
        }

        if (!opaque)
        {
            return new PdfiumBitmapData(frame.Width, frame.Height, PdfiumConstants.BitmapBgra, frame.Width * 4, bgra);
        }

        var stride = Align4(frame.Width * 3);
        var bgr = new byte[(long)stride * frame.Height];
        for (var y = 0; y < frame.Height; y++)
        {
            var source = bgra.AsSpan(y * frame.Width * 4, frame.Width * 4);
            var target = bgr.AsSpan(y * stride, frame.Width * 3);
            for (int x = 0, s = 0, t = 0; x < frame.Width; x++, s += 4, t += 3)
            {
                target[t] = source[s];
                target[t + 1] = source[s + 1];
                target[t + 2] = source[s + 2];
            }
        }

        return new PdfiumBitmapData(frame.Width, frame.Height, PdfiumConstants.BitmapBgr, stride, bgr);
    }

    private static int Align4(int value) => (value + 3) & ~3;

    private static void ConvertRow(ImageFrameBuffer frame, ReadOnlySpan<byte> row, Span<byte> target)
    {
        switch (frame.Format)
        {
            case PixelFormatKind.Bgra8Straight:
                row[..target.Length].CopyTo(target);
                break;
            case PixelFormatKind.Rgba16Straight:
                SixteenBitPixels.NarrowStraightRow(row, target);
                break;
            case PixelFormatKind.Bgra8Premultiplied:
                for (var i = 0; i < target.Length; i += 4)
                {
                    var a = row[i + 3];
                    target[i + 3] = a;
                    if (a is 0 or 255)
                    {
                        target[i] = a == 0 ? (byte)0 : row[i];
                        target[i + 1] = a == 0 ? (byte)0 : row[i + 1];
                        target[i + 2] = a == 0 ? (byte)0 : row[i + 2];
                        continue;
                    }

                    target[i] = (byte)Math.Min(255, ((row[i] * 255) + (a / 2)) / a);
                    target[i + 1] = (byte)Math.Min(255, ((row[i + 1] * 255) + (a / 2)) / a);
                    target[i + 2] = (byte)Math.Min(255, ((row[i + 2] * 255) + (a / 2)) / a);
                }

                break;
            case PixelFormatKind.Rgba16Float:
            case PixelFormatKind.Rgba32Float:
                var half = frame.Format == PixelFormatKind.Rgba16Float;
                var componentBytes = half ? 2 : 4;
                for (int x = 0, t = 0; t < target.Length; x++, t += 4)
                {
                    var p = row.Slice(x * componentBytes * 4, componentBytes * 4);
                    var r = Read(p, 0, half);
                    var g = Read(p, 1, half);
                    var b = Read(p, 2, half);
                    var a = Math.Clamp(Read(p, 3, half), 0, 1);
                    if (a <= 0)
                    {
                        target.Slice(t, 4).Clear();
                        continue;
                    }

                    // Premultiplied linear scRGB -> straight sRGB (values outside 0..1 are clipped: SDR output).
                    target[t] = ToSrgb8(b / a);
                    target[t + 1] = ToSrgb8(g / a);
                    target[t + 2] = ToSrgb8(r / a);
                    target[t + 3] = (byte)Math.Round(a * 255);
                }

                break;
            default:
                throw new NotSupportedException($"The pixel format {frame.Format} cannot be converted to a PDF image.");
        }
    }

    private static float Read(ReadOnlySpan<byte> pixel, int component, bool half)
    {
        var value = half
            ? (float)BinaryPrimitives.ReadHalfLittleEndian(pixel.Slice(component * 2, 2))
            : BinaryPrimitives.ReadSingleLittleEndian(pixel.Slice(component * 4, 4));
        return float.IsFinite(value) ? value : 0;
    }

    private static byte ToSrgb8(float linear)
    {
        var c = Math.Clamp(linear, 0, 1);
        var encoded = c <= 0.0031308f ? 12.92f * c : (1.055f * MathF.Pow(c, 1 / 2.4f)) - 0.055f;
        return (byte)Math.Round(encoded * 255);
    }
}
