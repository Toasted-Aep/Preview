using System.Reflection;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Pixels;
using SharpGen.Runtime.Win32;
using Vortice.WIC;
using WicPixelFormat = Vortice.WIC.PixelFormat;

namespace PreviewClone.Imaging.Codecs;

/// <summary>
/// Decodes and encodes through the Windows Imaging Component. 8-bit sources become BGRA8 premultiplied; 16-bit integer
/// sources keep their bits as straight 16-bit RGBA or gray (still sRGB-encoded, never linear); float, half and fixed-point
/// sources become linear premultiplied RGBA float without clipping. Must be called on a thread-pool thread
/// (see <see cref="WicFactory"/> for the threading model).
/// </summary>
internal static class WicCodec
{
    private const int StripRows = 64;

    private static readonly HashSet<Guid> FloatFormats = CollectFormats(n => n.Contains("Float", StringComparison.Ordinal) || n.Contains("Half", StringComparison.Ordinal) || n.Contains("Fixed", StringComparison.Ordinal) || n.Contains("RGBE", StringComparison.Ordinal));
    private static readonly HashSet<Guid> HalfPrecisionFormats = CollectFormats(n => n.Contains("Half", StringComparison.Ordinal) || n.Contains("RGBE", StringComparison.Ordinal) || (n.Contains("Fixed", StringComparison.Ordinal) && (n.Contains("16bpp", StringComparison.Ordinal) || n.Contains("48bpp", StringComparison.Ordinal) || n.Contains("64bpp", StringComparison.Ordinal))));
    private static readonly HashSet<Guid> Integer16Formats = CollectFormats(n => n is "Format48bppRGB" or "Format48bppBGR" or "Format64bppRGBA" or "Format64bppBGRA" or "Format64bppPRGBA" or "Format64bppPBGRA" or "Format16bppGray" or "Format64bppRGB");
    private static readonly HashSet<Guid> GrayFormats = CollectFormats(n => n.Contains("Gray", StringComparison.Ordinal) || n.Contains("BlackWhite", StringComparison.Ordinal));

    /// <summary>Decodes every frame of <paramref name="data"/>.</summary>
    /// <param name="wic">The factory owner.</param>
    /// <param name="data">The file bytes.</param>
    /// <param name="ct">Cancels between frames.</param>
    /// <returns>The undecorated decode result.</returns>
    public static RawDecode Decode(WicFactory wic, byte[] data, CancellationToken ct)
    {
        WicFactory.EnsureComInitialized();
        var factory = wic.Factory;
        using var memory = new MemoryStream(data, writable: false);
        using var decoder = factory.CreateDecoderFromStream(memory, DecodeOptions.CacheOnDemand);
        var count = decoder.FrameCount;
        if (count == 0)
        {
            throw new InvalidDataException("The image contains no frames.");
        }

        var frames = new List<ImageFrameBuffer>((int)Math.Min(count, 256));
        ExifOrientation? orientation = null;
        byte[]? icc = null;
        ColorSpaceKind? implied = null;
        var isFloat = false;
        var isReduced = false;
        for (uint i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = decoder.GetFrame(i);
            var pixelFormat = frame.PixelFormat;
            if (i == 0)
            {
                orientation = TryReadOrientation(frame);
                (icc, implied) = ReadColorContexts(factory, frame);
                isFloat = FloatFormats.Contains(pixelFormat);
                if (implied is null && GrayFormats.Contains(pixelFormat))
                {
                    implied = ColorSpaceKind.Gray;
                }
            }

            frames.Add(ReadPixels(factory, frame, pixelFormat, ref isReduced));
        }

        return new RawDecode
        {
            Frames = frames,
            Backend = CodecBackend.Wic,
            ReportedOrientation = orientation,
            IccProfile = icc,
            ImpliedColorSpace = implied,
            IsFloatSource = isFloat,
            IsDepthReduced = isReduced,
        };
    }

