using Microsoft.Extensions.Logging;
using PreviewClone.App.Overlay;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;

namespace PreviewClone.App;

/// <summary>
/// Scripted check of markup under the translucent toolbar (test switch <c>--toolbar-markup-steps live|zoom</c>; <c>zoom</c>
/// first zooms in so the page is wider than the canvas and puts the item across the sidebar edge). It selects an item below the toolbar,
/// drags it under the toolbar, drops it, undoes the move and drags out a selection rectangle. The gesture is passed straight to
/// the presenter's tool controller, never synthesised as mouse or keyboard input. Each step is logged (<c>TBMARK &lt;step&gt;</c>).
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>The pause after each step, long enough for the canvas frame and a window capture.</summary>
    private const int ToolbarMarkupStepDelayMilliseconds = 2500;

    /// <summary>Applies <c>--toolbar-markup-steps</c> to the startup document.</summary>
    /// <param name="switches">The command-line switches.</param>
    private void ApplyToolbarMarkupSwitches(IReadOnlyDictionary<string, string> switches)
    {
        if (!switches.TryGetValue("toolbar-markup-steps", out var scenario) || string.IsNullOrWhiteSpace(scenario))
        {
            return;
        }

        RunGuarded(
            async () =>
            {
                await WaitForStartupDocumentAsync();
                await Task.Delay(ToolbarMarkupStepDelayMilliseconds);
                if (ViewModel.ActiveDocument is not { Payload: PdfDocState or ImageDocState, Overlay: OverlaySceneGraph graph } doc
                    || _canvas is not { } canvas
                    || _overlayPresenter is not Win2DOverlayPresenter { Controller: { } } presenter)
                {
                    _logger.LogWarning("TBMARK: no document with a markup overlay is open.");
                    return;
                }

                var zoom = string.Equals(scenario.Trim(), "zoom", StringComparison.OrdinalIgnoreCase);
                if (zoom)
                {
                    for (var i = 0; i < 6; i++)
                    {
                        canvas.ZoomIn();
                    }

                    await Task.Delay(ToolbarMarkupStepDelayMilliseconds);
                }

                await RunToolbarMarkupStepsAsync(doc, graph, canvas, presenter, leftDips: zoom ? -60 : canvas.ActualWidth * 0.25);
            },
            "Toolbar markup steps");
    }

    private async Task RunToolbarMarkupStepsAsync(PreviewDocument doc, OverlaySceneGraph graph, Canvas.CanvasHost canvas, Win2DOverlayPresenter presenter, double leftDips)
    {
        IOverlayHost host = canvas;
        var scale = host.RasterizationScale;
        var toolbar = canvas.TopInset * scale;
        var pageIndex = host.DisplayedPageIndices.FirstOrDefault();
        if (host.GetMapper(pageIndex) is not { } mapper)
        {
            _logger.LogWarning("TBMARK: page {Page} is not laid out.", pageIndex);
            return;
        }

        // A box that starts below the toolbar, wherever the page is scrolled to.
        var box = mapper.ToDocument(new RectD(leftDips * scale, toolbar + (60 * scale), 220 * scale, 90 * scale)).Normalize();
        var stroke = 5 * scale / Math.Max(0.01, Math.Sqrt(Math.Abs(mapper.DocumentToScreen.Determinant)));
        var item = new RectangleItem
        {
            PageIndex = pageIndex,
            PageId = doc.Payload is PdfDocState pdf ? pdf.PageOrder[pageIndex].Id : null,
            Rect = box,
            Style = OverlayStyle.Default with { StrokeColor = new ColorRgba(0xAF, 0x52, 0xDE, 0xFF), StrokeWidth = stroke, FillColor = new ColorRgba(0xFF, 0x9F, 0x0A, 0xFF) },
        };
        await doc.UndoStack.ExecuteAsync(new AddOverlayItemsCommand(graph, [item], select: true, description: "Rectangle"));
        _logger.LogInformation("TBMARK selected {Id}.", item.Id);
        await Task.Delay(ToolbarMarkupStepDelayMilliseconds);

        var start = mapper.ToScreen(item.Bounds.Center);
        var end = new PointD(start.X + (20 * scale), start.Y - (105 * scale));
        presenter.RunGestureStep(c => c.PointerPressed(new PointerInput(start)));
        for (var i = 1; i <= 10; i++)
        {
            var t = i / 10.0;
            presenter.RunGestureStep(c => c.PointerMoved(new PointerInput(new PointD(start.X + ((end.X - start.X) * t), start.Y + ((end.Y - start.Y) * t)))));
            await Task.Delay(30);
        }

        _logger.LogInformation("TBMARK dragging (gesture active: {Active}).", presenter.Controller?.IsGestureActive);
        await Task.Delay(ToolbarMarkupStepDelayMilliseconds);

        var (milliseconds, hasContent) = presenter.MeasureCanvasStrip((int)Math.Round(canvas.ActualWidth * scale), 50);
        _logger.LogInformation("TBMARK strip redraw {Milliseconds:0.00} ms (content: {HasContent}).", milliseconds, hasContent);

        presenter.RunGestureStep(c => c.PointerReleased(new PointerInput(end)));
        await Task.Delay(ToolbarMarkupStepDelayMilliseconds);
        var moved = graph.Items.FirstOrDefault(i => i.Id == item.Id)?.Bounds ?? RectD.Empty;
        var below = mapper.ToScreen(moved).Normalize();
        var hit = presenter.HitTestMarkup(new PointD(below.Center.X, below.Bottom - (20 * scale)));
        var handle = presenter.HitTestMarkupHandle(new PointD(below.Right, below.Bottom));
        _logger.LogInformation(
            "TBMARK dropped: moved by ({Dx:0.0}, {Dy:0.0}) px, hit below the toolbar {Hit}, corner handle {Handle}.",
            below.Center.X - start.X,
            below.Center.Y - start.Y,
            hit == item.Id ? "OK" : "FAILED",
            handle is { } role ? $"OK ({role})" : "FAILED");
        await Task.Delay(ToolbarMarkupStepDelayMilliseconds);

        await doc.UndoStack.UndoAsync();
        var restored = graph.Items.FirstOrDefault(i => i.Id == item.Id)?.Bounds == item.Bounds;
        _logger.LogInformation("TBMARK undone: {Result}.", restored ? "OK" : "FAILED");
        await Task.Delay(ToolbarMarkupStepDelayMilliseconds);

        presenter.RunGestureStep(c =>
        {
            c.Graph.Selection.Clear();
            return c.PointerPressed(new PointerInput(new PointD(canvas.ActualWidth * scale * 0.9, toolbar + (220 * scale))));
        });
        presenter.RunGestureStep(c => c.PointerMoved(new PointerInput(new PointD(canvas.ActualWidth * scale * 0.05, 6 * scale))));
        _logger.LogInformation("TBMARK marquee (shown: {Shown}).", presenter.Controller?.Preview.MarqueeScreenRect is not null);
        await Task.Delay(ToolbarMarkupStepDelayMilliseconds);
        presenter.RunGestureStep(c => c.Cancel());
        _logger.LogInformation("TBMARK ready.");
    }
}
