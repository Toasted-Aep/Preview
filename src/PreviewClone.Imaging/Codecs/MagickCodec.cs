using System.Runtime.InteropServices;
using ImageMagick;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Codecs.Animation;
using PreviewClone.Imaging.Pixels;
using PreviewClone.Imaging.Transforms;

namespace PreviewClone.Imaging.Codecs;

/// <summary>
/// Decodes and encodes through Magick.NET (Q16 HDRI): GIF coalescing, PSD composites, TGA, OpenEXR, Radiance HDR,
/// JPEG 2000, camera RAW, WebP/ICO encoding and the decode fallback for every other format. HDRI keeps float samples
/// above 1.0 intact. Magick.NET objects are created and disposed per call, so this type is thread-safe.
/// </summary>
internal static class MagickCodec
{
    /// <summary>The largest edge an ICO entry may have.</summary>
    public const int MaxIconSize = 256;

    private const int StripRows = 64;

    /// <summary>Decodes <paramref name="data"/>.</summary>
    /// <param name="data">The file bytes.</param>
    /// <param name="formatId">The resolved format.</param>
    /// <param name="extension">The file extension hint (selects the RAW flavour), or <see langword="null"/>.</param>
    /// <param name="ct">Cancels between frames.</param>
    /// <returns>The undecorated decode result.</returns>
    public static RawDecode Decode(byte[] data, string formatId, string? extension, CancellationToken ct)
    {
        if (formatId == WellKnownFormatIds.WebP && WebPAnimationReader.IsAnimated(data))
        {
            return WebPAnimationReader.Decode(data, ct);
        }

        var settings = new MagickReadSettings();
        if (ToReadFormat(formatId, extension) is { } explicitFormat)
        {
            settings.Format = explicitFormat;
        }

        using var images = new MagickImageCollection();
        images.Read(data, settings);
        if (images.Count == 0)
        {
            throw new InvalidDataException("The image contains no frames.");
        }

        if (formatId == WellKnownFormatIds.Gif && images.Count > 1)
        {
            // Frames without a transparent colour have no alpha channel, and coalescing would then paint the part of the canvas
            // they do not cover in the file's background colour. Every viewer leaves it transparent.
            foreach (var image in images)
            {
                image.Alpha(AlphaAction.Set);
            }

            images.Coalesce();
        }

        // Not images.ToList(): LINQ calls CopyTo, for which Magick.NET clones every picture (twice the memory, and the clone of a
        // gray picture with transparency gets its transparency from the palette, which is wrong).
        var all = new List<IMagickImage<float>>(images.Count);
        foreach (var image in images)
        {
            all.Add(image);
        }

        var selected = formatId switch
        {
            WellKnownFormatIds.Gif or WellKnownFormatIds.WebP or WellKnownFormatIds.Tiff => all,
            WellKnownFormatIds.Ico => all.OrderByDescending(i => (long)i.Width * i.Height).ThenByDescending(i => i.Depth).ToList(),
            WellKnownFormatIds.Psd => [PsdTransparency.SelectPicture(all, data, ct)],
            _ => [all[0]], // The primary image.
        };

        var first = all[0];
        var isFloat = IsFloatSource(first, formatId);
        var isReduced = false;
        var frames = new List<ImageFrameBuffer>(selected.Count);
        foreach (var image in selected)
        {
            ct.ThrowIfCancellationRequested();
            if (formatId == WellKnownFormatIds.Psd && !ReferenceEquals(image, first))
            {
                image.Density = first.Density;
            }

            var frame = isFloat ? ToFloatFrame(image, formatId) : ToIntegerFrame(image, ref isReduced);
            if (formatId == WellKnownFormatIds.Gif && selected.Count > 1)
            {
                var ticks = image.AnimationTicksPerSecond > 0 ? image.AnimationTicksPerSecond : 100;
                frame.FrameDelay = TimeSpan.FromSeconds((double)image.AnimationDelay / ticks);
            }

            frames.Add(frame);
        }

        var icc = first.GetProfile("icc")?.ToByteArray();
        var orientation = (int)first.Orientation;
        return new RawDecode
        {
            Frames = frames,
            Backend = CodecBackend.Magick,
            ReportedOrientation = orientation is >= 1 and <= 8 ? ExifOrientationExtensions.FromTagValue(orientation) : null,
            IccProfile = icc is { Length: > 0 } ? icc : null,
            ImpliedColorSpace = first.ColorSpace is ColorSpace.Gray or ColorSpace.LinearGray ? ColorSpaceKind.Gray
                : first.ColorSpace == ColorSpace.CMYK ? ColorSpaceKind.Cmyk : null,
            IsFloatSource = isFloat,
            IsDepthReduced = isReduced,
            LoopCount = formatId == WellKnownFormatIds.Gif && images.Count > 1 ? (int)Math.Min(first.AnimationIterations, int.MaxValue) : 0,
        };
    }

