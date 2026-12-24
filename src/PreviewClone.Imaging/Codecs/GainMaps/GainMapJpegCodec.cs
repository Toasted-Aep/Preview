using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using SharpGen.Runtime.Win32;
using Vortice.WIC;
using WicPixelFormat = Vortice.WIC.PixelFormat;

namespace PreviewClone.Imaging.Codecs.GainMaps;

/// <summary>
/// Decodes and encodes gain-map JPEG planes. Gain-map samples are encoded recovery values, not colours, so no colour
/// management or gamma conversion is applied: one-component JPEGs become <see cref="PixelFormatKind.Gray8"/>, colour
/// JPEGs <see cref="PixelFormatKind.Bgra8Premultiplied"/> with opaque alpha (identical to straight alpha). Call on a
/// thread-pool thread (see <see cref="WicFactory"/>).
/// </summary>
internal static class GainMapJpegCodec
{
    /// <summary>
    /// The JPEG quality used when a gain map has to be encoded (no original bytes to re-mux). Its samples are exponents, so
    /// small errors are visible: at 2 stops, the 7 codes that quality 0.95 is off next to an edge are 4 % of brightness. The
    /// best quality is off by 1 (gray) and costs about 170 KB more for the quarter-size map of a 12-megapixel photo.
    /// </summary>
    public const double EncodeQuality = 1.0;

    /// <summary>WICJpegYCrCbSubsampling444: the channels of a colour map are independent, sharing them between pixels mixes boosts.</summary>
    private const byte NoSubsampling = 3;

    /// <summary>Decodes a gain-map JPEG with WIC, falling back to Magick.NET.</summary>
    /// <param name="wic">The WIC factory owner.</param>
    /// <param name="jpeg">The gain-map JPEG bytes.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The gain-map plane.</returns>
    /// <exception cref="InvalidDataException">No decoder could read the plane.</exception>
    public static ImageFrameBuffer Decode(WicFactory wic, byte[] jpeg, CancellationToken ct)
    {
        var components = JpegSegments.ReadComponentCount(jpeg);
        if (components is not (1 or 3))
        {
            throw new InvalidDataException($"The gain-map JPEG has {components} components; 1 or 3 are supported.");
        }

        Exception? wicError = null;
        WicFactory.EnsureComInitialized();
        if (wic.IsAvailable)
        {
            try
            {
                return DecodeWithWic(wic.Factory, jpeg, components == 1);
            }
            catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or COMException or InvalidDataException or ArgumentException or InvalidOperationException)
            {
                wicError = ex;
            }
        }

