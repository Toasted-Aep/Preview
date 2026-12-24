using System.Numerics;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Color;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Geometry;
using Windows.Graphics.DirectX;

namespace PreviewClone.App.Overlay;

/// <summary>
/// Burns an image document's vector markup into frame pixels for Save / Export with an offscreen Win2D render target
/// on the shared Win2D device, reusing the presenter's primitive drawing so the file matches the screen. Every frame of a
/// multi-frame image has its own markup (the overlay page index is the frame index). Large frames are processed in tiles
/// that fit the device's maximum bitmap size. Thread-safe; runs on the thread pool.
/// </summary>
/// <remarks>
/// Markup colours are sRGB. On 8-bit frames they are drawn directly onto the pixels. On float frames (linear scRGB, HDR)
/// they are drawn onto a transparent 8-bit layer and composited in linear light with <see cref="LinearMarkupBlend"/>, so a
/// colour lands at its SDR-white-referenced value (a #FF0000 stroke looks the same as on an SDR image) and uncovered HDR
/// highlights keep their extended range.
/// </remarks>
public sealed class Win2DOverlayRasterizer : IOverlayRasterizer
{
    private const int MaxTileSize = 4096;

    private readonly IImageTransformService? _transforms;
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="Win2DOverlayRasterizer"/> class.</summary>
    /// <param name="logger">The logger.</param>
    /// <param name="transforms">The transform service used to convert 8-bit pixel formats Win2D cannot draw on, or <see langword="null"/>.</param>
    public Win2DOverlayRasterizer(ILogger<Win2DOverlayRasterizer> logger, IImageTransformService? transforms = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _transforms = transforms;
    }

