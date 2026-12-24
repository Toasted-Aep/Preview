using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Export.Internal;

namespace PreviewClone.Export;

/// <summary>Burns image markup into the frames that Save / Export write (SPEC §5: image markup rasterizes on save).</summary>
/// <remarks>
/// Markup colours are sRGB. On 8-bit frames the host rasterizer draws directly onto the pixels (the result matches the
/// SDR canvas). 16-bit integer frames blend the same way, but the markup is rasterized onto a transparent 8-bit layer
/// first (<see cref="SixteenBitPixels.CompositeOver"/>), so pixels it does not cover keep all 16 bits. On HDR frames (<see cref="PixelFormatKind.Rgba16Float"/> / <see cref="PixelFormatKind.Rgba32Float"/>,
/// linear scRGB) the markup is rasterized onto a transparent 8-bit layer instead, then each covered pixel is
/// linearised (un-premultiply, sRGB → linear) and composited source-over in linear light by
/// <see cref="LinearMarkupCompositor"/>, so a markup colour lands at its SDR value and uncovered HDR highlights keep
/// their extended range.
/// </remarks>
internal static class OverlayComposite
{
    /// <summary>
    /// Returns <paramref name="frames"/> with each frame's markup drawn on top. A frame's overlay page index is its
    /// position in <see cref="ImageDocState.Frames"/>. Without a rasterizer, or without markup, the frames are returned
    /// unchanged; the document is never modified.
    /// </summary>
    /// <param name="rasterizer">The host's rasterizer, or <see langword="null"/>.</param>
    /// <param name="document">The image document.</param>
    /// <param name="image">The image payload that owns <paramref name="frames"/>.</param>
    /// <param name="frames">The frames about to be written (all frames or a selection of them).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The frames to write.</returns>
    public static async Task<IReadOnlyList<ImageFrameBuffer>> ApplyAsync(
        IOverlayRasterizer? rasterizer,
        PreviewDocument document,
        ImageDocState image,
        IReadOnlyList<ImageFrameBuffer> frames,
        CancellationToken ct)
    {
        if (rasterizer is null)
        {
            return frames;
        }

        var result = new ImageFrameBuffer[frames.Count];
        for (var i = 0; i < frames.Count; i++)
        {
            result[i] = await ApplyAsync(rasterizer, document, IndexOf(image, frames[i]), frames[i], ct).ConfigureAwait(true);
        }

        return result;
    }

    /// <summary>Burns the markup of overlay page <paramref name="frameIndex"/> into <paramref name="frame"/>.</summary>
    /// <param name="rasterizer">The host's rasterizer, or <see langword="null"/>.</param>
    /// <param name="document">The image document.</param>
    /// <param name="frameIndex">The overlay page index, or a negative value when the frame is not one of the document's.</param>
    /// <param name="frame">The pixels to draw on (possibly already adjusted).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The composited frame, or <paramref name="frame"/> when nothing is drawn.</returns>
    public static async Task<ImageFrameBuffer> ApplyAsync(IOverlayRasterizer? rasterizer, PreviewDocument document, int frameIndex, ImageFrameBuffer frame, CancellationToken ct)
    {
        if (rasterizer is null || frameIndex < 0 || !rasterizer.HasMarkup(document, frameIndex))
        {
            return frame;
        }

        if (!frame.Format.IsFloatingPoint() && !frame.Format.IsInteger16())
        {
            return await rasterizer.RasterizeAsync(document, frameIndex, frame, ct).ConfigureAwait(true);
        }

        var layer = ImageFrameBuffer.Create(frame.Width, frame.Height, PixelFormatKind.Bgra8Premultiplied, frame.DpiX, frame.DpiY);
        var drawn = await rasterizer.RasterizeAsync(document, frameIndex, layer, ct).ConfigureAwait(true);
        if (ReferenceEquals(drawn, layer) && LinearMarkupCompositor.IsFullyTransparent(layer))
        {
            return frame;
        }

        return await Task.Run(
            () => frame.Format.IsInteger16() ? SixteenBitPixels.CompositeOver(frame, drawn) : LinearMarkupCompositor.Composite(frame, drawn),
            ct).ConfigureAwait(true);
    }

    /// <summary>Returns the position of <paramref name="frame"/> in the image's frames (by reference), or -1.</summary>
    /// <param name="image">The image payload.</param>
    /// <param name="frame">The frame.</param>
    /// <returns>The index, or -1.</returns>
    public static int IndexOf(ImageDocState image, ImageFrameBuffer frame)
    {
        for (var i = 0; i < image.Frames.Count; i++)
        {
            if (ReferenceEquals(image.Frames[i], frame))
            {
                return i;
            }
        }

        return -1;
    }
}