    /// <summary>Encodes <paramref name="frames"/> into <paramref name="output"/>.</summary>
    /// <param name="frames">The frames.</param>
    /// <param name="output">The destination.</param>
    /// <param name="options">The encode options.</param>
    /// <param name="descriptor">The target format.</param>
    /// <param name="ct">Cancels between frames.</param>
    public static void Encode(IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions options, ImageFormatDescriptor descriptor, CancellationToken ct)
    {
        if (descriptor.Id == WellKnownFormatIds.Gif)
        {
            GifWriter.Encode(frames, output, options, descriptor, ct);
            return;
        }

        var format = ToWriteFormat(descriptor.Id);
        var keepAlpha = EncodePreparation.KeepsAlpha(options, descriptor);
        using var collection = new MagickImageCollection();
        foreach (var source in EncodePreparation.SelectFrames(frames, descriptor))
        {
            ct.ThrowIfCancellationRequested();
            var frame = EncodePreparation.FlattenIfNeeded(source, keepAlpha);
            if (descriptor.Id == WellKnownFormatIds.Ico && (frame.Width > MaxIconSize || frame.Height > MaxIconSize))
            {
                var scale = (double)MaxIconSize / Math.Max(frame.Width, frame.Height);
                frame = Resampler.Resize(frame, Math.Max(1, (int)Math.Round(frame.Width * scale)), Math.Max(1, (int)Math.Round(frame.Height * scale)), ResampleFilter.Lanczos);
            }

            var writesFloat = EncodePreparation.WritesFloat(frame, options, descriptor);
            var depth = EncodePreparation.IntegerDepth(frame, options, descriptor);
            var isPsd = descriptor.Id == WellKnownFormatIds.Psd;
            var gray = !writesFloat && (isPsd ? EncodePreparation.StoresGrayWithAlpha(frame, options) : EncodePreparation.StoresGray(frame, options));
            ImageFrameBuffer? layerFrame = null;
            if (isPsd && keepAlpha && PixelAnalysis.HasTransparency(frame))
            {
                // Magick.NET would write the plain colours into the merged image, which holds them blended with white: hand it
                // both, the merged image and the picture itself as the layer.
                var layerFormat = depth == 16 && frame.Format.BitsPerChannel() > 8 ? PixelFormatKind.Rgba16Straight : PixelFormatKind.Bgra8Straight;
                layerFrame = frame.Format == layerFormat ? frame : PixelConverter.Convert(frame, layerFormat);
                frame = PsdTransparency.BlendWithWhite(layerFrame);
            }

            var image = writesFloat ? FromFloatFrame(frame) : FromIntegerFrame(frame, depth);
            try
            {
                var (dpiX, dpiY) = EncodePreparation.Resolution(frame, options);
                image.Density = new Density(dpiX, dpiY, DensityUnit.PixelsPerInch);
                image.Depth = writesFloat ? ChooseFloatDepth(descriptor, options) : (uint)depth;
                if (writesFloat && descriptor.Id == WellKnownFormatIds.Tiff)
                {
                    image.Settings.SetDefine("quantum:format", "floating-point");
                    image.Settings.Compression = CompressionMethod.Zip; // LZW makes floating-point samples larger.
                }

                if (descriptor.SupportsQuality)
                {
                    image.Quality = (uint)Math.Clamp(Math.Round(options.Quality * 100), 1, 100);
                    if (descriptor.Id == WellKnownFormatIds.WebP && options.Quality >= 1.0)
                    {
                        image.Settings.SetDefine(MagickFormat.WebP, "lossless", true);
                    }
                }

                if (!keepAlpha)
                {
                    image.Alpha(AlphaAction.Off);
                }

                SetColorMode(image);
                if (EncodePreparation.EmbeddableProfile(options, gray) is { } icc)
                {
                    image.SetProfile(new ImageProfile("icc", icc));
                }

                if (descriptor.Id == WellKnownFormatIds.WebP && frames.Count > 1)
                {
                    // libwebp stores the differences between the full pictures and clears what turns transparent.
                    image.AnimationTicksPerSecond = 1000;
                    image.AnimationDelay = (uint)Math.Clamp(Math.Round((frame.FrameDelay ?? TimeSpan.Zero).TotalMilliseconds), 0, 0xFFFFFF);
                    image.AnimationIterations = (uint)Math.Clamp(options.LoopCount, 0, ushort.MaxValue);
                }

                collection.Add(image);
            }
            catch
            {
                image.Dispose();
                throw;
            }

            if (layerFrame is not null)
            {
                var layer = FromIntegerFrame(layerFrame, depth);
                collection.Add(layer);
                layer.Depth = (uint)depth;
                layer.Endian = Endian.MSB; // Otherwise the 16-bit samples of the layer are written with swapped bytes.
                layer.Label = "Layer 1";
                SetColorMode(layer);
            }

            void SetColorMode(MagickImage target)
            {
                if (gray)
                {
                    target.ColorSpace = ColorSpace.Gray;
                }
                else if (isPsd)
                {
                    // Magick.NET looks for gray pictures itself, in the merged image and in the layer separately, and one of them
                    // can be gray while the other is not.
                    target.SetAttribute("colorspace:auto-grayscale", "false");
                }
            }
        }

        if (descriptor.Id == WellKnownFormatIds.Jpeg2000 && collection.Count > 0 && collection[0].GetProfile("icc")?.ToByteArray() is { } profile)
        {
            using var file = new MemoryStream();
            collection.Write(file, format);
            Jpeg2000Profile.Write(file.GetBuffer().AsSpan(0, (int)file.Length), profile, output);
            return;
        }

        collection.Write(output, format);
    }

