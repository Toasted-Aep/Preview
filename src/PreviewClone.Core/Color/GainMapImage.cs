using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Color;

/// <summary>
/// A decoded gain map plus its metadata. <see cref="EncodedMap"/> and <see cref="EncodedMetadata"/> keep the original
/// bytes (the secondary JPEG and its XMP/ISO metadata) so Save can re-mux the map losslessly.
/// </summary>
/// <param name="Map">The map: Gray8 (one channel) or BGRA8 (three channels, alpha ignored) holding encoded values in [0, 1]
/// (code / 255), or a float format holding the values directly. It may be smaller than the base image; it is sampled
/// bilinearly at matching normalised positions (for a canvas tile, the tile's region of the full map).</param>
/// <param name="Metadata">The gain-map metadata.</param>
/// <param name="EncodedMap">The original encoded map bytes, or <see langword="null"/>.</param>
/// <param name="EncodedMetadata">The original encoded metadata bytes, or <see langword="null"/>.</param>
public sealed record GainMapImage(ImageFrameBuffer Map, GainMapMetadata Metadata, byte[]? EncodedMap = null, byte[]? EncodedMetadata = null)
{
    /// <summary>Gets the map pixels.</summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public ImageFrameBuffer Map { get; init; } = Map ?? throw new ArgumentNullException(nameof(Map));

    /// <summary>Gets the metadata.</summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public GainMapMetadata Metadata { get; init; } = Metadata ?? throw new ArgumentNullException(nameof(Metadata));

    /// <summary>Gets a value indicating whether the map has three independent channels.</summary>
    public bool IsMultiChannel => Map.Format != PixelFormatKind.Gray8;

    /// <summary>Gets a value indicating whether the original encoded bytes are available for lossless re-muxing.</summary>
    public bool CanRemux => EncodedMap is { Length: > 0 } && EncodedMetadata is { Length: > 0 };
}
