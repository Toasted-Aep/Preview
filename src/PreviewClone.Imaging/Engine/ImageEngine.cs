using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Pixels;

namespace PreviewClone.Imaging.Engine;

/// <summary>
/// The image <see cref="IDocumentEngine"/>: opens every decodable raster format (files, streams and clipboard bitmaps)
/// into a <see cref="PreviewDocument"/> with an <see cref="ImageDocState"/> payload, basic metadata and capabilities.
/// </summary>
public sealed class ImageEngine : IDocumentEngine
{
    /// <summary>The capabilities every image document has.</summary>
    public const DocumentCapabilities BaseCapabilities =
        DocumentCapabilities.Rotate | DocumentCapabilities.Flip | DocumentCapabilities.Crop | DocumentCapabilities.Resize
        | DocumentCapabilities.AdjustColor | DocumentCapabilities.Markup;

    private readonly IImageCodecRegistry _codecs;
    private readonly IOverlaySceneGraphFactory _overlayFactory;
    private readonly ILogger<ImageEngine> _logger;
    private readonly Lazy<IReadOnlyCollection<string>> _extensions;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="codecs">The codec registry.</param>
    /// <param name="overlayFactory">Creates the markup overlay of each document.</param>
    /// <param name="logger">The logger; a null logger when omitted.</param>
    public ImageEngine(IImageCodecRegistry codecs, IOverlaySceneGraphFactory overlayFactory, ILogger<ImageEngine>? logger = null)
    {
        _codecs = codecs ?? throw new ArgumentNullException(nameof(codecs));
        _overlayFactory = overlayFactory ?? throw new ArgumentNullException(nameof(overlayFactory));
        _logger = logger ?? NullLogger<ImageEngine>.Instance;
        _extensions = new Lazy<IReadOnlyCollection<string>>(
            () => _codecs.Formats.Where(f => f.CanDecode && f.Id != WellKnownFormatIds.Pdf)
                .SelectMany(f => f.Extensions)
                .Select(e => e.ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToArray(),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc />
    public DocumentKind Kind => DocumentKind.Image;

    /// <inheritdoc />
    public IReadOnlyCollection<string> SupportedExtensions => _extensions.Value;

    /// <inheritdoc />
    public bool CanOpen(string extension, ReadOnlySpan<byte> header)
    {
        if (!string.IsNullOrEmpty(extension) && _extensions.Value.Contains(extension.ToLowerInvariant()))
        {
            return true;
        }

        return _codecs.Sniff(header) is { CanDecode: true };
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The source is not a supported image.</exception>
    /// <exception cref="InvalidDataException">The image is corrupt.</exception>
    /// <exception cref="ImageTooLargeException">The image does not fit into memory.</exception>
    public async Task<PreviewDocument> OpenAsync(DocumentSource source, DocumentOpenOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        options ??= DocumentOpenOptions.Default;

        PreviewDocument document;
        switch (source)
        {
            case FileDocumentSource file:
                {
                    var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await using (stream.ConfigureAwait(false))
                    {
                        var decoded = await DecodeAsync(stream, Path.GetExtension(file.Path), ct).ConfigureAwait(false);
                        document = CreateDocument(decoded.Image, file.Path, decoded.EncodedBytes, decoded.HasGainMap);
                    }

                    break;
                }

            case StreamDocumentSource streamSource:
                {
                    var decoded = await DecodeAsync(streamSource.Stream, streamSource.Extension, ct).ConfigureAwait(false);
                    document = CreateDocument(decoded.Image, null, decoded.EncodedBytes, decoded.HasGainMap);
                    document.DisplayName = streamSource.DisplayName;
                    break;
                }

            case BitmapDocumentSource bitmap:
                document = CreateFromBitmap(bitmap.Bitmap);
                document.DisplayName = string.IsNullOrWhiteSpace(bitmap.NameHint) ? PreviewDocument.UntitledDisplayName : bitmap.NameHint;
                break;

            default:
                throw new NotSupportedException($"The image engine cannot open a {source.GetType().Name}.");
        }

        if (options.PersistenceOverride is { } persistence)
        {
            document.PersistenceMode = persistence;
        }

        _logger.LogDebug("Opened image {Name}: {Width}x{Height}, {Frames} frame(s).", document.DisplayName, document.GetPayload<ImageDocState>().PixelWidth, document.GetPayload<ImageDocState>().PixelHeight, document.GetPayload<ImageDocState>().Frames.Count);
        return document;
    }

    /// <summary>
    /// Creates an untitled document holding a copy of one frame of <paramref name="source"/> (the "extract single frame"
    /// command of the thumbnail sidebar). Source format, colour profile and resolution carry over.
    /// </summary>
    /// <param name="source">An image document.</param>
    /// <param name="frameIndex">The frame to extract.</param>
    /// <returns>The new document.</returns>
    public PreviewDocument CreateFrameDocument(PreviewDocument source, int frameIndex)
    {
        ArgumentNullException.ThrowIfNull(source);
        var state = Commands.ImageFrameExtraction.ExtractFrame(source.GetPayload<ImageDocState>(), frameIndex);
        var document = new PreviewDocument(state, null, _overlayFactory.Create(DocumentKind.Image));
        document.DisplayName = string.Create(CultureInfo.CurrentCulture, $"{Path.GetFileNameWithoutExtension(source.DisplayName)} (frame {frameIndex + 1})");
        document.Capabilities = ComputeCapabilities(state);
        document.Metadata = BuildMetadata(state, null, 0, false);
        return document;
    }

    /// <summary>Computes the capabilities of an image payload.</summary>
    /// <param name="state">The payload.</param>
    /// <returns>The capabilities (RemoveBackground is Milestone 3 and never set here).</returns>
    public static DocumentCapabilities ComputeCapabilities(ImageDocState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var capabilities = BaseCapabilities;
        if (state.IsMultiFrame)
        {
            capabilities |= DocumentCapabilities.MultiFrame;
        }

        if (state.IsHdrContent)
        {
            capabilities |= DocumentCapabilities.Hdr;
        }

        return capabilities;
    }

    private async Task<ImageDecodeResult> DecodeAsync(Stream stream, string? hint, CancellationToken ct)
    {
        if (_codecs is ImageCodecRegistry registry)
        {
            return await registry.DecodeDetailedAsync(stream, hint, ct).ConfigureAwait(false);
        }

        var length = stream.CanSeek ? stream.Length - stream.Position : 0;
        var image = await _codecs.DecodeAsync(stream, hint, ct).ConfigureAwait(false);
        return new ImageDecodeResult(image, CodecBackend.None, image.HasGainMap, length);
    }

    private PreviewDocument CreateDocument(DecodedImage image, string? filePath, long fileSize, bool hasGainMap)
    {
        if (image.Frames.Count == 0)
        {
            throw new InvalidDataException("The image contains no frames.");
        }

        var state = new ImageDocState(image.Frames)
        {
            SourceFormatId = image.Format.Id,
            SourceHasAlpha = image.HasAlpha,
            SourceProfile = image.Profile,
            IsHdrContent = image.IsHdr,
            PeakHeadroom = ClampHeadroom(image.PeakHeadroom),
            GainMap = image.GainMap,
            LoopCount = Math.Max(0, image.LoopCount),
            IsDepthReduced = image.IsDepthReduced,
            FileOnlyContent = image.FileOnlyContent,
        };

        var document = new PreviewDocument(state, filePath, _overlayFactory.Create(DocumentKind.Image))
        {
            Capabilities = ComputeCapabilities(state),
            Metadata = BuildMetadata(state, image, fileSize, hasGainMap),
        };
        return document;
    }

    /// <summary>
    /// Clamps a content peak headroom to what <see cref="ImageDocState.PeakHeadroom"/> accepts: at least 1, at most
    /// 2^<see cref="PreviewClone.Core.Color.GainMapMetadata.MaxLog2Headroom"/>; a non-finite measurement (malformed float pixels) counts as SDR.
    /// </summary>
    internal static double ClampHeadroom(double peak)
        => double.IsFinite(peak) ? Math.Clamp(peak, 1.0, Math.Pow(2.0, PreviewClone.Core.Color.GainMapMetadata.MaxLog2Headroom)) : 1.0;

    private PreviewDocument CreateFromBitmap(ImageFrameBuffer bitmap)
    {
        var frame = bitmap.Format == PixelFormatKind.Bgra8Straight || bitmap.Format == PixelFormatKind.Gray8
            ? PixelConverter.Convert(bitmap, PixelFormatKind.Bgra8Premultiplied)
            : bitmap.Clone();
        var isFloat = frame.Format.IsFloatingPoint();
        var peak = isFloat ? PixelAnalysis.MeasurePeak(frame) : 1.0;
        var state = new ImageDocState([frame])
        {
            // Clipboard images have no file format yet; they save as PNG, which keeps transparency.
            SourceFormatId = WellKnownFormatIds.Png,
            SourceHasAlpha = PixelAnalysis.HasTransparency(frame),
            SourceProfile = isFloat ? ColorProfileInfo.LinearScRgb : ColorProfileInfo.Srgb,
            IsHdrContent = isFloat && peak >= PixelAnalysis.HdrThreshold,
            PeakHeadroom = ClampHeadroom(peak),
        };

        return new PreviewDocument(state, null, _overlayFactory.Create(DocumentKind.Image))
        {
            Capabilities = ComputeCapabilities(state),
            Metadata = BuildMetadata(state, null, 0, false),
        };
    }

    private static DocumentMetadata BuildMetadata(ImageDocState state, DecodedImage? image, long fileSize, bool hasGainMap)
    {
        var metadata = new DocumentMetadata
        {
            PixelWidth = state.PixelWidth,
            PixelHeight = state.PixelHeight,
            PageCount = state.Frames.Count,
            FileSizeBytes = fileSize,
            ColorSpace = state.SourceProfile.Name,
        };

        var c = CultureInfo.InvariantCulture;
        void Add(string key, string display, string? value) => metadata.Entries.Add(new MetadataEntry(MetadataNamespace.General, key, display, value, false));

        Add("Format", "Kind", image?.Format.DisplayName ?? "Image");
        Add("Dimensions", "Dimensions", string.Create(c, $"{state.PixelWidth} × {state.PixelHeight}"));
        Add("Resolution", "Resolution", string.Create(c, $"{state.DpiX:0.##} × {state.DpiY:0.##} dpi"));
        Add("ColorModel", "Color Model", ColorModelName(state));
        Add("ColorProfile", "ColorSync Profile", state.SourceProfile.Name);
        Add("Alpha", "Alpha Channel", state.SourceHasAlpha ? "Yes" : "No");
        Add("DepthPerChannel", "Depth", state.IsDepthReduced
            ? "8 bits per channel (the file has 16, but it is too large to open with them)"
            : string.Create(c, $"{state.Frames[0].Format.BitsPerChannel()} bits per channel"));
        if (state.IsMultiFrame)
        {
            Add("FrameCount", "Frames", state.Frames.Count.ToString(c));
        }

        if (image is not null && image.OriginalOrientation != ExifOrientation.Normal)
        {
            Add("Orientation", "Orientation", string.Create(c, $"{(int)image.OriginalOrientation} ({image.OriginalOrientation})"));
        }

        if (state.IsHdrContent)
        {
            Add("HdrHeadroom", "HDR Headroom", string.Create(c, $"{state.PeakHeadroom:0.##}× SDR white"));
        }

        if (state.GainMap is { } gainMap)
        {
            var kind = gainMap.IsMultiChannel ? "RGB" : "grayscale";
            Add("GainMap", "HDR Gain Map", string.Create(c, $"Ultra HDR / ISO 21496-1, {gainMap.Map.Width} × {gainMap.Map.Height} {kind}, up to {gainMap.Metadata.HdrCapacityMaxLinear:0.##}× SDR white"));
        }
        else if (hasGainMap)
        {
            Add("GainMap", "HDR Gain Map", "Present (not decodable; shown as SDR)");
        }

        return metadata;
    }

    private static string ColorModelName(ImageDocState state) => state.SourceProfile.Kind switch
    {
        ColorSpaceKind.Gray => "Gray",
        ColorSpaceKind.Cmyk => "CMYK",
        ColorSpaceKind.LinearScRgb => "RGB (linear)",
        _ => "RGB",
    };
}
