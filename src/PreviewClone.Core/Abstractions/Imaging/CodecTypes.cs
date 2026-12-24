using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Imaging;

/// <summary>Which codec tier provides a format.</summary>
public enum CodecTier
{
    /// <summary>Built-in Windows Imaging Component codecs (shown by default in Export).</summary>
    Standard,

    /// <summary>Magick.NET extended codecs (Alt unlocks them in Export).</summary>
    Extended,
}

/// <summary>Describes one image format.</summary>
/// <param name="Id">The <see cref="WellKnownFormatIds"/> identifier.</param>
/// <param name="DisplayName">The display name.</param>
/// <param name="Extensions">The file extensions, lower-case with a leading dot; the first is the default.</param>
/// <param name="Tier">The codec tier.</param>
/// <param name="CanDecode">Whether files can be read.</param>
/// <param name="CanEncode">Whether files can be written.</param>
/// <param name="SupportsAlpha">Whether the format stores alpha.</param>
/// <param name="SupportsQuality">Whether the encoder has a quality/compression setting.</param>
/// <param name="SupportsMultiFrame">Whether the format stores several frames/pages.</param>
/// <param name="BitDepths">The bit depths per channel the encoder supports (e.g. 8, 16, 32).</param>
/// <param name="SupportsHdr">Whether the format stores HDR (extended-range) data.</param>
public sealed record ImageFormatDescriptor(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Extensions,
    CodecTier Tier,
    bool CanDecode,
    bool CanEncode,
    bool SupportsAlpha,
    bool SupportsQuality,
    bool SupportsMultiFrame,
    IReadOnlyList<int> BitDepths,
    bool SupportsHdr)
{
    /// <summary>Gets the default extension (the first of <see cref="Extensions"/>), or empty.</summary>
    public string DefaultExtension => Extensions.Count > 0 ? Extensions[0] : string.Empty;
}

/// <summary>The result of decoding an image.</summary>
/// <param name="Frames">The frames, already EXIF-orientation-normalised (GIF frames coalesced, TIFF pages unpacked).</param>
/// <param name="Format">The detected format.</param>
/// <param name="OriginalOrientation">The orientation tag the source carried (already applied to <paramref name="Frames"/>).</param>
/// <param name="HasAlpha">Whether the image has meaningful (non-opaque) alpha.</param>
/// <param name="IsHdr">Whether the image has extended-range content.</param>
/// <param name="PeakHeadroom">The peak linear value relative to SDR white (1 for SDR).</param>
/// <param name="Profile">The source colour profile.</param>
public sealed record DecodedImage(
    IReadOnlyList<ImageFrameBuffer> Frames,
    ImageFormatDescriptor Format,
    ExifOrientation OriginalOrientation,
    bool HasAlpha,
    bool IsHdr,
    double PeakHeadroom,
    ColorProfileInfo Profile)
{
    /// <summary>
    /// Gets a value indicating whether an HDR gain map was detected. It is also <see langword="true"/> whenever
    /// <see cref="GainMap"/> is set; a decoder may set it alone for a map it detected but cannot decode.
    /// </summary>
    public bool HasGainMap
    {
        get => field || GainMap is not null;
        init;
    }

    /// <summary>
    /// Gets the decoded gain map of the first frame (M2: Ultra HDR / ISO 21496-1), or <see langword="null"/>. The base frame
    /// stays SDR; <see cref="IsHdr"/> is set and <see cref="PeakHeadroom"/> is <see cref="GainMapMetadata.PeakHeadroom"/>.
    /// </summary>
    public GainMapImage? GainMap { get; init; }

    /// <summary>Gets how often an animation plays (animated GIF / WebP): 0 repeats forever, 1 plays once. Still images use 0.</summary>
    public int LoopCount { get; init; }

    /// <summary>
    /// Gets a value indicating whether the file holds 16 bits per channel but at least one frame was decoded with 8, because it
    /// does not fit into memory with 16 (<see cref="ImageBufferLimit"/>).
    /// </summary>
    public bool IsDepthReduced { get; init; }

    /// <summary>Gets the picture data that the file holds and the frames do not (layers, extra channels, an animation).</summary>
    public FileOnlyContent FileOnlyContent { get; init; }
}

