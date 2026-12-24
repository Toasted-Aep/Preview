using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Canvas;

/// <summary>
/// PDF Dark Appearance helpers shared by the canvas tiles and the sidebar thumbnails (M2-DESIGN §3): the page-to-tile
/// transform of a rendered page region, the per-tile keep mask (Core <see cref="PhotoMaskRasterizer"/>: continuous-tone
/// photos and, bucket 3, chromatic vector fills with their exact outlines; skipped when no kept region touches the tile)
/// and the CPU mapping of thumbnails.
/// </summary>
internal static class DarkAppearanceTiles
{
    /// <summary>Gets the parameters used for every page (paper #1E1E1E, ink #EDEDED).</summary>
    public static DarkAppearanceParameters Parameters => DarkAppearanceParameters.Default;

    /// <summary>
    /// Returns the transform from PDF user space to the pixels of a rendered region: the page is rendered at
    /// <paramref name="scaleX"/> × <paramref name="scaleY"/> pixels per display point and the region starts at
    /// (<paramref name="offsetX"/>, <paramref name="offsetY"/>) pixels of the full page rendering.
    /// </summary>
    /// <param name="geometry">The effective page geometry (rotation and crop box).</param>
    /// <param name="scaleX">Horizontal pixels per display point.</param>
    /// <param name="scaleY">Vertical pixels per display point.</param>
    /// <param name="offsetX">The region's left edge in page pixels.</param>
    /// <param name="offsetY">The region's top edge in page pixels.</param>
    /// <returns>The transform.</returns>
    public static Matrix2D PageToPixels(PdfPageGeometry geometry, double scaleX, double scaleY, double offsetX = 0, double offsetY = 0)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return geometry.PageToDisplay * Matrix2D.CreateScale(scaleX, scaleY) * Matrix2D.CreateTranslation(-offsetX, -offsetY);
    }

    /// <summary>
    /// Rasterises the Gray8 keep mask of one tile (photos and chromatic fills, see <see cref="PhotoMaskRasterizer.IsKept"/>
    /// under <see cref="Parameters"/>), or returns <see langword="null"/> when no kept region touches it (the whole tile is
    /// then mapped and no mask texture is needed).
    /// </summary>
    /// <param name="regions">The page's image and chromatic-fill regions.</param>
    /// <param name="pageToTile">Page points to tile pixels.</param>
    /// <param name="width">The tile width in pixels.</param>
    /// <param name="height">The tile height in pixels.</param>
    /// <returns>The mask, or <see langword="null"/>.</returns>
    public static ImageFrameBuffer? RasterizeMask(IReadOnlyList<PdfImageRegion> regions, Matrix2D pageToTile, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(regions);
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        // PDFium fills axis-aligned rectangles pixel-snapped (no anti-aliasing); snapping their masks the same way keeps
        // half-covered edge pixels from showing a light or dark fringe.
        regions = PhotoMaskRasterizer.SnapRectangularFills(regions, pageToTile);
        var parameters = Parameters;
        var tile = new RectD(0, 0, width, height);
        var touches = false;
        foreach (var region in regions)
        {
            if (!PhotoMaskRasterizer.IsKept(region, parameters) || region.Quad.Count != 4)
            {
                continue;
            }

            // The quad bounds (an outline region's quad is its bounds), cut by the region's clip, mapped to the tile.
            var pageBounds = RectD.BoundingBox(region.Quad);
            if (region.Clip is { } clip)
            {
                pageBounds = pageBounds.Intersect(clip);
            }

            if (pageBounds.IsEmpty)
            {
                continue;
            }

            var bounds = RectD.BoundingBox(
            [
                pageToTile.Transform(pageBounds.TopLeft),
                pageToTile.Transform(pageBounds.TopRight),
                pageToTile.Transform(pageBounds.BottomRight),
                pageToTile.Transform(pageBounds.BottomLeft),
            ]);
            if (bounds.IntersectsWith(tile))
            {
                touches = true;
                break;
            }
        }

        return touches ? PhotoMaskRasterizer.Rasterize(regions, pageToTile, width, height, parameters) : null;
    }

    /// <summary>
    /// Maps a rendered thumbnail into Dark Appearance on the CPU (photos and chromatic fills keep their colours). Thumbnails follow the
    /// document's setting (<see cref="PdfRenderPurpose.Thumbnail"/>).
    /// </summary>
    /// <param name="handle">The PDF handle (image regions).</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="geometry">The effective page geometry.</param>
    /// <param name="buffer">The rendered thumbnail.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The mapped thumbnail.</returns>
    public static async Task<ImageFrameBuffer> MapThumbnailAsync(IPdfDocumentHandle handle, int pageIndex, PdfPageGeometry geometry, ImageFrameBuffer buffer, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(buffer);
        IReadOnlyList<PdfImageRegion> regions;
        try
        {
            regions = await handle.GetImageRegionsAsync(pageIndex, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            logger.LogDebug(ex, "Image regions of page {Page} are unavailable; the whole thumbnail is mapped.", pageIndex);
            regions = [];
        }

        var size = geometry.DisplaySizePoints;
        var pageToPixels = PageToPixels(geometry, buffer.Width / Math.Max(1e-6, size.Width), buffer.Height / Math.Max(1e-6, size.Height));
        return await Task.Run(
            () =>
            {
                var source = buffer.Format == PixelFormatKind.Bgra8Premultiplied ? buffer : Imaging.FrameBufferConversions.ToBgra8Premultiplied(buffer);
                return DarkAppearanceMath.ApplyToTile(source, Parameters, RasterizeMask(regions, pageToPixels, source.Width, source.Height));
            },
            ct).ConfigureAwait(false);
    }
}