    /// <summary>Returns the bits of a floating-point sample. Windows programs take 16-bit ones in a TIFF file for integers.</summary>
    private static uint ChooseFloatDepth(ImageFormatDescriptor descriptor, ImageEncodeOptions options)
        => descriptor.Id is WellKnownFormatIds.RadianceHdr or WellKnownFormatIds.Tiff || (options.BitDepth >= 32 && descriptor.BitDepths.Contains(32)) ? 32u : 16u;

    private static bool IsFloatSource(IMagickImage<float> image, string formatId)
    {
        if (formatId is WellKnownFormatIds.OpenExr or WellKnownFormatIds.RadianceHdr)
        {
            return true;
        }

        return formatId is WellKnownFormatIds.Tiff or WellKnownFormatIds.Psd or WellKnownFormatIds.JpegXr
            && (image.Depth >= 32 || string.Equals(image.GetAttribute("quantum:format"), "floating-point", StringComparison.OrdinalIgnoreCase));
    }

    private static (double X, double Y) ReadDpi(IMagickImage<float> image)
    {
        var density = image.Density;
        var factor = density.Units switch
        {
            DensityUnit.PixelsPerInch => 1.0,
            DensityUnit.PixelsPerCentimeter => 2.54,
            _ => 0.0,
        };
        return factor == 0.0
            ? (ImageFrameBuffer.DefaultDpi, ImageFrameBuffer.DefaultDpi)
            : (AdjustSizeCalculator.SanitizeDpi(density.X * factor), AdjustSizeCalculator.SanitizeDpi(density.Y * factor));
    }

