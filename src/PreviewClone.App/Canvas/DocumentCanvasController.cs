using Microsoft.Extensions.Logging;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Canvas;

/// <summary>
/// Turns the active document plus the view state into a <see cref="CanvasScene"/>: PDF pages laid out with Core's
/// <see cref="PdfPageLayoutEngine"/> and rendered as ~512 px tiles at the current zoom through
/// <see cref="IPdfDocumentHandle.RenderAsync"/> (visible-rect culling, cancellation when zoom/scroll changes); images
/// uploaded as tiles. View space: 1 PDF point = 1 DIP, 1 image pixel = 1 DIP, at zoom 1.
/// </summary>
internal sealed class DocumentCanvasController : IDisposable
{
    private static readonly ColorRgba ShadowFar = new(0, 0, 0, 0x10);
    private static readonly ColorRgba ShadowNear = new(0, 0, 0, 0x22);

    private readonly EngineServices _engines;
    private readonly ILogger _logger;
    private readonly TileCache _cache = new();
    private readonly PdfTileScheduler _scheduler;
    private readonly PdfPageLayoutEngine _layoutEngine = new(new PdfPageLayoutOptions { Margin = 16, PageSpacing = 16, SpreadGap = 8 });
    private double _topOffset;
    private ImageTileSet? _pendingImageTiles;
    private readonly Dictionary<(Guid PageId, long Revision), PageRegions> _regions = [];
    private readonly Dictionary<PdfTileId, ImageFrameBuffer?> _masks = [];
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<GainMapImage, Dictionary<(int Column, int Row), GainMapImage>> _gainMapTiles = new();

