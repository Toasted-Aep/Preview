using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Export.Internal;

/// <summary>The pixels Save / Export write for an image document, and the gain map that travels with them.</summary>
/// <param name="Frames">The frames to encode (adjusted, HDR-baked where needed, markup burned in).</param>
/// <param name="GainMap">The gain map to pass through <see cref="ImageEncodeOptions.GainMap"/>, or <see langword="null"/>.</param>
/// <param name="Hdr">How the written file keeps the HDR content.</param>
internal sealed record ImageRendition(IReadOnlyList<ImageFrameBuffer> Frames, GainMapImage? GainMap, ExportHdrSupport Hdr);

/// <summary>
/// Builds the written rendition of an image document: per frame, the Adjust Color stack is baked through
/// <see cref="IImageAdjustmentProcessor"/> (with the gain map at its peak headroom when the target stores float pixels,
/// see <see cref="HdrExportPolicy"/>), then the markup is burned in (<see cref="OverlayComposite"/>) and the gain map that
/// travels with the first frame is made neutral under it (<see cref="GainMapMarkup"/>). The document is never modified. Call from the document's (UI) context: the overlay and the payload are read there.
/// </summary>
/// <param name="processor">The adjustment processor (GPU, or the CPU reference fallback).</param>
/// <param name="rasterizer">The host's markup rasterizer, or <see langword="null"/>.</param>
internal sealed class ImageRenditionBuilder(IImageAdjustmentProcessor processor, IOverlayRasterizer? rasterizer)
{
    /// <summary>Builds the rendition.</summary>
    /// <param name="document">The image document.</param>
    /// <param name="image">Its payload.</param>
    /// <param name="frames">The document frames to write (references into <see cref="ImageDocState.Frames"/>).</param>
    /// <param name="format">The raster target, or <see langword="null"/> for a non-HDR target such as PDF.</param>
    /// <param name="bitDepth">The requested bits per channel (Export), or <see langword="null"/> for Save.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The rendition.</returns>
    public async Task<ImageRendition> BuildAsync(
        PreviewDocument document,
        ImageDocState image,
        IReadOnlyList<ImageFrameBuffer> frames,
        ImageFormatDescriptor? format,
        int? bitDepth,
        CancellationToken ct)
    {
        // Snapshot the observable state before the first await.
        var stack = image.Adjustments;
        var gainMap = HdrExportPolicy.IsGainMapUsable(image) ? image.GainMap : null;
        var hdr = format is not null
            ? HdrExportPolicy.Resolve(image, format, bitDepth)
            : HdrExportPolicy.HasHdrContent(image) ? ExportHdrSupport.SdrOnly : ExportHdrSupport.NotApplicable;
        var indices = frames.Select(f => OverlayComposite.IndexOf(image, f)).ToArray();
        var writesEightBits = format is null || (bitDepth is { } bits ? ImagePixels.ResolveBitDepth(format.BitDepths, bits) : format.BitDepths.DefaultIfEmpty(8).Max()) <= 8;

        var output = new ImageFrameBuffer[frames.Count];
        var writesFirstFrame = false;
        var encodeMap = hdr == ExportHdrSupport.GainMap ? gainMap : null;
        for (var i = 0; i < frames.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var isFirst = indices[i] == 0;
            writesFirstFrame |= isFirst;
            var bakeMap = hdr == ExportHdrSupport.FloatPixels && isFirst ? gainMap : null;
            var pixels = frames[i];
            if (writesEightBits && pixels.Format.IsInteger16() && !ImageBufferLimit.Fits(pixels.Width, pixels.Height, PixelFormatKind.Rgba16Straight))
            {
                // A gray 16-bit picture whose adjusted or marked-up colours do not fit into memory with 16 bits. The file gets 8
                // anyway, so they are calculated with 8 (otherwise the rounding comes last).
                var wide = pixels;
                pixels = await Task.Run(() => SixteenBitPixels.ToEightBit(wide), ct).ConfigureAwait(true);
            }

            if (!stack.IsIdentity || bakeMap is not null)
            {
                var headroom = bakeMap is null ? 1.0 : HdrExportPolicy.BakeHeadroom(bakeMap);
                pixels = await processor.ApplyAsync(pixels, stack, bakeMap, headroom, ct).ConfigureAwait(true);
            }

            if (isFirst && encodeMap is not null)
            {
                // Both read the overlay before the first await, so the pixels and the gain map get the same markup.
                var burned = OverlayComposite.ApplyAsync(rasterizer, document, indices[i], pixels, ct);
                var coverage = GainMapMarkup.RasterizeCoverageAsync(rasterizer, document, indices[i], pixels, ct);
                await Task.WhenAll([burned, (Task)coverage]).ConfigureAwait(true);
                output[i] = await burned.ConfigureAwait(true);
                if (await coverage.ConfigureAwait(true) is { } markup)
                {
                    var map = encodeMap;
                    encodeMap = await Task.Run(() => GainMapMarkup.Neutralise(map, markup, ct), ct).ConfigureAwait(true);
                }

                continue;
            }

            output[i] = await OverlayComposite.ApplyAsync(rasterizer, document, indices[i], pixels, ct).ConfigureAwait(true);
        }

        if (hdr == ExportHdrSupport.GainMap && !writesFirstFrame)
        {
            // The map belongs to the first frame, which is not written.
            encodeMap = null;
            hdr = ExportHdrSupport.SdrOnly;
        }

        return new ImageRendition(output, encodeMap, hdr);
    }
}