    /// <summary>
    /// Reads integer samples: images deeper than 8 bits keep 16 (gray ones as one channel) when those fit into memory, the others
    /// become BGRA8.
    /// </summary>
    private static ImageFrameBuffer ToIntegerFrame(IMagickImage<float> image, ref bool isReduced)
    {
        if (image.ColorSpace is not (ColorSpace.sRGB or ColorSpace.RGB or ColorSpace.Gray or ColorSpace.LinearGray or ColorSpace.Transparent or ColorSpace.Undefined))
        {
            image.ColorSpace = ColorSpace.sRGB;
        }

        var width = (int)image.Width;
        var height = (int)image.Height;
        using var pixels = image.GetPixelsUnsafe();
        var (dpiX, dpiY) = ReadDpi(image);
        if (image.Depth > 8)
        {
            var gray = image.ColorSpace is ColorSpace.Gray or ColorSpace.LinearGray && !image.HasAlpha;
            if (SixteenBitConverter.TryCreateFrame(width, height, gray ? PixelFormatKind.Gray16 : PixelFormatKind.Rgba16Straight, dpiX, dpiY) is { } wide)
            {
                for (var y = 0; y < height; y += StripRows)
                {
                    // In strips: the whole picture would need a second array of the same size.
                    var rows = Math.Min(StripRows, height - y);
                    var values = pixels.ToShortArray(0, y, (uint)width, (uint)rows, gray ? "R" : "RGBA") ?? throw new InvalidDataException("The image pixels could not be read.");
                    MemoryMarshal.AsBytes<ushort>(values).CopyTo(wide.Pixels.AsSpan(y * wide.Stride));
                }

                return wide;
            }

            isReduced = true;
        }

        var narrow = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied, dpiX, dpiY);
        for (var y = 0; y < height; y += StripRows)
        {
            var rows = Math.Min(StripRows, height - y);
            var values = pixels.ToByteArray(0, y, (uint)width, (uint)rows, PixelMapping.BGRA) ?? throw new InvalidDataException("The image pixels could not be read.");
            PixelConverter.PremultiplyBgra8(values);
            values.CopyTo(narrow.Pixels.AsSpan(y * narrow.Stride));
        }

