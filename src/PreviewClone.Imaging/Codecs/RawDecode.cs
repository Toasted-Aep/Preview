using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Imaging.Codecs;

/// <summary>What a back end produced before the registry's orientation, alpha and HDR post-processing.</summary>
internal sealed class RawDecode
{
    /// <summary>Gets the frames as stored (not orientation-normalised).</summary>
    public required IReadOnlyList<ImageFrameBuffer> Frames { get; init; }

    /// <summary>Gets the back end that decoded the image.</summary>
    public required CodecBackend Backend { get; init; }

    /// <summary>Gets the orientation the decoder's metadata reported, if any.</summary>
    public ExifOrientation? ReportedOrientation { get; init; }

    /// <summary>Gets the embedded ICC profile bytes, if any.</summary>
    public byte[]? IccProfile { get; init; }

    /// <summary>Gets the colour space implied by non-ICC metadata (EXIF colour space, grayscale sources).</summary>
    public ColorSpaceKind? ImpliedColorSpace { get; init; }

    /// <summary>Gets a value indicating whether the source stores float/half/fixed-point (scene-referred) samples.</summary>
    public bool IsFloatSource { get; init; }

    /// <summary>Gets how often an animation plays (0 repeats forever).</summary>
    public int LoopCount { get; init; }

    /// <summary>Gets a value indicating whether a 16-bit frame was decoded with 8 bits, because it does not fit into memory with 16.</summary>
    public bool IsDepthReduced { get; init; }
}