        ct.ThrowIfCancellationRequested();
        try
        {
            var frame = MagickCodec.Decode(jpeg, WellKnownFormatIds.Jpeg, ".jpg", ct).Frames[0];
            return components == 1 ? ExtractGreen(frame) : frame;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            throw new InvalidDataException("The gain-map JPEG could not be decoded.", wicError ?? ex);
        }
    }

    /// <summary>Encodes a gain-map plane as JPEG (grayscale for <see cref="PixelFormatKind.Gray8"/>, otherwise colour).</summary>
    /// <param name="wic">The WIC factory owner.</param>
    /// <param name="map">The plane; float planes are clamped to [0, 1].</param>
    /// <param name="quality">The JPEG quality in [0, 1].</param>
    /// <returns>The JPEG bytes.</returns>
    public static byte[] Encode(WicFactory wic, ImageFrameBuffer map, double quality = EncodeQuality)
    {
        ArgumentNullException.ThrowIfNull(map);
        WicFactory.EnsureComInitialized();
        var factory = wic.Factory;
        var gray = map.Format == PixelFormatKind.Gray8;
        var source = gray || map.Format is PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight ? map : ToBgra8(map);
        using var output = new MemoryStream();
        using (var encoder = factory.CreateEncoder(ContainerFormatGuids.Jpeg))
        {
            encoder.Initialize(output, BitmapEncoderCacheOption.NoCache);
            using var frame = encoder.CreateNewFrame(out var bag);
            using (bag)
            {
                try
                {
                    bag.Set("ImageQuality", (float)Math.Clamp(quality, 0.0, 1.0));
                    if (!gray)
                    {
                        bag.Set("JpegYCrCbSubsampling", NoSubsampling);
                    }
                }
                catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or COMException or ArgumentException or KeyNotFoundException)
                {
                    // The encoder default quality applies.
                }

                frame.Initialize(bag).CheckError();
            }

            frame.SetSize((uint)source.Width, (uint)source.Height).CheckError();
            var target = gray ? WicPixelFormat.Format8bppGray : WicPixelFormat.Format24bppBGR;
            frame.SetPixelFormat(ref target);
            var sourceFormat = gray ? WicPixelFormat.Format8bppGray : WicPixelFormat.Format32bppBGRA;
            using var bitmap = factory.CreateBitmapFromMemory((uint)source.Width, (uint)source.Height, sourceFormat, source.Pixels, (uint)source.Stride);
            if (target == sourceFormat)
            {
                frame.WriteSource(bitmap).CheckError();
            }
            else
            {
                using var converter = factory.CreateFormatConverter();
                converter.Initialize(bitmap, target, BitmapDitherType.None, null!, 0, BitmapPaletteType.Custom).CheckError();
                frame.WriteSource(converter).CheckError();
            }

            frame.Commit();
            encoder.Commit();
        }

        return output.ToArray();
    }

    private static ImageFrameBuffer DecodeWithWic(IWICImagingFactory factory, byte[] jpeg, bool gray)
    {
        using var memory = new MemoryStream(jpeg, writable: false);
        using var decoder = factory.CreateDecoderFromStream(memory, DecodeOptions.CacheOnDemand);
        if (decoder.FrameCount == 0)
        {
            throw new InvalidDataException("The gain-map JPEG contains no frames.");
        }

        using var frame = decoder.GetFrame(0);
        var size = frame.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            throw new InvalidDataException("The gain-map JPEG has no pixels.");
        }

        var buffer = ImageFrameBuffer.Create(size.Width, size.Height, gray ? PixelFormatKind.Gray8 : PixelFormatKind.Bgra8Premultiplied);
        var target = gray ? WicPixelFormat.Format8bppGray : WicPixelFormat.Format32bppBGRA;
        if (frame.PixelFormat == target)
        {
            frame.CopyPixels((uint)buffer.Stride, buffer.Pixels.AsSpan());
        }
        else
        {
            using var converter = factory.CreateFormatConverter();
            converter.Initialize(frame, target, BitmapDitherType.None, null!, 0, BitmapPaletteType.Custom).CheckError();
            converter.CopyPixels((uint)buffer.Stride, buffer.Pixels.AsSpan());
        }

        return buffer;
    }

    private static ImageFrameBuffer ExtractGreen(ImageFrameBuffer bgra)
    {
        var gray = ImageFrameBuffer.Create(bgra.Width, bgra.Height, PixelFormatKind.Gray8);
        for (var y = 0; y < bgra.Height; y++)
        {
            var source = bgra.GetRowReadOnly(y);
            var target = gray.GetRow(y);
            for (var x = 0; x < bgra.Width; x++)
            {
                target[x] = source[(x * 4) + 1];
            }
        }

        return gray;
    }

    private static ImageFrameBuffer ToBgra8(ImageFrameBuffer map)
    {
        var result = ImageFrameBuffer.Create(map.Width, map.Height, PixelFormatKind.Bgra8Straight);
        for (var y = 0; y < map.Height; y++)
        {
            var row = result.GetRow(y);
            for (var x = 0; x < map.Width; x++)
            {
                var t = GainMapMath.Texel(map, x, y);
                row[x * 4] = ToByte(t.B);
                row[(x * 4) + 1] = ToByte(t.G);
                row[(x * 4) + 2] = ToByte(t.R);
                row[(x * 4) + 3] = 255;
            }
        }

        return result;

        static byte ToByte(double v) => (byte)Math.Round(Math.Clamp(double.IsNaN(v) ? 0 : v, 0.0, 1.0) * 255.0);
    }
}
