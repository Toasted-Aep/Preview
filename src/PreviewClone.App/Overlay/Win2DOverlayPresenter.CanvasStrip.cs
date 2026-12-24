using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml.Media;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Model;
using Windows.Foundation;
using Windows.Graphics.DirectX;

namespace PreviewClone.App.Overlay;

/// <content>
/// The part of the overlay under the glass toolbar. It is drawn with the same code into an offscreen bitmap and composited by the
/// D3D12 canvas before the Liquid Glass pass, so markup, selection handles, search hits and an active drag are blurred like
/// the page under them; this layer leaves the strip empty. The bitmap is only redrawn when the overlay or the view changed.
/// </content>
public sealed partial class Win2DOverlayPresenter : ICanvasOverlayStripProvider
{
    /// <summary>
    /// How far beyond an item's bounds its ink, arrow heads and handles may reach, in DIPs (plus the item's height, for text that
    /// runs out of its box, and stroke widths).
    /// </summary>
    private const double StripItemMarginDips = 48;

    private readonly byte[][] _stripPixels = [[], []];
    private int _stripHeight;
    private double _editorClipTop;
    private bool _stripDirty = true;
    private ImageFrameBuffer? _strip;
    private CanvasRenderTarget? _stripTarget;
    private (int Page, Matrix2D ToScreen)[] _stripView = [];
    private int _stripPixelsIndex;

    /// <inheritdoc />
    public void SetCanvasStrip(int heightPixels, double toolbarBandDips)
    {
        if (_disposed)
        {
            return;
        }

        var editorTop = heightPixels > 0 ? toolbarBandDips : 0;
        if (Math.Abs(editorTop - _editorClipTop) > 0.01)
        {
            _editorClipTop = editorTop;
            _editorLayer.Clip = editorTop > 0 ? new RectangleGeometry { Rect = new Rect(0, editorTop, 100_000, 100_000) } : null;
        }

        if (heightPixels == _stripHeight)
        {
            return;
        }

        _stripHeight = heightPixels;
        _stripDirty = true;
        if (heightPixels <= 0)
        {
            ReleaseCanvasStrip();
        }

        InvalidateView();
    }

    /// <inheritdoc />
    public ImageFrameBuffer? RenderCanvasStrip(int widthPixels)
    {
        if (_disposed || _host is not { } host || _document is null || _stripHeight <= 0 || widthPixels <= 0)
        {
            return null;
        }

        var view = host.DisplayedPageIndices.Select(i => (i, host.GetMapper(i)?.DocumentToScreen ?? Matrix2D.Identity)).ToArray();
        if (!_stripDirty && _strip?.Width == widthPixels && _strip.Height == _stripHeight && view.AsSpan().SequenceEqual(_stripView))
        {
            return _strip;
        }

        if (!MayTouchCanvasStrip())
        {
            _strip = null;
            _stripDirty = true;
            return null;
        }

        try
        {
            _strip = DrawCanvasStrip(widthPixels, _stripHeight);
            _stripView = view;
            _stripDirty = _strip is null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Normally a lost Win2D device: this layer draws the strip itself until the next frame tries again.
            _logger.LogDebug(ex, "Drawing the markup under the toolbar failed.");
            ReleaseCanvasStrip();
            _stripHeight = 0;
            InvalidateView();
        }

        return _strip;
    }

    /// <summary>Asks for a canvas frame when changed overlay content is, or was, under the toolbar.</summary>
    private void InvalidateCanvasStrip()
    {
        _stripDirty = true;
        if (!_disposed && _stripHeight > 0 && (_strip is not null || MayTouchCanvasStrip()))
        {
            _host?.RequestRender();
        }
    }

    /// <summary>Leaves the strip out of this layer; the canvas draws it under the glass.</summary>
    private void ClearCanvasStrip(CanvasDrawingSession ds, Matrix3x2 toDip)
    {
        if (_stripHeight <= 0)
        {
            return;
        }

        ds.Transform = toDip;
        ds.Antialiasing = CanvasAntialiasing.Aliased;
        ds.Blend = CanvasBlend.Copy;
        ds.FillRectangle(new Rect(-1, -1, 100_000, _stripHeight + 1), Microsoft.UI.Colors.Transparent);
        ds.Blend = CanvasBlend.SourceOver;
    }