    /// <summary>Initializes a new instance of the <see cref="DocumentCanvasController"/> class.</summary>
    /// <param name="engines">The engine services.</param>
    /// <param name="logger">The logger.</param>
    public DocumentCanvasController(EngineServices engines, ILogger logger)
    {
        _engines = engines ?? throw new ArgumentNullException(nameof(engines));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _scheduler = new PdfTileScheduler(_cache, logger);
        _scheduler.TileCompleted += (_, _) => Invalidated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised when the scene must be rebuilt (tiles arrived, image tiles sliced).</summary>
    public event EventHandler? Invalidated;

    /// <summary>Gets the document shown.</summary>
    public PreviewDocument? Document { get; private set; }

    /// <summary>Gets the current PDF layout (null for images).</summary>
    public PdfPageLayout? Layout { get; private set; }

    /// <summary>Gets the image placement in view space (images only).</summary>
    public RectD ImagePlacement { get; private set; }

    /// <summary>Gets the scrollable content size in view DIPs (always at least the viewport).</summary>
    public SizeD ContentSize { get; private set; }

    /// <summary>Gets or sets a value indicating whether the white page background is drawn under PDF pages.</summary>
    public bool ShowPageBackground { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether PDF text and line art are anti-aliased (Settings, PDF pane). Changing it
    /// re-renders the PDF tiles.
    /// </summary>
    public bool SmoothTextAndLineArt { get; set; } = true;

    /// <summary>Gets the PDF render flags of canvas tiles (overlay-drawn markup hidden; smoothing per preference).</summary>
    private PdfRenderFlags RenderFlags => SmoothTextAndLineArt
        ? PdfRenderRequest.CanvasDisplayFlags
        : PdfRenderRequest.CanvasDisplayFlags | PdfRenderFlags.NoSmoothText | PdfRenderFlags.NoSmoothPath;

    /// <summary>Gets the PDF page count (0 for images).</summary>
    public int PageCount => Document?.Payload is PdfDocState pdf ? pdf.PageCount : 0;

    /// <summary>Shows <paramref name="document"/> (or nothing).</summary>
    /// <param name="document">The document.</param>
    public void SetDocument(PreviewDocument? document)
    {
        if (ReferenceEquals(Document, document))
        {
            return;
        }

        _scheduler.CancelAll();
        _scheduler.ResetFailures();
        if (Document is not null)
        {
            _cache.RemoveDocument(Document.Id);
        }

        Document = document;
        Layout = null;
        _pendingImageTiles = null;
        _regions.Clear();
        _masks.Clear();
    }

    /// <summary>Recomputes the layout for a viewport (DIPs) at <paramref name="zoom"/>.</summary>
    /// <param name="viewport">The viewport size in DIPs.</param>
    /// <param name="zoom">The zoom factor.</param>
    /// <param name="topInset">The toolbar inset in DIPs at the top of the viewport.</param>
    public void UpdateLayout(SizeD viewport, double zoom, double topInset)
    {
        zoom = Math.Clamp(double.IsFinite(zoom) ? zoom : 1, ViewportTransform.MinZoom, ViewportTransform.MaxZoom);
        // One DIP less than the viewport so a fitting document never shows scroll indicators from rounding.
        var viewW = Math.Max(1, (viewport.Width - 1) / zoom);
        var viewH = Math.Max(1, (viewport.Height - 1) / zoom);
        _topOffset = Math.Max(0, topInset / zoom);
        switch (Document?.Payload)
        {
            case PdfDocState pdf when pdf.PageCount > 0:
                var sizes = pdf.PageOrder.Select(p => pdf.GetEffectiveGeometry(p).DisplaySizePoints).ToArray();
                var view = Document.ViewState as PdfViewState;
                Layout = _layoutEngine.Compute(sizes, view?.LayoutMode ?? PdfLayoutMode.ContinuousScroll, viewW, Math.Clamp(Document.ViewState.ActiveIndex, 0, pdf.PageCount - 1));
                ContentSize = new SizeD(Math.Max(viewW, Layout.ContentSize.Width), Math.Max(viewH, Layout.ContentSize.Height + _topOffset));
                break;
            case ImageDocState image when ActiveFrame(image) is { } frame:
                Layout = null;
                var w = (double)frame.Width;
                var h = (double)frame.Height;
                var cw = Math.Max(viewW, w);
                var ch = Math.Max(viewH, _topOffset + h);
                ImagePlacement = new RectD((cw - w) / 2, _topOffset + Math.Max(0, (viewH - _topOffset - h) / 2), w, h);
                ContentSize = new SizeD(cw, ch);
                break;
            default:
                Layout = null;
                ContentSize = new SizeD(viewW, viewH);
                break;
        }
    }

    /// <summary>Returns page <paramref name="index"/>'s rectangle in view space.</summary>
    /// <param name="index">The page index.</param>
    /// <returns>The rectangle, or <see langword="null"/>.</returns>
    public RectD? GetPageRect(int index)
        => Layout is { } layout && index >= 0 && index < layout.Slots.Count ? layout.Slots[index].Offset(0, _topOffset) : null;

    /// <summary>Returns the page at a view point.</summary>
    /// <param name="viewPoint">The view point.</param>
    /// <returns>The page index, or <see langword="null"/>.</returns>
    public int? HitTest(PointD viewPoint) => Layout?.HitTest(new PointD(viewPoint.X, viewPoint.Y - _topOffset));

    /// <summary>Returns the page shown at the centre of <paramref name="visibleViewRect"/>.</summary>
    /// <param name="visibleViewRect">The visible view rectangle.</param>
    /// <returns>The page index.</returns>
    public int GetCurrentPage(RectD visibleViewRect)
    {
        if (Layout is not { } layout || layout.Slots.Count == 0)
        {
            return Document?.ViewState.ActiveIndex ?? 0;
        }

        if (layout.Mode != PdfLayoutMode.ContinuousScroll)
        {
            return Math.Clamp(Document?.ViewState.ActiveIndex ?? 0, 0, layout.Slots.Count - 1);
        }

        var probe = visibleViewRect.Y + Math.Min(visibleViewRect.Height * 0.4, 200) - _topOffset;
        return Math.Clamp(layout.GetPageAtVerticalOffset(Math.Max(0, probe)), 0, layout.Slots.Count - 1);
    }

    /// <summary>Returns the content to fit for Zoom to Fit (current page or image).</summary>
    /// <param name="pageIndex">The current page.</param>
    /// <returns>The size in view DIPs (zoom 1), including a margin.</returns>
    public SizeD GetFitSize(int pageIndex)
    {
        switch (Document?.Payload)
        {
            case PdfDocState pdf when pdf.PageCount > 0:
                var page = pdf.PageOrder[Math.Clamp(pageIndex, 0, pdf.PageCount - 1)];
                var size = pdf.GetEffectiveGeometry(page).DisplaySizePoints;
                if (Document.ViewState is PdfViewState { LayoutMode: PdfLayoutMode.TwoPages } && Layout is { } layout)
                {
                    var spread = layout.GetSpreadPages(layout.GetSpreadIndexOfPage(pageIndex));
                    var width = spread.Sum(i => pdf.GetEffectiveGeometry(pdf.PageOrder[i]).DisplaySizePoints.Width) + 8;
                    var height = spread.Max(i => pdf.GetEffectiveGeometry(pdf.PageOrder[i]).DisplaySizePoints.Height);
                    size = new SizeD(width, height);
                }

                return new SizeD(size.Width + 32, size.Height + 32);
            case ImageDocState image when ActiveFrame(image) is { } frame:
                return new SizeD(frame.Width, frame.Height);
            default:
                return new SizeD(1, 1);
        }
    }

    /// <summary>Returns the image DPI (for physical-size Actual Size).</summary>
    /// <returns>The horizontal DPI.</returns>
    public double ImageDpi() => Document?.Payload is ImageDocState image && ActiveFrame(image) is { } f
        ? (image.DpiX > 0 ? image.DpiX : f.DpiX > 0 ? f.DpiX : ImageFrameBuffer.DefaultDpi)
        : ImageFrameBuffer.DefaultDpi;

    /// <summary>Returns the coordinate mapper of page <paramref name="pageIndex"/> (or the image).</summary>
    /// <param name="pageIndex">The page index (ignored for images).</param>
    /// <param name="viewport">The viewport transform.</param>
    /// <returns>The mapper, or <see langword="null"/>.</returns>
    public IDocumentCoordinateMapper? GetMapper(int pageIndex, ViewportTransform viewport)
    {
        switch (Document?.Payload)
        {
            case PdfDocState pdf when pageIndex >= 0 && pageIndex < pdf.PageCount && GetPageRect(pageIndex) is { } slot:
                return new PdfCoordinateMapper(pdf.GetEffectiveGeometry(pdf.PageOrder[pageIndex]), slot, viewport);
            case ImageDocState image when ActiveFrame(image) is { } frame && frame.Width > 0 && frame.Height > 0 && !ImagePlacement.IsEmpty:
                return new ImageCoordinateMapper(frame.Width, frame.Height, ImagePlacement, viewport);
            default:
                return null;
        }
    }

    /// <summary>Builds the scene for the visible view rectangle, requesting missing tiles.</summary>
    /// <param name="viewport">The viewport transform.</param>
    /// <param name="visibleViewRect">The visible rectangle in view space.</param>
    /// <returns>The scene.</returns>
    public CanvasScene BuildScene(ViewportTransform viewport, RectD visibleViewRect)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        var layers = new List<CanvasLayer>();
        switch (Document?.Payload)
        {
            case PdfDocState pdf when Layout is not null:
                BuildPdf(pdf, viewport, visibleViewRect, layers);
                break;
            case ImageDocState image:
                BuildImage(image, layers);
                break;
            default:
                _scheduler.SetWanted([]);
                break;
        }

        return new CanvasScene(layers, viewport);
    }

    /// <summary>Drops every cached tile of the document (content changed).</summary>
    public void InvalidateContent()
    {
        if (Document is not null)
        {
            _cache.RemoveDocument(Document.Id);
        }

        _scheduler.ResetFailures();
        _pendingImageTiles = null;
        _regions.Clear();
        _masks.Clear();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _scheduler.Dispose();
        _cache.Clear();
    }

    private ImageFrameBuffer? ActiveFrame(ImageDocState image)
    {
        if (image.Frames.Count == 0)
        {
            return null;
        }

        var index = Document?.ViewState.ActiveIndex ?? 0;
        return image.Frames[Math.Clamp(index, 0, image.Frames.Count - 1)];
    }

    private static void AddShadow(List<CanvasLayer> layers, RectD slot)
    {
        layers.Add(new CanvasSolidColorLayer(slot.Inflate(2).Offset(0, 1), ShadowFar));
        layers.Add(new CanvasSolidColorLayer(slot.Inflate(1).Offset(0, 0.5), ShadowFar));
        layers.Add(new CanvasSolidColorLayer(slot.Inflate(0.5), ShadowNear));
    }

    private void BuildPdf(PdfDocState pdf, ViewportTransform viewport, RectD visible, List<CanvasLayer> layers)
    {
        var doc = Document!;
        var layout = Layout!;
        var handle = _engines.GetPdfHandle(doc);
        IReadOnlyList<int> indices = layout.Mode == PdfLayoutMode.ContinuousScroll
            ? layout.GetPagesInViewRect(visible.Offset(0, -_topOffset))
            : layout.VisiblePageIndices;
        var level = TileMath.QuantizeLevel(viewport.ScreenPixelsPerViewDip);
        var scale = TileMath.ScaleOfLevel(level);
        var previews = new List<PdfTileRequest>();
        var details = new List<PdfTileRequest>();
        var revision = handle?.Revision ?? 0;

        // Dark Appearance (M2-DESIGN §3): the tile shader maps each pixel; continuous-tone photos are masked out.
        var dark = doc.ViewState is PdfViewState view && view.ShouldApplyDarkAppearance(PdfRenderPurpose.Display);
        var darkParameters = dark ? DarkAppearanceTiles.Parameters : null;
        foreach (var index in indices)
        {
            if (index < 0 || index >= pdf.PageCount)
            {
                continue;
            }

            var page = pdf.PageOrder[index];
            var geometry = pdf.GetEffectiveGeometry(page);
            var size = geometry.DisplaySizePoints;
            var slot = layout.Slots[index].Offset(0, _topOffset);
            // The engine revision changes on every native edit (annotations written on save, structural commands), so
            // tiles rendered before an edit are never reused; the page index guards against a render queued with an
            // index the native document no longer agrees with (page order is updated after the native reorder).
            long hash = HashCode.Combine(geometry, revision, SmoothTextAndLineArt, index);
            var regions = dark && handle is not null ? GetRegions(handle, index, page.Id, revision) : null;
            AddShadow(layers, slot);
            if (ShowPageBackground)
            {
                layers.Add(new CanvasSolidColorLayer(slot, dark ? DarkAppearanceTiles.Parameters.PaperColor : ColorRgba.White));
            }

            var previewId = new PdfTileId(doc.Id, page.Id, hash, TileMath.PreviewLevel, 0, 0);
            if (_cache.TryGet(previewId, out var preview))
            {
                layers.Add(new CanvasTileLayer(new TileKey(page.Id, index, TileMath.PreviewLevel, 0, 0, hash), preview, slot)
                {
                    DarkAppearance = darkParameters,
                    PhotoMask = regions is null ? null : GetMask(previewId, regions, geometry, preview.Width / Math.Max(1e-6, size.Width), preview.Height / Math.Max(1e-6, size.Height), 0, 0, preview.Width, preview.Height),
                });
            }
            else if (handle is not null)
            {
                var previewScale = TileMath.PreviewMaxSide / Math.Max(1, Math.Max(size.Width, size.Height));
                previews.Add(new PdfTileRequest(previewId, handle, new PdfRenderRequest(index, previewScale, null, RenderFlags, PdfRenderPurpose.Display)));
            }

            var visiblePart = slot.Intersect(visible);
            if (visiblePart.IsEmpty)
            {
                continue;
            }

            var pageW = (int)Math.Ceiling(size.Width * scale);
            var pageH = (int)Math.Ceiling(size.Height * scale);
            var (c0, c1) = TileMath.TileRange((visiblePart.X - slot.X) * scale, (visiblePart.Right - slot.X) * scale, pageW, TileMath.PdfTileSize);
            var (r0, r1) = TileMath.TileRange((visiblePart.Y - slot.Y) * scale, (visiblePart.Bottom - slot.Y) * scale, pageH, TileMath.PdfTileSize);
            for (var row = r0; row <= r1; row++)
            {
                for (var col = c0; col <= c1; col++)
                {
                    var px = col * TileMath.PdfTileSize;
                    var py = row * TileMath.PdfTileSize;
                    var tile = new PixelRect(px, py, Math.Min(TileMath.PdfTileSize, pageW - px), Math.Min(TileMath.PdfTileSize, pageH - py));
                    var id = new PdfTileId(doc.Id, page.Id, hash, level, col, row);
                    var destination = new RectD(slot.X + (px / scale), slot.Y + (py / scale), tile.Width / scale, tile.Height / scale);
                    if (_cache.TryGet(id, out var buffer))
                    {
                        layers.Add(new CanvasTileLayer(new TileKey(page.Id, index, level, col, row, hash), buffer, destination)
                        {
                            DarkAppearance = darkParameters,
                            PhotoMask = regions is null ? null : GetMask(id, regions, geometry, scale, scale, px, py, buffer.Width, buffer.Height),
                        });
                    }
                    else if (handle is not null)
                    {
                        details.Add(new PdfTileRequest(id, handle, new PdfRenderRequest(index, scale, tile, RenderFlags, PdfRenderPurpose.Display)));
                    }
                }
            }
        }

        _scheduler.SetWanted([.. previews, .. details]);
    }

    private void BuildImage(ImageDocState image, List<CanvasLayer> layers)
    {
        _scheduler.SetWanted([]);
        var doc = Document!;
        if (ActiveFrame(image) is not { } frame)
        {
            return;
        }

        var set = ImageTileSet.For(frame);
        if (set.Tiles is null)
        {
            if (set.Error is not null)
            {
                _logger.LogWarning(set.Error, "Preparing image tiles failed.");
                return;
            }

            if (!ReferenceEquals(_pendingImageTiles, set))
            {
                _pendingImageTiles = set;
                _ = AwaitTilesAsync(set);
            }

            return;
        }

        var placement = ImagePlacement;
        var frameIndex = Math.Clamp(doc.ViewState.ActiveIndex, 0, Math.Max(0, image.Frames.Count - 1));

        // Adjust Color previews in the tile shader (linear FP16); the gain map belongs to frame 0 only.
        var adjustments = image.Adjustments.IsIdentity ? null : image.Adjustments;
        var gainMap = frameIndex == 0 ? image.GainMap : null;
        foreach (var tile in set.Tiles)
        {
            var b = tile.PixelBounds;
            var destination = new RectD(placement.X + b.X, placement.Y + b.Y, b.Width, b.Height);
            layers.Add(new CanvasTileLayer(new TileKey(doc.Id, frameIndex, 0, tile.Column, tile.Row, set.Identity), tile.Buffer, destination)
            {
                Adjustments = adjustments,
                GainMap = gainMap is null ? null : GetGainMapTile(gainMap, tile, set.Frame.Width, set.Frame.Height, set.Tiles.Count == 1),
            });
        }
    }

    /// <summary>Returns the cached image regions of a page, starting the (engine-cached) query when needed.</summary>
    private IReadOnlyList<PdfImageRegion>? GetRegions(IPdfDocumentHandle handle, int index, Guid pageId, long revision)
    {
        var key = (pageId, revision);
        if (_regions.TryGetValue(key, out var entry))
        {
            return entry.Regions;
        }

        if (_regions.Count > 1024)
        {
            _regions.Clear();
        }

        entry = new PageRegions();
        _regions[key] = entry;
        _ = LoadRegionsAsync(entry, handle, index);
        return null;
    }

    private async Task LoadRegionsAsync(PageRegions entry, IPdfDocumentHandle handle, int index)
    {
        try
        {
            entry.Regions = await handle.GetImageRegionsAsync(index).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // No regions: the whole page is mapped (photos too) rather than not at all.
            _logger.LogDebug(ex, "Image regions of page {Page} are unavailable.", index);
            entry.Regions = [];
        }

        Invalidated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Returns the cached keep mask of a tile — photos and chromatic vector fills (<see langword="null"/> when none touches it).
    /// </summary>
    private ImageFrameBuffer? GetMask(PdfTileId id, IReadOnlyList<PdfImageRegion> regions, PdfPageGeometry geometry, double scaleX, double scaleY, double offsetX, double offsetY, int width, int height)
    {
        if (_masks.TryGetValue(id, out var mask))
        {
            return mask;
        }

        if (_masks.Count > 256)
        {
            _masks.Clear();
        }

        try
        {
            mask = DarkAppearanceTiles.RasterizeMask(regions, DarkAppearanceTiles.PageToPixels(geometry, scaleX, scaleY, offsetX, offsetY), width, height);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Rasterising a photo mask failed; the tile is mapped without one.");
            mask = null;
        }

        _masks[id] = mask;
        return mask;
    }

    /// <summary>Returns the gain-map region of one image tile (the whole map when the image is a single tile).</summary>
    private GainMapImage GetGainMapTile(GainMapImage gainMap, ImageTile tile, int imageWidth, int imageHeight, bool single)
    {
        if (single)
        {
            return gainMap;
        }

        var tiles = _gainMapTiles.GetValue(gainMap, _ => []);
        if (tiles.TryGetValue((tile.Column, tile.Row), out var cached))
        {
            return cached;
        }

        var map = gainMap.Map;
        var b = tile.PixelBounds;
        var x0 = Math.Clamp((int)Math.Floor((double)b.X * map.Width / imageWidth), 0, map.Width - 1);
        var y0 = Math.Clamp((int)Math.Floor((double)b.Y * map.Height / imageHeight), 0, map.Height - 1);
        var x1 = Math.Clamp((int)Math.Ceiling((double)(b.X + b.Width) * map.Width / imageWidth), x0 + 1, map.Width);
        var y1 = Math.Clamp((int)Math.Ceiling((double)(b.Y + b.Height) * map.Height / imageHeight), y0 + 1, map.Height);
        var region = gainMap with { Map = CropAnyFormat(map, x0, y0, x1 - x0, y1 - y0), EncodedMap = null, EncodedMetadata = null };
        tiles[(tile.Column, tile.Row)] = region;
        return region;
    }

    private static ImageFrameBuffer CropAnyFormat(ImageFrameBuffer source, int x, int y, int width, int height)
    {
        var result = ImageFrameBuffer.Create(width, height, source.Format, source.DpiX, source.DpiY);
        var bpp = source.BytesPerPixel;
        for (var row = 0; row < height; row++)
        {
            source.GetRowReadOnly(y + row).Slice(x * bpp, width * bpp).CopyTo(result.GetRow(row));
        }

        return result;
    }

    private sealed class PageRegions
    {
        public IReadOnlyList<PdfImageRegion>? Regions { get; set; }
    }

    private async Task AwaitTilesAsync(ImageTileSet set)
    {
        try
        {
            await set.Ready.ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Preparing image tiles failed.");
        }

        if (ReferenceEquals(_pendingImageTiles, set))
        {
            _pendingImageTiles = null;
            Invalidated?.Invoke(this, EventArgs.Empty);
        }
    }
}
