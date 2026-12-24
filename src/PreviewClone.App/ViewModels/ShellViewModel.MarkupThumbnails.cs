using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Canvas;
using PreviewClone.App.Helpers;
using PreviewClone.App.Imaging;
using PreviewClone.App.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Geometry;

namespace PreviewClone.App.ViewModels;

/// <content>
/// PDF page thumbnails with their markup. They are composed like the canvas: PDFium draws the page without the markup the
/// overlay manages, Dark Appearance maps the paper, highlights are blended with the page pixels (screen in the dark, multiply
/// on light paper) and the remaining markup is painted on top. So saved and unsaved markup look the same and nothing is drawn
/// twice. In Dark Appearance the colours are those of the canvas; on light paper they are those of the saved file (the light canvas
/// approximates multiply with a translucent, paler fill). The cache remembers the markup a thumbnail shows, so a change (all of them go
/// through the undo stack, which rebuilds the sidebar) redraws exactly the pages it touched.
/// </content>
internal sealed partial class ShellViewModel
{
    /// <summary>A cached page thumbnail with everything it was made from.</summary>
    /// <param name="Geometry">The page geometry.</param>
    /// <param name="IsDark">Whether it is in Dark Appearance.</param>
    /// <param name="Markup">The page's markup.</param>
    /// <param name="Image">The bitmap.</param>
    private sealed record PdfThumbnail(PdfPageGeometry Geometry, bool IsDark, PageMarkupSnapshot Markup, ImageSource Image);

    private static bool HasDarkThumbnails(PreviewDocument document)
        => document.ViewState is PdfViewState view && view.ShouldApplyDarkAppearance(PdfRenderPurpose.Thumbnail);

    /// <summary>Returns the cached thumbnail of a page when its geometry, appearance and markup are unchanged.</summary>
    private ImageSource? FindCachedThumbnail(PreviewDocument document, Guid pageId, int pageIndex, PdfPageGeometry geometry)
        => _pdfThumbCache.TryGetValue(pageId, out var cached)
            && cached.Geometry == geometry
            && cached.IsDark == HasDarkThumbnails(document)
            && cached.Markup.Matches(PageMarkupSnapshot.Capture(document.Overlay as OverlaySceneGraph, pageIndex))
            ? cached.Image
            : null;

    /// <summary>Renders the thumbnail of one PDF page with its current markup. Call on the UI thread.</summary>
    /// <param name="document">The PDF document.</param>
    /// <param name="handle">Its engine handle.</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="geometry">The page geometry.</param>
    /// <param name="targetPixels">The thumbnail width in pixels.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The thumbnail.</returns>
    private async Task<PdfThumbnail> CreatePdfThumbnailAsync(PreviewDocument document, IPdfDocumentHandle handle, int pageIndex, PdfPageGeometry geometry, int targetPixels, CancellationToken ct)
    {
        // The scene graph belongs to the UI thread: capture the markup before the first await.
        var isDark = HasDarkThumbnails(document);
        var graph = document.Overlay as OverlaySceneGraph;
        var markup = PageMarkupSnapshot.Capture(graph, pageIndex);
        var primitives = markup.IsEmpty
            ? []
            : OverlayGeometryBuilder.Default.BuildPage(graph!, pageIndex, OverlayRenderContext.ForPdfPage(geometry, isDark)).Primitives.ToArray();

        // Without a scene graph nothing would draw the hidden markup, so PDFium keeps drawing it.
        var flags = graph is null ? PdfRenderRequest.DefaultDisplayFlags : PdfRenderRequest.CanvasDisplayFlags;
        var pixelsPerPoint = targetPixels / Math.Max(1, geometry.DisplaySizePoints.Width);
        var buffer = await handle.RenderAsync(new PdfRenderRequest(pageIndex, pixelsPerPoint, null, flags, PdfRenderPurpose.Thumbnail), ct).ConfigureAwait(true);
        if (isDark)
        {
            // Thumbnails follow the document's Dark Appearance (photos keep their colours).
            buffer = await DarkAppearanceTiles.MapThumbnailAsync(handle, pageIndex, geometry, buffer, _logger, ct).ConfigureAwait(true);
        }

        if (primitives.Length > 0)
        {
            try
            {
                buffer = await Task.Run(() => Win2DOverlayRasterizer.DrawPageMarkup(buffer, geometry, primitives, isDark, ct), ct).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                _logger.LogDebug(ex, "Drawing the markup of page {Page} into its thumbnail failed.", pageIndex + 1);
            }
        }

        return new PdfThumbnail(geometry, isDark, markup, FrameBufferConversions.ToWriteableBitmap(buffer));
    }
}