    private void ReleaseCanvasStrip()
    {
        _stripTarget?.Dispose();
        _stripTarget = null;
        _strip = null;
        _stripDirty = true;
        _stripPixels[0] = [];
        _stripPixels[1] = [];
    }

    private ImageFrameBuffer? DrawCanvasStrip(int width, int height)
    {
        var device = CanvasDevice.GetSharedDevice();
        if (_stripTarget is not { } target || !ReferenceEquals(target.Device, device) || target.SizeInPixels.Width != width || target.SizeInPixels.Height != height)
        {
            _stripTarget?.Dispose();
            _stripTarget = target = new CanvasRenderTarget(device, width, height, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
        }

        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Microsoft.UI.Colors.Transparent);
            if (!Draw(ds, Matrix3x2.Identity, new RectD(0, 0, width, height)))
            {
                return null;
            }
        }

        // Two buffers take turns: the renderer may still hold the previous one.
        _stripPixelsIndex ^= 1;
        var length = width * height * 4;
        if (_stripPixels[_stripPixelsIndex].Length != length)
        {
            _stripPixels[_stripPixelsIndex] = new byte[length];
        }

        var pixels = _stripPixels[_stripPixelsIndex];
        target.GetPixelBytes(pixels.AsBuffer());
        return new ImageFrameBuffer(width, height, width * 4, PixelFormatKind.Bgra8Premultiplied, pixels, 96, 96);
    }

    /// <summary>
    /// A cheap, conservative test whether anything the overlay draws reaches into the strip (item bounds plus a margin); the
    /// drawing code then skips what really lies outside.
    /// </summary>
    private bool MayTouchCanvasStrip()
    {
        if (_host is not { } host || _document is null)
        {
            return false;
        }

        if (_searchHits.Count > 0 || _controller?.Preview.MarqueeScreenRect is { } marquee && marquee.Normalize().Y < _stripHeight + Scale)
        {
            return true;
        }

        if (RegionSelectionBounds() is { } region && region.Y < _stripHeight)
        {
            return true;
        }

        var displayed = host.DisplayedPageIndices;
        if (_controller?.Preview.PendingItem is { } pending && Touches(pending, _controller.Preview.PageIndex))
        {
            return true;
        }

        return _graph is { IsEmpty: false } graph && graph.Items.Any(item => displayed.Contains(item.PageIndex) && Touches(item, item.PageIndex));

        bool Touches(OverlayItem item, int pageIndex)
        {
            if (host.GetMapper(pageIndex) is not { } mapper)
            {
                return false;
            }

            var toScreen = mapper.DocumentToScreen;
            var bounds = toScreen.TransformBounds(item.Bounds).Normalize();
            var margin = bounds.Height + (StripItemMarginDips * Scale) + (5 * item.Style.StrokeWidth * Math.Sqrt(Math.Abs(toScreen.Determinant)));
            return bounds.Y - margin < _stripHeight || item is HighlightMaskItem; // a mask dims the whole page
        }
    }

    /// <summary>Returns the canvas pixels of the region selection (marching ants), or <see langword="null"/> without one.</summary>
    private RectD? RegionSelectionBounds()
    {
        var (page, bounds) = (_region, _selection) switch
        {
            ({ DocumentPoints.Count: > 0 } region, _) => (region.PageIndex, RectD.BoundingBox(region.DocumentPoints)),
            (null, { Mask: { } mask } selection) => (selection.PageIndex, mask.Bounds),
            (null, { } plain) => (plain.PageIndex, plain.Bounds),
            _ => (-1, RectD.Empty),
        };
        return page >= 0 && _host?.GetMapper(page) is { } mapper ? mapper.ToScreen(bounds.Normalize()).Normalize().Inflate(2 * Scale) : null;
    }
}