    /// <summary>Encodes <paramref name="frames"/> into <paramref name="output"/> (which must be seekable).</summary>
    /// <param name="wic">The factory owner.</param>
    /// <param name="frames">The frames.</param>
    /// <param name="output">The destination.</param>
    /// <param name="options">The encode options.</param>
    /// <param name="descriptor">The target format.</param>
    /// <param name="ct">Cancels between frames.</param>
    public static void Encode(WicFactory wic, IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions options, ImageFormatDescriptor descriptor, CancellationToken ct)
    {
        WicFactory.EnsureComInitialized();
        var factory = wic.Factory;
        var container = FormatCatalog.GetWicContainer(descriptor.Id) ?? throw new NotSupportedException($"WIC cannot encode {descriptor.DisplayName}.");
        var keepAlpha = EncodePreparation.KeepsAlpha(options, descriptor);
        using var encoder = factory.CreateEncoder(container);
        encoder.Initialize(output, BitmapEncoderCacheOption.NoCache);
        foreach (var source in EncodePreparation.SelectFrames(frames, descriptor))
        {
            ct.ThrowIfCancellationRequested();
            var frame = EncodePreparation.FlattenIfNeeded(source, keepAlpha);
            var depth = EncodePreparation.IntegerDepth(frame, options, descriptor);
            var gray = StoresGrayChannel(descriptor) && EncodePreparation.StoresGray(frame, options);
            if (!frame.Format.IsFloatingPoint())
            {
                frame = EncodePreparation.ToStored(frame, depth, gray);
            }

            using var frameEncode = encoder.CreateNewFrame(out var bag);
            using (bag)
            {
                ConfigureProperties(bag, descriptor, options);
                frameEncode.Initialize(bag).CheckError();
            }

            frameEncode.SetSize((uint)frame.Width, (uint)frame.Height).CheckError();
            var (dpiX, dpiY) = EncodePreparation.Resolution(frame, options);
            frameEncode.SetResolution(dpiX, dpiY);
            var target = ChooseTargetFormat(frame, options, descriptor, keepAlpha, depth);
            frameEncode.SetPixelFormat(ref target);
            TrySetColorContext(factory, frameEncode, EncodePreparation.EmbeddableProfile(options, gray));

            if (TryWriteRows(frameEncode, frame, target))
            {
                frameEncode.Commit();
                continue;
            }

            var sourceFormat = ToWicFormat(frame.Format);
            using var bitmap = factory.CreateBitmapFromMemory((uint)frame.Width, (uint)frame.Height, sourceFormat, frame.Pixels, (uint)frame.Stride);
            if (target == sourceFormat)
            {
                frameEncode.WriteSource(bitmap).CheckError();
            }
            else
            {
                using var converter = factory.CreateFormatConverter();
                converter.Initialize(bitmap, target, BitmapDitherType.None, null!, 0, BitmapPaletteType.Custom).CheckError();
                frameEncode.WriteSource(converter).CheckError();
            }

            frameEncode.Commit();
        }

        encoder.Commit();
    }

    private static void ConfigureProperties(IPropertyBag2 bag, ImageFormatDescriptor descriptor, ImageEncodeOptions options)
    {
        if (descriptor.SupportsQuality)
        {
            TrySet(bag, "ImageQuality", (float)options.Quality);
        }

        if (descriptor.Id == WellKnownFormatIds.Tiff)
        {
            // WICTiffCompressionLZW: lossless and widely supported.
            TrySet(bag, "TiffCompressionMethod", (byte)4);
        }
    }

    private static void TrySet<T>(IPropertyBag2 bag, string name, T value)
    {
        try
        {
            bag.Set(name, value);
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or COMException or ArgumentException or KeyNotFoundException)
        {
            // The encoder does not expose the option; its default applies.
        }
    }

    /// <summary>Returns whether the format's WIC encoder stores one-channel gray pixels at 8 bits and, where it has them, 16 bits.</summary>
    private static bool StoresGrayChannel(ImageFormatDescriptor descriptor)
        => descriptor.Id is WellKnownFormatIds.Png or WellKnownFormatIds.Tiff or WellKnownFormatIds.Jpeg or WellKnownFormatIds.JpegXr;

