using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Pixels;

namespace PreviewClone.Imaging.Subject;

/// <summary>
/// Applies subject masks (M3 Remove Background / Copy Subject) to frames and builds the clipboard payload of a cut-out
/// subject. Frames are expected EXIF-normalised (the decoder applies the orientation), so mask and frame share one pixel
/// grid.
/// </summary>
/// <remarks>
/// Output formats: 8-bit frames become <see cref="PixelFormatKind.Bgra8Premultiplied"/> (Gray8 and straight BGRA are
/// widened/premultiplied first); 16-bit frames become <see cref="PixelFormatKind.Rgba16Straight"/>, where the mask multiplies
/// the alpha channel and the colours keep their 16 bits; HDR frames keep their floating-point format (<see cref="PixelFormatKind.Rgba16Float"/> /
/// <see cref="PixelFormatKind.Rgba32Float"/>, linear premultiplied), so the mask multiplies every channel including alpha.
/// </remarks>
public static class SubjectCutout
{
    /// <summary>The size of a BITMAPINFOHEADER.</summary>
    public const int BitmapInfoHeaderSize = 40;

    /// <summary>The size of a BITMAPV5HEADER.</summary>
    public const int BitmapV5HeaderSize = 124;

    /// <summary>
    /// Returns a copy of <paramref name="frame"/> whose coverage is multiplied by <paramref name="mask"/> (255 keeps a pixel,
    /// 0 makes it fully transparent). A mask of another size is resampled bilinearly to the frame first. Partially covered
    /// opaque pixels get their foreground colour re-estimated (<see cref="ForegroundColorEstimator"/>) so soft edges do not
    /// carry the old background colour.
    /// </summary>
    /// <param name="frame">The frame (any supported format).</param>
    /// <param name="mask">The subject mask (Gray8, 255 = subject).</param>
    /// <returns>The masked frame (premultiplied BGRA8, straight 16-bit RGBA, or the frame's float format).</returns>
    public static ImageFrameBuffer ApplyMask(ImageFrameBuffer frame, AlphaMask mask)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(mask);
        var alpha = ResampleMask(mask, frame.Width, frame.Height);
        var basis = frame.Format switch
        {
            PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Rgba16Straight or PixelFormatKind.Rgba16Float or PixelFormatKind.Rgba32Float => frame,
            PixelFormatKind.Gray16 => SixteenBitPixels.ToRgba(frame),
            _ => PixelConverter.Convert(frame, PixelFormatKind.Bgra8Premultiplied),
        };
        var result = basis.Clone();

        for (var y = 0; y < result.Height; y++)
        {
            var row = result.GetRow(y);
            var weights = alpha.AsSpan(y * result.Width, result.Width);
            switch (result.Format)
            {
                case PixelFormatKind.Bgra8Premultiplied:
                    for (var x = 0; x < weights.Length; x++)
                    {
                        var m = weights[x];
                        if (m == 255)
                        {
                            continue;
                        }

                        var px = row.Slice(x * 4, 4);
                        for (var c = 0; c < 4; c++)
                        {
                            px[c] = (byte)(((px[c] * m) + 127) / 255);
                        }
                    }

                    break;

                case PixelFormatKind.Rgba16Straight:
                    var values = MemoryMarshal.Cast<byte, ushort>(row[..(result.Width * 8)]);
                    for (var x = 0; x < weights.Length; x++)
                    {
                        var m = weights[x];
                        if (m == 0)
                        {
                            values.Slice(x * 4, 4).Clear();
                        }
                        else if (m < 255)
                        {
                            values[(x * 4) + 3] = (ushort)(((values[(x * 4) + 3] * m) + 127) / 255);
                        }
                    }

                    break;

                case PixelFormatKind.Rgba16Float:
                    var halves = MemoryMarshal.Cast<byte, Half>(row[..(result.Width * 8)]);
                    for (var x = 0; x < weights.Length; x++)
                    {
                        if (weights[x] == 255)
                        {
                            continue;
                        }

                        var f = weights[x] / 255f;
                        for (var c = 0; c < 4; c++)
                        {
                            halves[(x * 4) + c] = (Half)((float)halves[(x * 4) + c] * f);
                        }
                    }

                    break;

                case PixelFormatKind.Rgba32Float:
                    var floats = MemoryMarshal.Cast<byte, float>(row[..(result.Width * 16)]);
                    for (var x = 0; x < weights.Length; x++)
                    {
                        if (weights[x] == 255)
                        {
                            continue;
                        }

                        var f = weights[x] / 255f;
                        for (var c = 0; c < 4; c++)
                        {
                            floats[(x * 4) + c] *= f;
                        }
                    }

                    break;
            }
        }

