using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Codecs.GainMaps;
using PreviewClone.Imaging.Metadata;
using PreviewClone.Imaging.Pixels;
using PreviewClone.Imaging.Transforms;

namespace PreviewClone.Imaging.Codecs;

/// <summary>
/// The image codec registry: WIC for the formats Windows decodes and encodes natively (JPEG, PNG, TIFF, BMP, ICO, HEIF,
/// WebP and JPEG XR where the codec is installed) and Magick.NET for everything else and as the decode fallback.
/// Decoded frames are orientation-normalised (EXIF), premultiplied, BGRA8 for SDR sources and linear float for
/// HDR/float sources with values above 1.0 preserved.
/// </summary>
/// <remarks>
/// Thread-safe. Decoding and encoding run on the thread pool; see <see cref="WicFactory"/> for the WIC threading
/// model. Which WIC codecs exist (HEIF and WebP need Store extensions) is probed once, the first time
/// <see cref="Formats"/> is read or a codec is needed.
/// </remarks>
public sealed class ImageCodecRegistry : IImageCodecRegistry, IDisposable
{
    private readonly WicFactory _wic = new();
    private readonly ILogger<ImageCodecRegistry> _logger;
    private readonly Lazy<IReadOnlyList<ImageFormatDescriptor>> _formats;
    private readonly Dictionary<string, ImageFormatDescriptor> _baseById;
    private readonly Dictionary<string, ImageFormatDescriptor> _baseByExtension;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="logger">The logger; a null logger when omitted.</param>
    public ImageCodecRegistry(ILogger<ImageCodecRegistry>? logger = null)
    {
        _logger = logger ?? NullLogger<ImageCodecRegistry>.Instance;
        _baseById = FormatCatalog.BaseDescriptors.ToDictionary(d => d.Id, StringComparer.Ordinal);
        _baseByExtension = new Dictionary<string, ImageFormatDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in FormatCatalog.BaseDescriptors)
        {
            foreach (var extension in descriptor.Extensions)
            {
                _baseByExtension.TryAdd(extension, descriptor);
            }
        }

