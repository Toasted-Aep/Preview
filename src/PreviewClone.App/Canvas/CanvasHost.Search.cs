using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Canvas;

/// <summary>Search Results navigation: reveals the current hit, not just its page.</summary>
internal sealed partial class CanvasHost
{
    /// <summary>Margin (DIPs) a revealed hit keeps from the edges of the visible area.</summary>
    private const double RevealMargin = 24;

    /// <inheritdoc />
    public void RevealSearchHit(PdfSearchHit hit)
    {
        ArgumentNullException.ThrowIfNull(hit);
        if (_document?.Payload is not PdfDocState pdf || hit.PageIndex < 0 || hit.PageIndex >= pdf.PageCount)
        {
            return;
        }

        if (_controller.Layout is { Mode: not PdfLayoutMode.ContinuousScroll } && !DisplayedPageIndices.Contains(hit.PageIndex))
        {
            GoToPage(hit.PageIndex); // shows the page's spread first; the hit is revealed inside it below
        }

        if (hit.Quads.Count == 0 || _controller.GetMapper(hit.PageIndex, _viewport) is not { } mapper)
        {
            GoToPage(hit.PageIndex);
            return;
        }

        RectD? bounds = null;
        foreach (var quad in hit.Quads)
        {
            var screen = mapper.ToScreen(quad).Normalize();
            var view = RectD.FromPoints(_viewport.ToView(new PointD(screen.X, screen.Y)), _viewport.ToView(new PointD(screen.Right, screen.Bottom)));
            bounds = bounds is { } b ? RectD.FromLTRB(Math.Min(b.Left, view.Left), Math.Min(b.Top, view.Top), Math.Max(b.Right, view.Right), Math.Max(b.Bottom, view.Bottom)) : view;
        }

        var target = bounds!.Value.Normalize();
        var zoom = Math.Max(0.0001, _zoom);
        var margin = RevealMargin / zoom;
        var top = (_scroller.VerticalOffset + _topInset) / zoom;
        var bottom = (_scroller.VerticalOffset + ActualHeight) / zoom;
        var left = _scroller.HorizontalOffset / zoom;
        var right = (_scroller.HorizontalOffset + ActualWidth) / zoom;
        double? y = target.Top < top + margin || target.Bottom > bottom - margin
            ? Math.Max(0, ((target.Top + (target.Height / 2)) * zoom) - _topInset - ((ActualHeight - _topInset) / 2))
            : null;
        double? x = target.Left < left + margin || target.Right > right - margin
            ? Math.Max(0, ((target.Left + (target.Width / 2)) * zoom) - (ActualWidth / 2))
            : null;
        if (x is not null || y is not null)
        {
            _scroller.ChangeView(x, y, null, false);
        }

        SetCurrentPage(hit.PageIndex);
    }
}
