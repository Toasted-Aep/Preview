using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Imaging;

/// <summary>
/// CPU helpers that turn <see cref="ImageFrameBuffer"/>s into what the shell displays: BGRA8 premultiplied copies,
/// box-filtered thumbnails, rectangular tiles and XAML <see cref="WriteableBitmap"/>s.
/// </summary>
public static class FrameBufferConversions
{
    /// <summary>The largest 16-bit integer frame that is shown with all its bits; a larger one is shown through 8-bit tiles.</summary>
    public const long MaxDisplayedSixteenBitBytes = 128L * 1024 * 1024;

    /// <summary>
    /// Returns whether the canvas shows a 16-bit integer frame with all its bits, so that the live preview of strong colour
    /// adjustments has the same tones as the saved file. Transparent frames need premultiplied pixels for clean edges, and
    /// large scans would double their memory: both are shown through 8-bit copies, which look the same without adjustments.
    /// Only the display is affected; edits and saves always read the 16-bit frame.
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <returns><see langword="true"/> when its tiles keep 16 bits.</returns>
    public static bool ShowsSixteenBits(ImageFrameBuffer frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return frame.Format.IsInteger16()
            && (long)frame.RowBytes * frame.Height <= MaxDisplayedSixteenBitBytes
            && !SixteenBitPixels.HasTransparency(frame);
    }

    /// <summary>
    /// Returns a buffer the canvas renderer accepts: BGRA8 premultiplied or RGBA16F are passed through, other formats
    /// are converted (straight alpha is premultiplied, gray is expanded, RGBA32F is narrowed to RGBA16F, 16-bit integers are
    /// narrowed unless <see cref="ShowsSixteenBits"/>).
    /// </summary>
    /// <param name="source">The source buffer.</param>
    /// <returns>The source itself or a converted copy.</returns>
    public static ImageFrameBuffer ToRenderable(ImageFrameBuffer source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Format switch
        {
            PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Rgba16Float => source,
            PixelFormatKind.Rgba32Float => ToRgba16Float(source),
            PixelFormatKind.Rgba16Straight or PixelFormatKind.Gray16 => ShowsSixteenBits(source) ? source : SixteenBitPixels.ToEightBit(source),
            _ => ToBgra8Premultiplied(source),
        };
    }

    /// <summary>Converts any supported format to BGRA8 premultiplied (HDR values are clamped to [0, 1]).</summary>
    /// <param name="source">The source buffer.</param>
    /// <returns>The source itself when already BGRA8 premultiplied, otherwise a converted copy.</returns>
    public static ImageFrameBuffer ToBgra8Premultiplied(ImageFrameBuffer source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Format == PixelFormatKind.Bgra8Premultiplied)
        {
            return source;
        }

        var result = ImageFrameBuffer.Create(source.Width, source.Height, PixelFormatKind.Bgra8Premultiplied, source.DpiX, source.DpiY);
        Parallel.For(0, source.Height, y => DisplayPixels.ReadRow(source, y, result.GetRow(y)));
        return result;
    }

    /// <summary>Copies a rectangle of <paramref name="source"/> into a new tightly packed buffer of the same format.</summary>
    /// <param name="source">The source buffer.</param>
    /// <param name="x">The left edge in pixels.</param>
    /// <param name="y">The top edge in pixels.</param>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <returns>The tile.</returns>
    public static ImageFrameBuffer Crop(ImageFrameBuffer source, int x, int y, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (x < 0 || y < 0 || width <= 0 || height <= 0 || x + width > source.Width || y + height > source.Height)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "The rectangle must lie inside the source buffer.");
        }

        var tile = ImageFrameBuffer.Create(width, height, source.Format, source.DpiX, source.DpiY);
        var bpp = source.BytesPerPixel;
        for (var row = 0; row < height; row++)
        {
            source.GetRowReadOnly(y + row).Slice(x * bpp, width * bpp).CopyTo(tile.GetRow(row));
        }

        return tile;
    }

    /// <summary>Box-filters a BGRA8 premultiplied copy of <paramref name="source"/> so it fits <paramref name="maxSide"/>.</summary>
    /// <param name="source">The source buffer (any format).</param>
    /// <param name="maxSide">The maximum width/height in pixels.</param>
    /// <returns>The thumbnail (a copy even when no scaling is needed).</returns>
    public static ImageFrameBuffer CreateThumbnail(ImageFrameBuffer source, int maxSide) => DisplayPixels.CreateThumbnail(source, maxSide);

    /// <summary>Creates a XAML bitmap from a buffer (converted to BGRA8 premultiplied). Call on the UI thread.</summary>
    /// <param name="source">The pixels.</param>
    /// <returns>The bitmap.</returns>
    public static WriteableBitmap ToWriteableBitmap(ImageFrameBuffer source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var bgra = ToBgra8Premultiplied(source);
        var bitmap = new WriteableBitmap(bgra.Width, bgra.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            if (bgra.Stride == bgra.RowBytes)
            {
                stream.Write(bgra.Pixels, 0, bgra.RowBytes * bgra.Height);
            }
            else
            {
                for (var y = 0; y < bgra.Height; y++)
                {
                    stream.Write(bgra.GetRowReadOnly(y));
                }
            }
        }

        bitmap.Invalidate();
        return bitmap;
    }

    private static ImageFrameBuffer ToRgba16Float(ImageFrameBuffer source)
    {
        var result = ImageFrameBuffer.Create(source.Width, source.Height, PixelFormatKind.Rgba16Float, source.DpiX, source.DpiY);
        for (var y = 0; y < source.Height; y++)
        {
            var src = MemoryMarshal.Cast<byte, float>(source.GetRowReadOnly(y));
            var dst = MemoryMarshal.Cast<byte, Half>(result.GetRow(y));
            for (var i = 0; i < source.Width * 4; i++)
            {
                dst[i] = (Half)src[i];
            }
        }

        return result;
    }
}