        _formats = new Lazy<IReadOnlyList<ImageFormatDescriptor>>(ProbeFormats, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc />
    /// <remarks>Ordered standard tier first; <see cref="ImageFormatDescriptor.CanDecode"/> and
    /// <see cref="ImageFormatDescriptor.CanEncode"/> reflect the codecs installed on this machine.</remarks>
    public IReadOnlyList<ImageFormatDescriptor> Formats => _formats.Value;

    /// <summary>Gets the descriptor for a <see cref="WellKnownFormatIds"/> value.</summary>
    /// <param name="formatId">The format identifier.</param>
    /// <returns>The descriptor, or <see langword="null"/> for unknown identifiers (including PDF).</returns>
    public ImageFormatDescriptor? FindById(string formatId)
    {
        ArgumentNullException.ThrowIfNull(formatId);
        return Formats.FirstOrDefault(f => string.Equals(f.Id, formatId, StringComparison.Ordinal));
    }

    /// <inheritdoc />
    public ImageFormatDescriptor? FindByExtension(string extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        var normalized = NormalizeExtension(extension);
        return _baseByExtension.TryGetValue(normalized, out var descriptor) ? FindById(descriptor.Id) : null;
    }

    /// <inheritdoc />
    public ImageFormatDescriptor? Sniff(ReadOnlySpan<byte> header)
        => FormatSniffer.Sniff(header) is { } id ? FindById(id) : null;

    /// <summary>
    /// Resolves the format of a file from its leading bytes and an optional hint (an extension or a
    /// <see cref="WellKnownFormatIds"/> value). Content wins, except that a camera RAW extension beats a TIFF signature
    /// (most RAW formats are TIFF containers) and a strong hint beats the weak TGA heuristic.
    /// </summary>
    /// <param name="header">The leading bytes.</param>
    /// <param name="formatHint">The hint, or <see langword="null"/>.</param>
    /// <returns>The descriptor, or <see langword="null"/> when the format is unknown.</returns>
    public ImageFormatDescriptor? ResolveFormat(ReadOnlySpan<byte> header, string? formatHint)
    {
        var sniffed = Sniff(header);
        var hinted = ResolveHint(formatHint);
        if (hinted is not null && (sniffed is null
            || (hinted.Id == WellKnownFormatIds.Raw && sniffed.Id == WellKnownFormatIds.Tiff)
            || (sniffed.Id == WellKnownFormatIds.Tga && hinted.Id != WellKnownFormatIds.Tga)))
        {
            return hinted;
        }

        return sniffed;
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The format is unknown or cannot be decoded on this machine.</exception>
    /// <exception cref="InvalidDataException">The data is corrupt or no installed codec could decode it.</exception>
    /// <exception cref="ImageTooLargeException">The picture does not fit into memory, not even with 8 bits per channel.</exception>
    public async Task<DecodedImage> DecodeAsync(Stream stream, string? formatHint, CancellationToken ct)
        => (await DecodeDetailedAsync(stream, formatHint, ct).ConfigureAwait(false)).Image;

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The format is unknown or cannot be encoded on this machine.</exception>
    /// <exception cref="ImageTooLargeException">There is not enough memory to write the picture.</exception>
    public async Task EncodeAsync(IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(options);
        if (frames.Count == 0 || frames.Any(f => f is null))
        {
            throw new ArgumentException("At least one non-null frame is required.", nameof(frames));
        }

        if (!output.CanWrite)
        {
            throw new ArgumentException("The output stream must be writable.", nameof(output));
        }

        var descriptor = FindById(options.FormatId) ?? throw new NotSupportedException($"The image format '{options.FormatId}' is not supported.");
        if (!descriptor.CanEncode)
        {
            throw new NotSupportedException($"{descriptor.DisplayName} images cannot be written on this machine.");
        }

        try
        {
            if (output.CanSeek)
            {
                await Task.Run(() => EncodeCore(frames, output, options, descriptor, ct), ct).ConfigureAwait(false);
                return;
            }

            using var buffer = new MemoryStream();
            await Task.Run(() => EncodeCore(frames, buffer, options, descriptor, ct), ct).ConfigureAwait(false);
            buffer.Position = 0;
            await buffer.CopyToAsync(output, ct).ConfigureAwait(false);
        }
        catch (OutOfMemoryException ex)
        {
            throw ImageTooLargeException.NotEnoughMemory(ex);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _wic.Dispose();

    /// <summary>Decodes and also reports facts that <see cref="DecodedImage"/> has no room for.</summary>
    internal async Task<ImageDecodeResult> DecodeDetailedAsync(Stream stream, string? formatHint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        try
        {
            var data = await ReadAllAsync(stream, ct).ConfigureAwait(false);
            return await Task.Run(() => DecodeBytes(data, formatHint, ct), ct).ConfigureAwait(false);
        }
        catch (OutOfMemoryException ex)
        {
            throw ImageTooLargeException.NotEnoughMemory(ex);
        }
    }

    /// <summary>Returns whether WIC decodes <paramref name="formatId"/> on this machine.</summary>
    internal bool HasWicDecoder(string formatId)
        => FormatCatalog.GetWicContainer(formatId) is { } container && _wic.HasDecoder(container);

    /// <summary>Returns whether WIC encodes <paramref name="formatId"/> on this machine.</summary>
    internal bool HasWicEncoder(string formatId)
        => FormatCatalog.GetWicContainer(formatId) is { } container && _wic.HasEncoder(container);

    /// <summary>Decodes file bytes synchronously (call on a worker thread).</summary>
    internal ImageDecodeResult DecodeBytes(byte[] data, string? formatHint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        var descriptor = ResolveFormat(data.AsSpan(0, Math.Min(data.Length, FormatSniffer.HeaderLength)), formatHint)
            ?? throw new NotSupportedException("The file is not in a supported image format.");
        if (!descriptor.CanDecode)
        {
            throw new NotSupportedException($"{descriptor.DisplayName} images cannot be read on this machine.");
        }

        var raw = DecodeWithBackends(data, descriptor, ExtensionOf(formatHint), ct);
        var stored = FormatCatalog.CarriesExifOrientation(descriptor.Id)
            ? ExifOrientationReader.TryRead(data) ?? raw.ReportedOrientation ?? ExifOrientation.Normal
            : ExifOrientation.Normal;

        IReadOnlyList<ImageFrameBuffer> frames = raw.Frames;
        if (descriptor.Id == WellKnownFormatIds.Dds && FileContentInspector.DdsMipLevels(data) is > 1 and var levels && frames.Count % levels == 0)
        {
            // WIC returns every smaller copy of a texture as a frame of its own. They are no pictures, and the encoder makes them again.
            frames = frames.Where((_, i) => i % levels == 0).ToArray();
        }

        if (stored.RequiresTransform() && !FormatCatalog.DecoderAppliesOrientation(descriptor.Id))
        {
            var transforms = new ImageTransformService();
            frames = frames.Select(f => transforms.NormalizeOrientation(f, stored)).ToArray();
        }

        if (descriptor.Id == WellKnownFormatIds.Ico)
        {
            // Every icon size is a frame, largest first (stable for equal sizes, e.g. different bit depths).
            frames = frames.OrderByDescending(f => (long)f.Width * f.Height).ToArray();
        }

        var hasAlpha = frames.Any(PixelAnalysis.HasTransparency);
        var peak = raw.IsFloatSource ? frames.Max(PixelAnalysis.MeasurePeak) : 1.0;
        var isHdr = raw.IsFloatSource && peak >= PixelAnalysis.HdrThreshold;
        var profile = raw.IccProfile is { } icc
            ? IccProfileInfoReader.Create(icc)
            : raw.IsFloatSource ? ColorProfileInfo.LinearScRgb
            : raw.ImpliedColorSpace switch
            {
                ColorSpaceKind.Gray => ColorProfileInfo.Gray,
                ColorSpaceKind.AdobeRgb => new ColorProfileInfo("Adobe RGB (1998)", ColorSpaceKind.AdobeRgb, null),
                ColorSpaceKind.Cmyk => new ColorProfileInfo("Generic CMYK", ColorSpaceKind.Cmyk, null),
                _ => ColorProfileInfo.Srgb,
            };

        var hasGainMap = descriptor.Id is WellKnownFormatIds.Jpeg or WellKnownFormatIds.Heic or WellKnownFormatIds.Png
            && GainMapDetector.ContainsGainMap(data);
        var gainMap = hasGainMap ? ReadGainMap(data, descriptor, stored, ct) : null;
        if (gainMap is not null)
        {
            // The base frame stays SDR (BGRA8); the renderer applies the map at the current display headroom.
            isHdr = true;
            peak = Math.Max(1.0, gainMap.Metadata.PeakHeadroom);
        }

        var fileOnly = FileContentInspector.Inspect(data, descriptor.Id, frames.Count, gainMap is not null);
        if (hasGainMap && gainMap is null && descriptor.Id != WellKnownFormatIds.Jpeg)
        {
            // The gain map cannot be read, so a save would drop the HDR rendition. (A JPEG is judged by the pictures that are really
            // there: a copy without the map can still have the note about it.)
            fileOnly |= FileOnlyContent.ExtraPictures;
        }

        var image = new DecodedImage(frames, descriptor, stored, hasAlpha, isHdr, Engine.ImageEngine.ClampHeadroom(peak), profile) { HasGainMap = hasGainMap, GainMap = gainMap, LoopCount = raw.LoopCount, IsDepthReduced = raw.IsDepthReduced, FileOnlyContent = fileOnly };
        return new ImageDecodeResult(image, raw.Backend, hasGainMap, data.LongLength);
    }

    /// <summary>
    /// Decodes the gain map of an Ultra HDR / ISO 21496-1 JPEG, oriented like the base frame. Apple HEIC gain maps are
    /// detected only: neither the WIC HEIF decoder nor Magick.NET (libheif; <c>HeicReadDefines</c> offers just the primary
    /// and depth images) exposes auxiliary images. Failures are logged and the SDR base image is shown.
    /// </summary>
    private GainMapImage? ReadGainMap(byte[] data, ImageFormatDescriptor descriptor, ExifOrientation stored, CancellationToken ct)
    {
        if (descriptor.Id != WellKnownFormatIds.Jpeg)
        {
            _logger.LogInformation(
                "{Format} image carries an HDR gain map that cannot be decoded on this machine (no decoder exposes the auxiliary image); showing the SDR base image.",
                descriptor.DisplayName);
            return null;
        }

        UltraHdrReadResult result;
        try
        {
            result = UltraHdrJpeg.Read(data, _wic, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The JPEG gain map could not be read; showing the SDR base image.");
            return null;
        }

        if (result.GainMap is not { } gainMap)
        {
            if (result.Failure is { } failure)
            {
                _logger.LogWarning("The JPEG advertises an HDR gain map that cannot be used ({Reason}); showing the SDR base image.", failure);
            }

            return null;
        }

        _logger.LogDebug(
            "Decoded a {Width}x{Height} {Kind} gain map (HDR capacity {Min:0.##}-{Max:0.##} stops).",
            gainMap.Map.Width, gainMap.Map.Height, gainMap.IsMultiChannel ? "RGB" : "grayscale", gainMap.Metadata.HdrCapacityMin, gainMap.Metadata.HdrCapacityMax);
        if (!stored.RequiresTransform())
        {
            return gainMap;
        }

        // The stored map is aligned with the stored (unrotated) base pixels; the encoded bytes no longer match the
        // upright image, so Save encodes the oriented map instead of re-muxing.
        return gainMap with { Map = new ImageTransformService().NormalizeOrientation(gainMap.Map, stored), EncodedMap = null };
    }

    private RawDecode DecodeWithBackends(byte[] data, ImageFormatDescriptor descriptor, string? extension, CancellationToken ct)
    {
        // Animated WebP goes to Magick.NET first so that frames are coalesced like GIF frames, and TIFF files with 16-bit floating
        // point because Windows takes their samples for integers.
        var wicFirst = FormatCatalog.PrefersWicDecode(descriptor.Id)
            && !(descriptor.Id == WellKnownFormatIds.WebP && Animation.WebPAnimationReader.IsAnimated(data))
            && !(descriptor.Id == WellKnownFormatIds.Tiff && FileContentInspector.IsHalfFloatTiff(data));
        var wicUsable = HasWicDecoder(descriptor.Id) && descriptor.Id != WellKnownFormatIds.Raw;
        var magickUsable = FormatCatalog.MagickCanDecode(descriptor.Id);
        Exception? firstError = null;

        foreach (var backend in wicFirst ? new[] { CodecBackend.Wic, CodecBackend.Magick } : [CodecBackend.Magick, CodecBackend.Wic])
        {
            if ((backend == CodecBackend.Wic && !wicUsable) || (backend == CodecBackend.Magick && !magickUsable))
            {
                continue;
            }

            try
            {
                return backend == CodecBackend.Wic
                    ? WicCodec.Decode(_wic, data, ct)
                    : MagickCodec.Decode(data, descriptor.Id, extension, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException and not ImageTooLargeException)
            {
                // (The other back end needs more memory for the same picture, so it is not tried for one that is too large.)
                _logger.LogDebug(ex, "{Backend} could not decode the {Format} image.", backend, descriptor.DisplayName);
                firstError ??= ex;
            }
        }

        throw new InvalidDataException($"The {descriptor.DisplayName} image could not be decoded.", firstError);
    }

    private void EncodeCore(IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions options, ImageFormatDescriptor descriptor, CancellationToken ct)
    {
        if (options.GainMap is { } gainMap && descriptor.Id == WellKnownFormatIds.Jpeg)
        {
            EncodeUltraHdr(frames, output, options, descriptor, gainMap, ct);
            return;
        }

        // The TIFF encoder of Windows has no floating-point samples: it would clip an HDR picture at white and store integers.
        var needsMagick = descriptor.Id == WellKnownFormatIds.Tiff && frames.All(f => EncodePreparation.WritesFloat(f, options, descriptor));
        var start = output.Position;
        if (!needsMagick && FormatCatalog.PrefersWicEncode(descriptor.Id) && HasWicEncoder(descriptor.Id))
        {
            try
            {
                WicCodec.Encode(_wic, frames, output, options, descriptor, ct);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException and not ImageTooLargeException && FormatCatalog.MagickCanEncode(descriptor.Id))
            {
                _logger.LogDebug(ex, "WIC could not encode {Format}; falling back to Magick.NET.", descriptor.DisplayName);
                output.Position = start;
                output.SetLength(start);
            }
        }

        if (!FormatCatalog.MagickCanEncode(descriptor.Id))
        {
            throw new NotSupportedException($"{descriptor.DisplayName} images cannot be written on this machine.");
        }

        MagickCodec.Encode(frames, output, options, descriptor, ct);
    }

    /// <summary>Encodes the SDR base JPEG, then re-muxes it with the gain map as Ultra HDR.</summary>
    private void EncodeUltraHdr(IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions options, ImageFormatDescriptor descriptor, GainMapImage gainMap, CancellationToken ct)
    {
        using var baseJpeg = new MemoryStream();
        EncodeCore(frames, baseJpeg, options with { GainMap = null }, descriptor, ct);
        ct.ThrowIfCancellationRequested();
        byte[] bytes;
        try
        {
            bytes = UltraHdrJpeg.Write(baseJpeg.GetBuffer().AsSpan(0, (int)baseJpeg.Length), gainMap, _wic);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The HDR gain map could not be written; saving the SDR JPEG only.");
            bytes = baseJpeg.ToArray();
        }

        output.Write(bytes);
    }

    private IReadOnlyList<ImageFormatDescriptor> ProbeFormats()
    {
        var result = new List<ImageFormatDescriptor>(FormatCatalog.BaseDescriptors.Count);
        foreach (var d in FormatCatalog.BaseDescriptors)
        {
            var wicDecode = HasWicDecoder(d.Id) && d.Id != WellKnownFormatIds.Raw;
            var wicEncode = FormatCatalog.PrefersWicEncode(d.Id) && HasWicEncoder(d.Id);
            var canDecode = d.CanDecode && (wicDecode || FormatCatalog.MagickCanDecode(d.Id));
            var canEncode = d.CanEncode && (wicEncode || FormatCatalog.MagickCanEncode(d.Id)) && ProbeEncoder(d);
            result.Add(d with { CanDecode = canDecode, CanEncode = canEncode });
        }

        if (!_wic.IsAvailable)
        {
            _logger.LogWarning(_wic.CreationError, "Windows Imaging Component is unavailable; using Magick.NET for every format.");
        }

        return result;
    }

    private bool ProbeEncoder(ImageFormatDescriptor descriptor)
    {
        // HEIF needs an HEVC encoder: the WIC HEIF codec can be registered while the HEVC extension is missing, and
        // the bundled libheif may lack one too. The other writers are built in and need no trial encode.
        if (descriptor.Id != WellKnownFormatIds.Heic)
        {
            return true;
        }

        try
        {
            using var sink = new CountingStream();
            var probe = ImageFrameBuffer.CreateFilled(16, 16, 40, 80, 160, 255);
            EncodeCore([probe], sink, new ImageEncodeOptions(descriptor.Id), descriptor, CancellationToken.None);
            return sink.Length > 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Magick.NET cannot encode {Format} on this machine.", descriptor.DisplayName);
            return false;
        }
    }

    private ImageFormatDescriptor? ResolveHint(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint))
        {
            return null;
        }

        if (_baseById.ContainsKey(hint))
        {
            return FindById(hint);
        }

        var extension = ExtensionOf(hint);
        return extension is null ? null : FindByExtension(extension);
    }

    private static string? ExtensionOf(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint) || WellKnownFormatIds.IsWellKnown(hint))
        {
            return null;
        }

        var extension = Path.GetExtension(hint);
        return string.IsNullOrEmpty(extension) ? NormalizeExtension(hint) : extension.ToLowerInvariant();
    }

    private static string NormalizeExtension(string extension)
    {
        var trimmed = extension.Trim();
        return (trimmed.StartsWith('.') ? trimmed : "." + trimmed).ToLowerInvariant();
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken ct)
    {
        if (stream is MemoryStream memory && memory.TryGetBuffer(out var segment) && memory.Position == 0 && segment.Offset == 0 && segment.Count == segment.Array!.Length)
        {
            return segment.Array;
        }

        using var copy = stream.CanSeek ? new MemoryStream((int)Math.Clamp(stream.Length - stream.Position, 0, int.MaxValue)) : new MemoryStream();
        await stream.CopyToAsync(copy, ct).ConfigureAwait(false);
        return copy.Length == copy.Capacity ? copy.GetBuffer() : copy.ToArray();
    }
}

/// <summary>A decode result plus facts <see cref="DecodedImage"/> cannot carry.</summary>
/// <param name="Image">The decoded image.</param>
/// <param name="Backend">The back end that decoded it.</param>
/// <param name="HasGainMap">Whether an HDR gain map was detected (decoded into <see cref="DecodedImage.GainMap"/> when possible).</param>
/// <param name="EncodedBytes">The size of the encoded source in bytes.</param>
internal sealed record ImageDecodeResult(DecodedImage Image, CodecBackend Backend, bool HasGainMap, long EncodedBytes);