        return narrow;
    }

    private static ImageFrameBuffer ToFloatFrame(IMagickImage<float> image, string formatId)
    {
        var width = (int)image.Width;
        var height = (int)image.Height;
        var (dpiX, dpiY) = ReadDpi(image);
        var result = ImageFrameBuffer.Create(width, height, PixelFormatKind.Rgba32Float, dpiX, dpiY);
        using var pixels = image.GetPixelsUnsafe();
        var values = pixels.ToArray() ?? throw new InvalidDataException("The image pixels could not be read.");
        var channels = (int)pixels.Channels;
        int r, g, b;
        if (channels <= 2)
        {
            r = g = b = 0;
        }
        else
        {
            r = (int)(pixels.GetChannelIndex(PixelChannel.Red) ?? 0);
            g = (int)(pixels.GetChannelIndex(PixelChannel.Green) ?? 1);
            b = (int)(pixels.GetChannelIndex(PixelChannel.Blue) ?? 2);
        }

        var alphaIndex = image.HasAlpha ? pixels.GetChannelIndex(PixelChannel.Alpha) : null;
        var a = alphaIndex is { } ai ? (int)ai : -1;
        // OpenEXR and Radiance HDR are linear by definition (the EXR reader reports sRGB with gamma 1.0), and floating-point TIFF
        // is read as linear by Windows as well; other float sources are gamma-encoded only when tagged sRGB/Gray with a
        // non-unity gamma.
        var encoded = formatId is not (WellKnownFormatIds.OpenExr or WellKnownFormatIds.RadianceHdr or WellKnownFormatIds.Tiff)
            && image.ColorSpace is ColorSpace.sRGB or ColorSpace.Gray && Math.Abs(image.Gamma - 1.0) > 0.01;
        var scale = 1f / Quantum.Max;
        var target = MemoryMarshal.Cast<byte, float>(result.Pixels.AsSpan());
        for (int i = 0, src = 0, dst = 0; i < width * height; i++, src += channels, dst += 4)
        {
            var alpha = a >= 0 ? Math.Clamp(values[src + a] * scale, 0f, 1f) : 1f;
            var rv = values[src + r] * scale;
            var gv = values[src + g] * scale;
            var bv = values[src + b] * scale;
            if (encoded)
            {
                rv = ColorTransfer.SrgbToLinear(rv);
                gv = ColorTransfer.SrgbToLinear(gv);
                bv = ColorTransfer.SrgbToLinear(bv);
            }

            target[dst] = Finite(rv) * alpha;
            target[dst + 1] = Finite(gv) * alpha;
            target[dst + 2] = Finite(bv) * alpha;
            target[dst + 3] = alpha;
        }

        return image.Depth <= 16 ? PixelConverter.Convert(result, PixelFormatKind.Rgba16Float) : result;

        static float Finite(float v) => float.IsFinite(v) ? v : 0f;
    }

    private static MagickImage FromIntegerFrame(ImageFrameBuffer frame, int depth)
    {
        var image = new MagickImage(MagickColors.Transparent, (uint)frame.Width, (uint)frame.Height);
        if (depth == 16 && frame.Format.BitsPerChannel() > 8)
        {
            // Floating-point pixels as well: through the 8-bit path a 16-bit file would hold 256 tones.
            var wide = frame.Format == PixelFormatKind.Rgba16Straight ? frame : PixelConverter.Convert(frame, PixelFormatKind.Rgba16Straight);
            image.ImportPixels(wide.Pixels, new PixelImportSettings((uint)frame.Width, (uint)frame.Height, StorageType.Short, PixelMapping.RGBA));
            return image;
        }

        var straight = frame.Format == PixelFormatKind.Bgra8Straight ? frame : PixelConverter.Convert(frame, PixelFormatKind.Bgra8Straight);
        image.ImportPixels(straight.Pixels, new PixelImportSettings((uint)frame.Width, (uint)frame.Height, StorageType.Char, PixelMapping.BGRA));
        return image;
    }

    private static MagickImage FromFloatFrame(ImageFrameBuffer frame)
    {
        var linear = frame.Format == PixelFormatKind.Rgba32Float ? frame : PixelConverter.Convert(frame, PixelFormatKind.Rgba32Float);
        var straight = new float[frame.Width * frame.Height * 4];
        var quantum = Quantum.Max;
        for (var y = 0; y < frame.Height; y++)
        {
            var row = MemoryMarshal.Cast<byte, float>(linear.GetRowReadOnly(y));
            var offset = y * frame.Width * 4;
            for (var p = 0; p < row.Length; p += 4)
            {
                // HDRI quantum samples: 1.0 maps to Quantum.Max and larger values are kept as they are.
                var alpha = Math.Clamp(row[p + 3], 0f, 1f);
                var inv = alpha > 0f ? quantum / alpha : 0f;
                straight[offset + p] = row[p] * inv;
                straight[offset + p + 1] = row[p + 1] * inv;
                straight[offset + p + 2] = row[p + 2] * inv;
                straight[offset + p + 3] = alpha * quantum;
            }
        }

        var image = new MagickImage(MagickColors.Transparent, (uint)frame.Width, (uint)frame.Height);
        image.ImportPixels(straight, new PixelImportSettings((uint)frame.Width, (uint)frame.Height, StorageType.Quantum, PixelMapping.RGBA));

        // Tag the samples as linear RGB without transforming them (the equivalent of "-set colorspace RGB").
        image.SetAttribute("colorspace", "RGB");
        return image;
    }

    private static MagickFormat? ToReadFormat(string formatId, string? extension) => formatId switch
    {
        WellKnownFormatIds.Tga => MagickFormat.Tga,
        WellKnownFormatIds.Ico => MagickFormat.Ico,
        WellKnownFormatIds.Dds => MagickFormat.Dds,
        WellKnownFormatIds.Raw => ToRawFormat(extension),
        _ => null,
    };

    private static MagickFormat ToRawFormat(string? extension)
    {
        var name = extension?.TrimStart('.');
        return !string.IsNullOrEmpty(name) && Enum.TryParse<MagickFormat>(name, ignoreCase: true, out var parsed) && parsed != MagickFormat.Raw
            ? parsed
            : MagickFormat.Dng;
    }

    private static MagickFormat ToWriteFormat(string formatId) => formatId switch
    {
        WellKnownFormatIds.Jpeg => MagickFormat.Jpeg,
        WellKnownFormatIds.Png => MagickFormat.Png,
        WellKnownFormatIds.Tiff => MagickFormat.Tiff,
        WellKnownFormatIds.Gif => MagickFormat.Gif,
        WellKnownFormatIds.Bmp => MagickFormat.Bmp,
        WellKnownFormatIds.Ico => MagickFormat.Ico,
        WellKnownFormatIds.Heic => MagickFormat.Heic,
        WellKnownFormatIds.WebP => MagickFormat.WebP,
        WellKnownFormatIds.Jpeg2000 => MagickFormat.Jp2,
        WellKnownFormatIds.OpenExr => MagickFormat.Exr,
        WellKnownFormatIds.RadianceHdr => MagickFormat.Hdr,
        WellKnownFormatIds.Psd => MagickFormat.Psd,
        WellKnownFormatIds.Tga => MagickFormat.Tga,
        WellKnownFormatIds.Dds => MagickFormat.Dds,
        _ => throw new NotSupportedException($"Magick.NET cannot encode the format '{formatId}'."),
    };
}