    /// <summary>
    /// Writes 16-bit integer frames in strips straight from their own memory, without the copies that a WIC bitmap and
    /// converter need for a whole page (a scan can have hundreds of megabytes).
    /// </summary>
    /// <returns><see langword="false"/> when the frame or the encoder's pixel format needs the general path.</returns>
    private static unsafe bool TryWriteRows(IWICBitmapFrameEncode frameEncode, ImageFrameBuffer frame, Guid target)
    {
        var dropAlpha = frame.Format == PixelFormatKind.Rgba16Straight && target == WicPixelFormat.Format48bppRGB;
        if (!frame.Format.IsInteger16() || (!dropAlpha && target != ToWicFormat(frame.Format)))
        {
            return false;
        }

        if (!dropAlpha)
        {
            fixed (byte* pixels = frame.Pixels)
            {
                for (var y = 0; y < frame.Height; y += StripRows)
                {
                    var rows = Math.Min(StripRows, frame.Height - y);
                    var size = ((rows - 1) * frame.Stride) + frame.RowBytes;
                    frameEncode.WritePixels((uint)rows, (uint)frame.Stride, (uint)size, pixels + ((long)y * frame.Stride)).CheckError();
                }
            }

            return true;
        }

        var stride = frame.Width * 3;
        var strip = new ushort[stride * Math.Min(StripRows, frame.Height)];
        fixed (ushort* pixels = strip)
        {
            for (var y = 0; y < frame.Height; y += StripRows)
            {
                var rows = Math.Min(StripRows, frame.Height - y);
                for (var r = 0; r < rows; r++)
                {
                    var source = MemoryMarshal.Cast<byte, ushort>(frame.GetRowReadOnly(y + r));
                    var row = strip.AsSpan(r * stride, stride);
                    for (int s = 0, d = 0; d < row.Length; s += 4, d += 3)
                    {
                        row[d] = source[s];
                        row[d + 1] = source[s + 1];
                        row[d + 2] = source[s + 2];
                    }
                }

                frameEncode.WritePixels((uint)rows, (uint)(stride * sizeof(ushort)), (uint)(rows * stride * sizeof(ushort)), pixels).CheckError();
            }
        }

        return true;
    }

    private static void TrySetColorContext(IWICImagingFactory factory, IWICBitmapFrameEncode frameEncode, byte[]? icc)
    {
        if (icc is null)
        {
            return;
        }

        try
        {
            using var context = factory.CreateColorContext();
            context.InitializeFromMemory(icc).CheckError();
            frameEncode.SetColorContexts([context]);
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or COMException)
        {
            // Not every encoder stores ICC profiles (e.g. BMP); the pixels are still written.
        }
    }

    private static Guid ChooseTargetFormat(ImageFrameBuffer frame, ImageEncodeOptions options, ImageFormatDescriptor descriptor, bool keepAlpha, int depth)
    {
        if (EncodePreparation.WritesFloat(frame, options, descriptor))
        {
            return options.BitDepth >= 32 ? WicPixelFormat.Format128bppRGBAFloat : WicPixelFormat.Format64bppRGBAHalf;
        }

        if (!frame.Format.HasAlphaChannel())
        {
            return ToWicFormat(frame.Format);
        }

        var sixteen = depth == 16;
        return descriptor.Id switch
        {
            WellKnownFormatIds.Jpeg => WicPixelFormat.Format24bppBGR,
            _ when sixteen => keepAlpha ? WicPixelFormat.Format64bppRGBA : WicPixelFormat.Format48bppRGB,
            _ => keepAlpha ? WicPixelFormat.Format32bppBGRA : WicPixelFormat.Format24bppBGR,
        };
    }

    private static Guid ToWicFormat(PixelFormatKind format) => format switch
    {
        PixelFormatKind.Bgra8Premultiplied => WicPixelFormat.Format32bppPBGRA,
        PixelFormatKind.Bgra8Straight => WicPixelFormat.Format32bppBGRA,
        PixelFormatKind.Rgba16Float => WicPixelFormat.Format64bppPRGBAHalf,
        PixelFormatKind.Rgba32Float => WicPixelFormat.Format128bppPRGBAFloat,
        PixelFormatKind.Gray8 => WicPixelFormat.Format8bppGray,
        PixelFormatKind.Rgba16Straight => WicPixelFormat.Format64bppRGBA,
        PixelFormatKind.Gray16 => WicPixelFormat.Format16bppGray,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown pixel format."),
    };

    private static ImageFrameBuffer ReadPixels(IWICImagingFactory factory, IWICBitmapSource frame, Guid pixelFormat, ref bool isReduced)
    {
        var size = frame.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            throw new InvalidDataException("The image frame has no pixels.");
        }