    /// <inheritdoc />
    public bool HasMarkup(PreviewDocument document, int frameIndex)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Payload is ImageDocState && document.Overlay is OverlaySceneGraph graph && graph.GetItemsOnPage(frameIndex).Count > 0;
    }

    /// <inheritdoc />
    public Task<ImageFrameBuffer> RasterizeAsync(PreviewDocument document, int frameIndex, ImageFrameBuffer frame, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(frame);
        if (!HasMarkup(document, frameIndex))
        {
            return Task.FromResult(frame);
        }

        // Build the primitives now (the scene graph belongs to the UI thread); draw them on the thread pool.
        var primitives = BuildPrimitives(document, frameIndex, frame.Width, frame.Height);
        return Task.Run(() => Draw(frame, primitives, 1, 1, ct), ct);
    }

    /// <summary>
    /// Draws the markup of frame <paramref name="frameIndex"/> onto a downscaled rendition of that frame (sidebar frame
    /// thumbnails), scaled from the frame's pixel size to the rendition's. Call on the UI thread.
    /// </summary>
    /// <param name="document">The image document.</param>
    /// <param name="frameIndex">The frame (overlay page) index.</param>
    /// <param name="frameWidth">The width of the full-size frame in pixels.</param>
    /// <param name="frameHeight">The height of the full-size frame in pixels.</param>
    /// <param name="rendition">The downscaled pixels (8-bit or float).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The rendition with the markup, or <paramref name="rendition"/> when the frame has none.</returns>
    public Task<ImageFrameBuffer> RasterizeScaledAsync(PreviewDocument document, int frameIndex, int frameWidth, int frameHeight, ImageFrameBuffer rendition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(rendition);
        if (frameWidth <= 0 || frameHeight <= 0 || !HasMarkup(document, frameIndex))
        {
            return Task.FromResult(rendition);
        }

        var primitives = BuildPrimitives(document, frameIndex, frameWidth, frameHeight);
        var scaleX = (double)rendition.Width / frameWidth;
        var scaleY = (double)rendition.Height / frameHeight;
        return Task.Run(() => Draw(rendition, primitives, scaleX, scaleY, ct), ct);
    }

    private static OverlayPrimitive[] BuildPrimitives(PreviewDocument document, int frameIndex, int width, int height)
        => OverlayGeometryBuilder.Default.BuildPage((OverlaySceneGraph)document.Overlay!, frameIndex, OverlayRenderContext.ForImage(width, height)).Primitives.ToArray();

    private ImageFrameBuffer Draw(ImageFrameBuffer frame, IReadOnlyList<OverlayPrimitive> primitives, double scaleX, double scaleY, CancellationToken ct)
    {
        if (frame.Format.IsFloatingPoint())
        {
            // sRGB markup on linear scRGB pixels: rasterize the coverage in 8-bit, then decode and blend in linear light.
            var layer = ImageFrameBuffer.Create(frame.Width, frame.Height, PixelFormatKind.Bgra8Premultiplied, frame.DpiX, frame.DpiY);
            var drawn = DrawOnto(layer, primitives, Matrix3x2.CreateScale((float)scaleX, (float)scaleY), loupeScale: 1, shadowScale: 1, ct);
            return LinearMarkupBlend.IsFullyTransparent(drawn) ? frame : LinearMarkupBlend.CompositeOver(frame, drawn);
        }

        if (frame.Format.IsInteger16())
        {
            // Rasterized separately, so that the pixels the markup does not cover keep their 16 bits.
            var layer = ImageFrameBuffer.Create(frame.Width, frame.Height, PixelFormatKind.Bgra8Premultiplied, frame.DpiX, frame.DpiY);
            var drawn = DrawOnto(layer, primitives, Matrix3x2.CreateScale((float)scaleX, (float)scaleY), loupeScale: 1, shadowScale: 1, ct);
            return LinearMarkupBlend.IsFullyTransparent(drawn) ? frame : SixteenBitPixels.CompositeOver(frame, drawn);
        }

        var source = frame.Format == PixelFormatKind.Bgra8Premultiplied
            ? frame
            : _transforms?.ConvertFormat(frame, PixelFormatKind.Bgra8Premultiplied);
        if (source is null)
        {
            _logger.LogWarning("Markup could not be rasterized onto a {Format} frame (no image transform service); the frame is written without it.", frame.Format);
            return frame;
        }

        var output = DrawOnto(source, primitives, Matrix3x2.CreateScale((float)scaleX, (float)scaleY), loupeScale: 1, shadowScale: 1, ct);
        return new ImageFrameBuffer(output.Width, output.Height, output.Stride, output.Format, output.Pixels, frame.DpiX, frame.DpiY, frame.FrameDelay);
    }

    /// <summary>
    /// Draws a PDF page's markup onto a small rendition of the page that was rendered without it (sidebar thumbnails): highlight
    /// fills are blended with the page pixels like the canvas does (<see cref="PageMarkupComposer"/>), the other primitives are
    /// painted with the presenter's drawing code. Thread-safe; blocks while Win2D draws, so call it on the thread pool.
    /// </summary>
    /// <param name="page">The page rendition; its pixels may be changed.</param>
    /// <param name="geometry">The page geometry the rendition was made with.</param>
    /// <param name="primitives">The page's primitives in document space (<see cref="OverlayGeometryBuilder.BuildPage"/>).</param>
    /// <param name="isDarkAppearance">Whether the rendition and the primitives are in Dark Appearance.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The rendition with the markup.</returns>
    internal static ImageFrameBuffer DrawPageMarkup(ImageFrameBuffer page, PdfPageGeometry geometry, IReadOnlyList<OverlayPrimitive> primitives, bool isDarkAppearance, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(primitives);
        var result = page.Format == PixelFormatKind.Bgra8Premultiplied ? page : Imaging.FrameBufferConversions.ToBgra8Premultiplied(page);
        var toPixels = PageMarkupComposer.GetDocumentToPixels(geometry, result.Width, result.Height);
        var pixelsPerPoint = Math.Sqrt(Math.Abs(toPixels.Determinant));
        foreach (var step in PageMarkupComposer.Plan(primitives, isDarkAppearance))
        {
            ct.ThrowIfCancellationRequested();
            if (step.Highlights.Count > 0)
            {
                PageMarkupComposer.BlendHighlights(result, step.Highlights, toPixels, isDarkAppearance);
                continue;
            }

            var mapped = step.Primitives.Select(p => OverlayGeometryBuilder.TransformPrimitive(p, toPixels)).ToArray();
            result = DrawOnto(result, mapped, Matrix3x2.Identity, loupeScale: Math.Min(1, pixelsPerPoint), shadowScale: pixelsPerPoint, ct);
        }

        return result;
    }

    /// <summary>Draws <paramref name="primitives"/>, mapped by <paramref name="toPixels"/>, over a premultiplied BGRA8 frame, tile by tile.</summary>
    private static ImageFrameBuffer DrawOnto(ImageFrameBuffer source, IReadOnlyList<OverlayPrimitive> primitives, Matrix3x2 toPixels, double loupeScale, double shadowScale, CancellationToken ct)
    {
        const int bpp = 4;
        var device = CanvasDevice.GetSharedDevice();
        var tile = Math.Max(256, Math.Min(MaxTileSize, device.MaximumBitmapSizeInPixels));
        var result = ImageFrameBuffer.Create(source.Width, source.Height, PixelFormatKind.Bgra8Premultiplied, source.DpiX, source.DpiY);
        var outputStride = result.Stride;
        var output = result.Pixels;

        for (var ty = 0; ty < source.Height; ty += tile)
        {
            for (var tx = 0; tx < source.Width; tx += tile)
            {
                ct.ThrowIfCancellationRequested();
                var w = Math.Min(tile, source.Width - tx);
                var h = Math.Min(tile, source.Height - ty);
                var rowBytes = w * bpp;
                var tileBytes = new byte[rowBytes * h];
                for (var y = 0; y < h; y++)
                {
                    Buffer.BlockCopy(source.Pixels, ((ty + y) * source.Stride) + (tx * bpp), tileBytes, y * rowBytes, rowBytes);
                }

                using var bitmap = CanvasBitmap.CreateFromBytes(device, tileBytes, w, h, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f, CanvasAlphaMode.Premultiplied);
                using var target = new CanvasRenderTarget(device, w, h, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
                using (var ds = target.CreateDrawingSession())
                {
                    ds.Clear(Microsoft.UI.Colors.Transparent);
                    ds.DrawImage(bitmap);
                    ds.Antialiasing = CanvasAntialiasing.Antialiased;
                    ds.TextAntialiasing = Microsoft.Graphics.Canvas.Text.CanvasTextAntialiasing.Grayscale;

                    // Document space of an image is its pixel space (only the rendition scale and the tile offset apply); page
                    // primitives arrive in rendition pixels.
                    var toTile = toPixels * Matrix3x2.CreateTranslation(-tx, -ty);
                    foreach (var primitive in primitives)
                    {
                        ds.Transform = toTile;
                        Win2DOverlayPresenter.DrawPrimitive(ds, primitive, toTile, chromeScale: primitive is MagnifierPrimitive ? loupeScale : 1, shadowScale);
                    }
                }

                var drawn = target.GetPixelBytes();
                for (var y = 0; y < h; y++)
                {
                    Buffer.BlockCopy(drawn, y * rowBytes, output, ((ty + y) * outputStride) + (tx * bpp), rowBytes);
                }
            }
        }

        return new ImageFrameBuffer(source.Width, source.Height, outputStride, PixelFormatKind.Bgra8Premultiplied, output, source.DpiX, source.DpiY, source.FrameDelay);
    }
}