        // Soft edges keep a fringe of the old background unless their colour is re-estimated.
        ForegroundColorEstimator.Apply(basis, result, alpha);
        return result;
    }

    /// <summary>
    /// Builds the Copy Subject clipboard payload: the masked frame cropped to the subject's bounds, encoded as PNG with
    /// alpha, plus two DIBs for applications without PNG support.
    /// </summary>
    /// <param name="frame">The (EXIF-normalised) frame.</param>
    /// <param name="mask">The subject mask.</param>
    /// <param name="codecs">The codec registry (PNG encoder).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The payload.</returns>
    /// <exception cref="InvalidOperationException">The mask selects no pixel.</exception>
    public static async Task<SubjectClipboardData> CreateClipboardDataAsync(ImageFrameBuffer frame, AlphaMask mask, IImageCodecRegistry codecs, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(mask);
        ArgumentNullException.ThrowIfNull(codecs);
        var (cutout, bounds) = await Task.Run(() => CreateCutout(frame, mask), ct).ConfigureAwait(false);
        using var png = new MemoryStream();
        await codecs.EncodeAsync([cutout], png, new ImageEncodeOptions(WellKnownFormatIds.Png, IncludeAlpha: true, DpiX: frame.DpiX, DpiY: frame.DpiY), ct).ConfigureAwait(false);
        return new SubjectClipboardData(png.ToArray(), CreateOpaqueDib(cutout), CreateDibV5(cutout), bounds);
    }

    /// <summary>
    /// Copy Subject (M3): extracts the object under <paramref name="point"/> (or the whole foreground when no point is
    /// given) through the Vision Service and builds the clipboard payload.
    /// </summary>
    /// <param name="vision">The Vision Service.</param>
    /// <param name="frame">The (EXIF-normalised) frame.</param>
    /// <param name="point">The clicked point in frame pixels, or <see langword="null"/> for the full foreground.</param>
    /// <param name="codecs">The codec registry (PNG encoder).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The payload.</returns>
    /// <exception cref="InvalidOperationException">No subject was found.</exception>
    public static async Task<SubjectClipboardData> CopySubjectAsync(IVisionService vision, ImageFrameBuffer frame, PointD? point, IImageCodecRegistry codecs, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vision);
        ArgumentNullException.ThrowIfNull(frame);
        var mask = point is { IsFinite: true } p
            ? await vision.ExtractObjectAsync(frame, ObjectPrompt.FromPoint(p), ct).ConfigureAwait(false)
            : await vision.ExtractForegroundAsync(frame, ForegroundOptions.Default, ct).ConfigureAwait(false);
        return await CreateClipboardDataAsync(frame, mask, codecs, ct).ConfigureAwait(false);
    }

    /// <summary>Returns the masked frame cropped to the subject bounds (premultiplied BGRA8, sRGB) and those bounds.</summary>
    /// <param name="frame">The frame.</param>
    /// <param name="mask">The subject mask.</param>
    /// <returns>The cut-out and its rectangle in frame pixels.</returns>
    /// <exception cref="InvalidOperationException">The mask selects no pixel.</exception>
    public static (ImageFrameBuffer Cutout, PixelRect Bounds) CreateCutout(ImageFrameBuffer frame, AlphaMask mask)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(mask);
        var scaled = mask.Width == frame.Width && mask.Height == frame.Height ? mask : new AlphaMask(frame.Width, frame.Height, ResampleMask(mask, frame.Width, frame.Height), mask.Tier);
        var bounds = scaled.GetBounds(threshold: 1) ?? throw new InvalidOperationException("No subject was found in the image.");
        var masked = ApplyMask(frame, scaled);
        if (masked.Format != PixelFormatKind.Bgra8Premultiplied)
        {
            masked = PixelConverter.Convert(masked, PixelFormatKind.Bgra8Premultiplied);
        }

        var crop = ImageFrameBuffer.Create(bounds.Width, bounds.Height, PixelFormatKind.Bgra8Premultiplied, frame.DpiX, frame.DpiY);
        for (var y = 0; y < bounds.Height; y++)
        {
            masked.GetRowReadOnly(bounds.Y + y).Slice(bounds.X * 4, bounds.Width * 4).CopyTo(crop.GetRow(y));
        }

        return (crop, bounds);
    }

    /// <summary>
    /// Creates a <c>CF_DIB</c> payload (BITMAPINFOHEADER, 32 bpp BI_RGB, bottom-up) of a premultiplied BGRA8 frame composited
    /// over white, alpha byte 255: what applications that ignore alpha should paste.
    /// </summary>
    /// <param name="frame">A <see cref="PixelFormatKind.Bgra8Premultiplied"/> frame.</param>
    /// <returns>The packed DIB bytes.</returns>
    public static byte[] CreateOpaqueDib(ImageFrameBuffer frame)
    {
        RequirePremultiplied(frame);
        var data = new byte[BitmapInfoHeaderSize + (frame.Width * frame.Height * 4)];
        WriteInfoHeader(data, frame, BitmapInfoHeaderSize, compression: 0);
        var offset = BitmapInfoHeaderSize;
        for (var y = frame.Height - 1; y >= 0; y--)
        {
            var row = frame.GetRowReadOnly(y);
            for (var x = 0; x < frame.Width; x++, offset += 4)
            {
                var a = row[(x * 4) + 3];
                var white = 255 - a;
                data[offset] = (byte)Math.Min(255, row[x * 4] + white);
                data[offset + 1] = (byte)Math.Min(255, row[(x * 4) + 1] + white);
                data[offset + 2] = (byte)Math.Min(255, row[(x * 4) + 2] + white);
                data[offset + 3] = 255;
            }
        }

        return data;
    }

    /// <summary>
    /// Creates a <c>CF_DIBV5</c> payload (BITMAPV5HEADER, 32 bpp BI_BITFIELDS with an alpha mask, bottom-up, sRGB) holding
    /// straight (unpremultiplied) BGRA, for applications that read DIB alpha.
    /// </summary>
    /// <param name="frame">A <see cref="PixelFormatKind.Bgra8Premultiplied"/> frame.</param>
    /// <returns>The packed DIB bytes.</returns>
    public static byte[] CreateDibV5(ImageFrameBuffer frame)
    {
        RequirePremultiplied(frame);
        var data = new byte[BitmapV5HeaderSize + (frame.Width * frame.Height * 4)];
        WriteInfoHeader(data, frame, BitmapV5HeaderSize, compression: 3);
        var header = data.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], 0x00FF0000); // red mask
        BinaryPrimitives.WriteUInt32LittleEndian(header[44..], 0x0000FF00); // green mask
        BinaryPrimitives.WriteUInt32LittleEndian(header[48..], 0x000000FF); // blue mask
        BinaryPrimitives.WriteUInt32LittleEndian(header[52..], 0xFF000000); // alpha mask
        BinaryPrimitives.WriteUInt32LittleEndian(header[56..], 0x73524742); // LCS_sRGB ('sRGB')
        BinaryPrimitives.WriteUInt32LittleEndian(header[108..], 4);         // LCS_GM_IMAGES
        var offset = BitmapV5HeaderSize;
        Span<byte> px = stackalloc byte[4];
        for (var y = frame.Height - 1; y >= 0; y--)
        {
            var row = frame.GetRowReadOnly(y);
            for (var x = 0; x < frame.Width; x++, offset += 4)
            {
                row.Slice(x * 4, 4).CopyTo(px);
                PixelConverter.UnpremultiplyBgra8(px);
                px.CopyTo(data.AsSpan(offset, 4));
            }
        }

        return data;
    }

    /// <summary>Resamples a mask to the given size (bilinear; the original array when the size already matches).</summary>
    /// <param name="mask">The mask.</param>
    /// <param name="width">The target width.</param>
    /// <param name="height">The target height.</param>
    /// <returns>The alpha bytes (<paramref name="width"/> × <paramref name="height"/>).</returns>
    public static byte[] ResampleMask(AlphaMask mask, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(mask);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (mask.Width == width && mask.Height == height)
        {
            return mask.Alpha;
        }

        var result = new byte[width * height];
        var sx = (double)mask.Width / width;
        var sy = (double)mask.Height / height;
        for (var y = 0; y < height; y++)
        {
            var fy = Math.Clamp(((y + 0.5) * sy) - 0.5, 0, mask.Height - 1);
            var y0 = (int)fy;
            var y1 = Math.Min(y0 + 1, mask.Height - 1);
            var ty = fy - y0;
            for (var x = 0; x < width; x++)
            {
                var fx = Math.Clamp(((x + 0.5) * sx) - 0.5, 0, mask.Width - 1);
                var x0 = (int)fx;
                var x1 = Math.Min(x0 + 1, mask.Width - 1);
                var tx = fx - x0;
                var top = (mask[x0, y0] * (1 - tx)) + (mask[x1, y0] * tx);
                var bottom = (mask[x0, y1] * (1 - tx)) + (mask[x1, y1] * tx);
                result[(y * width) + x] = (byte)Math.Clamp(Math.Round((top * (1 - ty)) + (bottom * ty)), 0, 255);
            }
        }

        return result;
    }

    private static void RequirePremultiplied(ImageFrameBuffer frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Format != PixelFormatKind.Bgra8Premultiplied)
        {
            throw new ArgumentException("A premultiplied BGRA8 frame is required.", nameof(frame));
        }
    }

    private static void WriteInfoHeader(Span<byte> data, ImageFrameBuffer frame, int headerSize, uint compression)
    {
        BinaryPrimitives.WriteInt32LittleEndian(data, headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(data[4..], frame.Width);
        BinaryPrimitives.WriteInt32LittleEndian(data[8..], frame.Height); // positive = bottom-up
        BinaryPrimitives.WriteUInt16LittleEndian(data[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data[14..], 32);
        BinaryPrimitives.WriteUInt32LittleEndian(data[16..], compression);
        BinaryPrimitives.WriteInt32LittleEndian(data[20..], frame.Width * frame.Height * 4);
        BinaryPrimitives.WriteInt32LittleEndian(data[24..], (int)Math.Round(frame.DpiX / 0.0254));
        BinaryPrimitives.WriteInt32LittleEndian(data[28..], (int)Math.Round(frame.DpiY / 0.0254));
    }
}

/// <summary>The Copy Subject clipboard payload.</summary>
/// <param name="Png">The cut-out as PNG with alpha (clipboard format <c>"PNG"</c>, preferred by modern applications).</param>
/// <param name="Dib">A <c>CF_DIB</c> (<c>DeviceIndependentBitmap</c>) payload composited over white, for applications without alpha support.</param>
/// <param name="DibV5">A <c>CF_DIBV5</c> payload with straight alpha.</param>
/// <param name="SourceBounds">The cut-out's rectangle in the source frame (pixels).</param>
public sealed record SubjectClipboardData(byte[] Png, byte[] Dib, byte[] DibV5, PixelRect SourceBounds)
{
    /// <summary>The clipboard format name applications use for PNG data.</summary>
    public const string PngFormatName = "PNG";

    /// <summary>The standard clipboard format name of <c>CF_DIB</c>.</summary>
    public const string DibFormatName = "DeviceIndependentBitmap";
}
