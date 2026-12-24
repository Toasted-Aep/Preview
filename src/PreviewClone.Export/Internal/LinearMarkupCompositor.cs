using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Export.Internal;

/// <summary>
/// Composites an 8-bit sRGB markup layer over a linear float (HDR) frame (Save / Export burn-in). The colour science lives
/// in Core's <see cref="LinearMarkupBlend"/> (shared with the App's rasterizer and thumbnails): every covered pixel's
/// markup colour is un-premultiplied, converted with the exact sRGB transfer function to SDR-white-referenced linear scRGB
/// and blended source-over; uncovered pixels are copied bit for bit, so values above 1.0 survive.
/// </summary>
internal static class LinearMarkupCompositor
{
    /// <summary>Returns whether every pixel of an 8-bit layer is fully transparent.</summary>
    /// <param name="layer">The BGRA8 layer.</param>
    /// <returns><see langword="true"/> when no alpha byte is non-zero.</returns>
    public static bool IsFullyTransparent(ImageFrameBuffer layer) => LinearMarkupBlend.IsFullyTransparent(layer);

    /// <summary>Composites <paramref name="markup"/> over <paramref name="hdrBase"/> in linear light.</summary>
    /// <param name="hdrBase">The float frame (<see cref="PixelFormatKind.Rgba16Float"/> or <see cref="PixelFormatKind.Rgba32Float"/>).</param>
    /// <param name="markup">The markup layer (<see cref="PixelFormatKind.Bgra8Premultiplied"/> or <see cref="PixelFormatKind.Bgra8Straight"/>), same size.</param>
    /// <returns>A new frame in the base's format; when the rasterizer already returned a float frame it is returned as is.</returns>
    /// <exception cref="ArgumentException">The formats or sizes do not match the contract.</exception>
    public static ImageFrameBuffer Composite(ImageFrameBuffer hdrBase, ImageFrameBuffer markup)
    {
        ArgumentNullException.ThrowIfNull(hdrBase);
        ArgumentNullException.ThrowIfNull(markup);
        if (!hdrBase.Format.IsFloatingPoint())
        {
            throw new ArgumentException("The base frame must be a float (linear scRGB) frame.", nameof(hdrBase));
        }

        // The rasterizer composited in float itself (and linearised, see IOverlayRasterizer); nothing left to do.
        return markup.Format.IsFloatingPoint() ? markup : LinearMarkupBlend.CompositeOver(hdrBase, markup);
    }
}