        frame.GetResolution(out var dpiX, out var dpiY);
        dpiX = AdjustSizeCalculator.SanitizeDpi(dpiX);
        dpiY = AdjustSizeCalculator.SanitizeDpi(dpiY);

        if (FloatFormats.Contains(pixelFormat))
        {
            var buffer = ImageFrameBuffer.Create(size.Width, size.Height, PixelFormatKind.Rgba32Float, dpiX, dpiY);
            CopyConverted(factory, frame, pixelFormat, WicPixelFormat.Format128bppPRGBAFloat, buffer);
            return HalfPrecisionFormats.Contains(pixelFormat) ? PixelConverter.Convert(buffer, PixelFormatKind.Rgba16Float) : buffer;
        }

        if (Integer16Formats.Contains(pixelFormat))
        {
            var format = pixelFormat == WicPixelFormat.Format16bppGray ? PixelFormatKind.Gray16 : PixelFormatKind.Rgba16Straight;
            if (SixteenBitConverter.TryCreateFrame(size.Width, size.Height, format, dpiX, dpiY) is { } wide)
            {
                CopyConverted(factory, frame, pixelFormat, ToWicFormat(format), wide);
                return wide;
            }

            isReduced = true;
        }

        var bgra = ImageFrameBuffer.Create(size.Width, size.Height, PixelFormatKind.Bgra8Premultiplied, dpiX, dpiY);
        CopyConverted(factory, frame, pixelFormat, WicPixelFormat.Format32bppPBGRA, bgra);
        return bgra;
    }

    private static void CopyConverted(IWICImagingFactory factory, IWICBitmapSource frame, Guid from, Guid to, ImageFrameBuffer target)
    {
        if (from == to)
        {
            frame.CopyPixels((uint)target.Stride, target.Pixels.AsSpan());
            return;
        }

        using var converter = factory.CreateFormatConverter();
        converter.Initialize(frame, to, BitmapDitherType.None, null!, 0, BitmapPaletteType.Custom).CheckError();
        converter.CopyPixels((uint)target.Stride, target.Pixels.AsSpan());
    }

    private static ExifOrientation? TryReadOrientation(IWICBitmapFrameDecode frame)
    {
        try
        {
            using var reader = frame.MetadataQueryReader;
            var value = reader.GetMetadataByName("System.Photo.Orientation").Value;
            return value is null ? null : ExifOrientationExtensions.FromTagValue(Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or COMException or InvalidCastException or FormatException or OverflowException or NullReferenceException)
        {
            return null;
        }
    }

    private static (byte[]? Icc, ColorSpaceKind? Implied) ReadColorContexts(IWICImagingFactory factory, IWICBitmapFrameDecode frame)
    {
        IWICColorContext[]? contexts = null;
        try
        {
            contexts = frame.TryGetColorContexts(factory);
            if (contexts is null)
            {
                return (null, null);
            }

            ColorSpaceKind? implied = null;
            foreach (var context in contexts)
            {
                if (context.Type == ColorContextType.Profile)
                {
                    var bytes = ReadProfileBytes(context);
                    if (bytes is { Length: > 0 })
                    {
                        return (bytes, null);
                    }
                }
                else if (context.Type == ColorContextType.ExifColorSpace)
                {
                    implied = context.ExifColorSpace switch
                    {
                        1 => ColorSpaceKind.Srgb,
                        2 => ColorSpaceKind.AdobeRgb,
                        _ => implied,
                    };
                }
            }

            return (null, implied);
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or COMException)
        {
            return (null, null);
        }
        finally
        {
            if (contexts is not null)
            {
                foreach (var context in contexts)
                {
                    context?.Dispose();
                }
            }
        }
    }

    private static unsafe byte[]? ReadProfileBytes(IWICColorContext context)
    {
        context.GetProfileBytes(0, null, out var length).CheckError();
        if (length == 0)
        {
            return null;
        }

        var bytes = new byte[length];
        fixed (byte* p = bytes)
        {
            context.GetProfileBytes(length, p, out _).CheckError();
        }

        return bytes;
    }

    private static HashSet<Guid> CollectFormats(Func<string, bool> predicate)
    {
        var set = new HashSet<Guid>();
        foreach (var field in typeof(WicPixelFormat).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.FieldType == typeof(Guid) && predicate(field.Name) && field.GetValue(null) is Guid guid)
            {
                set.Add(guid);
            }
        }

        return set;
    }
}