/// <summary>Encoder options.</summary>
/// <param name="FormatId">The target <see cref="WellKnownFormatIds"/> identifier.</param>
/// <param name="Quality">The quality in [0, 1] for lossy formats.</param>
/// <param name="IncludeAlpha">Whether to keep the alpha channel when the format supports it.</param>
/// <param name="BitDepth">The bits per channel.</param>
/// <param name="DpiX">The horizontal resolution to record, or <see langword="null"/> to keep the frame's.</param>
/// <param name="DpiY">The vertical resolution to record, or <see langword="null"/> to keep the frame's.</param>
/// <param name="Profile">The colour profile to embed, or <see langword="null"/>.</param>
public sealed record ImageEncodeOptions(
    string FormatId,
    double Quality = 0.9,
    bool IncludeAlpha = true,
    int BitDepth = 8,
    double? DpiX = null,
    double? DpiY = null,
    ColorProfileInfo? Profile = null)
{
    /// <summary>Gets the quality clamped to [0, 1] (NaN becomes 0.9).</summary>
    public double Quality { get; init; } = double.IsNaN(Quality) ? 0.9 : Math.Clamp(Quality, 0.0, 1.0);

    /// <summary>
    /// Gets the gain map to write with the first frame (M2), or <see langword="null"/>. JPEG encoders write Ultra HDR (MPF
    /// secondary image + <c>hdrgm:</c> XMP), re-muxing <see cref="GainMapImage.EncodedMap"/> losslessly when available; other
    /// formats ignore it.
    /// </summary>
    public GainMapImage? GainMap { get; init; }

    /// <summary>Gets how often a written animation plays (GIF / WebP with several frames): 0 repeats forever, 1 plays once.</summary>
    public int LoopCount { get; init; }

    /// <summary>
    /// Gets a value indicating whether each frame keeps its own depth (Save): 8-bit frames are written with 8 bits even when
    /// <see cref="BitDepth"/> asks for 16 because another frame has them. Export leaves this off and writes the chosen depth.
    /// </summary>
    public bool KeepFrameDepth { get; init; }
}

/// <summary>Resampling filters.</summary>
public enum ResampleFilter
{
    /// <summary>Nearest neighbour.</summary>
    NearestNeighbor,

    /// <summary>Bilinear.</summary>
    Bilinear,

    /// <summary>Bicubic.</summary>
    Bicubic,

    /// <summary>Lanczos (highest quality, default for Adjust Size).</summary>
    Lanczos,
}

/// <summary>A flip axis.</summary>
public enum FlipAxis
{
    /// <summary>Mirror left-right.</summary>
    Horizontal,

    /// <summary>Mirror top-bottom.</summary>
    Vertical,
}

/// <summary>Decodes and encodes images (WIC standard tier + Magick.NET extended tier).</summary>
public interface IImageCodecRegistry
{
    /// <summary>Gets every known format.</summary>
    IReadOnlyList<ImageFormatDescriptor> Formats { get; }

    /// <summary>Returns the format claiming <paramref name="extension"/> (with or without a dot, any case), or <see langword="null"/>.</summary>
    /// <param name="extension">The extension.</param>
    /// <returns>The format.</returns>
    ImageFormatDescriptor? FindByExtension(string extension);

    /// <summary>Detects the format from leading bytes, or <see langword="null"/>.</summary>
    /// <param name="header">The leading bytes.</param>
    /// <returns>The format.</returns>
    ImageFormatDescriptor? Sniff(ReadOnlySpan<byte> header);

    /// <summary>Decodes all frames of an image.</summary>
    /// <param name="stream">The readable content.</param>
    /// <param name="formatHint">The expected format identifier, or <see langword="null"/> to sniff.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The decoded image.</returns>
    Task<DecodedImage> DecodeAsync(Stream stream, string? formatHint, CancellationToken ct);

    /// <summary>Encodes frames (several only for multi-frame formats).</summary>
    /// <param name="frames">The frames.</param>
    /// <param name="output">The writable output.</param>
    /// <param name="options">The encoder options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the image is written.</returns>
    Task EncodeAsync(IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions options, CancellationToken ct);
}

/// <summary>Pure pixel transforms; every method returns a new buffer and leaves the input untouched.</summary>
public interface IImageTransformService
{
    /// <summary>Crops to a pixel rectangle (clipped to the image).</summary>
    /// <param name="source">The source.</param>
    /// <param name="rect">The rectangle.</param>
    /// <returns>The cropped buffer.</returns>
    ImageFrameBuffer Crop(ImageFrameBuffer source, PixelRect rect);

    /// <summary>Rotates by quarter turns.</summary>
    /// <param name="source">The source.</param>
    /// <param name="quarterTurnsClockwise">The quarter turns (negative = counter-clockwise).</param>
    /// <returns>The rotated buffer.</returns>
    ImageFrameBuffer Rotate90(ImageFrameBuffer source, int quarterTurnsClockwise);

    /// <summary>Mirrors the image.</summary>
    /// <param name="source">The source.</param>
    /// <param name="axis">The axis.</param>
    /// <returns>The flipped buffer.</returns>
    ImageFrameBuffer Flip(ImageFrameBuffer source, FlipAxis axis);

    /// <summary>Resamples to a new size.</summary>
    /// <param name="source">The source.</param>
    /// <param name="width">The new width in pixels.</param>
    /// <param name="height">The new height in pixels.</param>
    /// <param name="filter">The filter.</param>
    /// <returns>The resized buffer.</returns>
    ImageFrameBuffer Resize(ImageFrameBuffer source, int width, int height, ResampleFilter filter);

    /// <summary>Converts to another pixel format.</summary>
    /// <param name="source">The source.</param>
    /// <param name="format">The target format.</param>
    /// <returns>The converted buffer.</returns>
    ImageFrameBuffer ConvertFormat(ImageFrameBuffer source, PixelFormatKind format);
}
