using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Overlay.Geometry;

namespace PreviewClone.App.Overlay;

/// <content>
/// M2 dark-aware highlights: while a PDF is shown in Dark Appearance the highlight fills (<see cref="DarkHighlightFill"/>) are
/// handed to the D3D12 canvas, which screen-blends them against the page pixels; this layer then skips them when it paints.
/// Highlights being created (the tool preview) and search hits stay overlay-drawn (transient UI, source-over).
/// </content>
public sealed partial class Win2DOverlayPresenter : ICanvasHighlightProvider
{
    private bool _canvasDrawsDarkHighlights;

    /// <inheritdoc />
    public bool CanvasDrawsDarkHighlights
    {
        get => _canvasDrawsDarkHighlights;
        set
        {
            if (_canvasDrawsDarkHighlights != value)
            {
                _canvasDrawsDarkHighlights = value;
                Invalidate();
            }
        }
    }

    /// <inheritdoc />
    public void AppendCanvasHighlights(ICollection<CanvasLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        if (!_canvasDrawsDarkHighlights || _host is null || _graph is not { } graph || _document?.Payload is not PdfDocState)
        {
            return;
        }

        foreach (var pageIndex in _host.DisplayedPageIndices)
        {
            if (GetRenderContext(pageIndex) is not { IsDarkAppearance: true } context || _host.GetMapper(pageIndex) is not PdfCoordinateMapper mapper)
            {
                continue;
            }

            foreach (var primitive in Builder.BuildPage(graph, pageIndex, context).Primitives)
            {
                if (DarkHighlightFill.TryCreate(primitive, out var fill) && fill.Quads.Count > 0)
                {
                    var view = fill.Transform(mapper.DocumentToView);
                    layers.Add(new CanvasHighlightLayer(view.Quads, view.Color) { ItemId = view.ItemId });
                }
            }
        }
    }

    /// <summary>Returns whether the canvas composites <paramref name="primitive"/> (a page primitive in document space).</summary>
    /// <param name="primitive">The primitive.</param>
    /// <param name="mapper">The mapper of the primitive's page.</param>
    /// <returns><see langword="true"/> when the presenter must not paint it.</returns>
    private bool IsDrawnByCanvas(OverlayPrimitive primitive, IDocumentCoordinateMapper mapper)
        => _canvasDrawsDarkHighlights && mapper is PdfCoordinateMapper && DarkHighlightFill.IsCanvasComposited(primitive);

    /// <summary>Asks the canvas for a new frame after a markup change while it composites dark-aware highlights.</summary>
    private void RequestCanvasHighlightRender()
    {
        if (_canvasDrawsDarkHighlights
            && !_disposed
            && _document?.ViewState is PdfViewState view
            && view.ShouldApplyDarkAppearance(PdfRenderPurpose.Display))
        {
            _host?.RequestRender();
        }
    }
}
