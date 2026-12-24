using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Rendering;

/// <summary>
/// A block of already rasterised overlay pixels (markup, handles) composited 1:1 onto the canvas before the Liquid Glass pass,
/// so the glass blurs and refracts it together with the page. The App uses it for the part of the overlay that lies under
/// the toolbar; the overlay layer above the canvas leaves that part out.
/// </summary>
/// <remarks>
/// <para>The layer is placed in <b>canvas pixels</b> (not view DIPs): the scene's viewport does not move or scale it. Overlay
/// layers are composited after every other layer, whatever their position in <see cref="CanvasScene.Layers"/>, in their
/// order; parts outside the canvas are clipped.</para>
/// <para>The blend is source-over with premultiplied sRGB-encoded source pixels. To match what the desktop compositor does
/// with an overlay surface above the canvas, it is evaluated in sRGB-encoded space on standard displays and in linear light
/// while the canvas is shown on an HDR display (<see cref="HdrPresentationState.IsHdrDisplay"/>), so there is no
/// visible seam where the overlay layer above the canvas takes over. Page values above SDR white keep their excess, attenuated
/// by the overlay's alpha.</para>
/// <para>Renderers that cannot composite it (<see cref="ICanvasRenderer.SupportsOverlayLayers"/> is <see langword="false"/>)
/// ignore the layer.</para>
/// </remarks>
/// <param name="Pixels">
/// The pixels (<see cref="PixelFormatKind.Bgra8Premultiplied"/>). Renderers may skip the upload when the same instance is
/// passed again, so create a new instance whenever the pixels change.
/// </param>
/// <param name="X">The canvas column of the first pixel column.</param>
/// <param name="Y">The canvas row of the first pixel row.</param>
public sealed record CanvasOverlayLayer(ImageFrameBuffer Pixels, int X, int Y) : CanvasLayer
{
    /// <summary>Gets the pixels.</summary>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The format is not <see cref="PixelFormatKind.Bgra8Premultiplied"/>.</exception>
    public ImageFrameBuffer Pixels { get; init; } = Validate(Pixels);

    private static ImageFrameBuffer Validate(ImageFrameBuffer pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels, nameof(Pixels));
        return pixels.Format == PixelFormatKind.Bgra8Premultiplied
            ? pixels
            : throw new ArgumentException($"Overlay pixels must be Bgra8Premultiplied, not {pixels.Format}.", nameof(Pixels));
    }
}
