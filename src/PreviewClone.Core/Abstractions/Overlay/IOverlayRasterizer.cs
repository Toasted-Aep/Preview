using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Overlay;

/// <summary>
/// Composites an image document's live vector markup into raster pixels. Image markup stays editable vector data
/// while the document is open and is rasterized permanently into the written file on Save / Export (SPEC §5).
/// Implemented by the host (the App draws with Win2D); optional for engines and Export, which write the bare frames
/// when no rasterizer is registered.
/// </summary>
public interface IOverlayRasterizer
{
    /// <summary>Gets a value indicating whether <paramref name="document"/> has markup that would be drawn on frame <paramref name="frameIndex"/>.</summary>
    /// <param name="document">The image document.</param>
    /// <param name="frameIndex">The frame index (overlay page index).</param>
    /// <returns><see langword="true"/> when <see cref="RasterizeAsync"/> would change the frame.</returns>
    bool HasMarkup(PreviewDocument document, int frameIndex);

    /// <summary>
    /// Returns a copy of <paramref name="frame"/> with the overlay items of page <paramref name="frameIndex"/> drawn on top,
    /// or <paramref name="frame"/> itself when there is nothing to draw. The document and its frames are not modified.
    /// </summary>
    /// <param name="document">The image document that owns the overlay.</param>
    /// <param name="frameIndex">The frame index (overlay page index).</param>
    /// <param name="frame">The frame pixels to draw on.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The composited frame (Bgra8Premultiplied when markup was drawn).</returns>
    Task<ImageFrameBuffer> RasterizeAsync(PreviewDocument document, int frameIndex, ImageFrameBuffer frame, CancellationToken ct);
}
