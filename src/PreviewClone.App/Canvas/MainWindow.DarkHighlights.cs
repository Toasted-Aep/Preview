using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Model;

namespace PreviewClone.App;

/// <summary>
/// Scripted check of the M2 dark-aware highlight live updates (test switch <c>--dark-highlight-steps live</c>). It runs the same
/// undoable overlay commands the markup tools run, never synthesised mouse or keyboard input, and logs each step
/// (<c>DARKHL &lt;step&gt;</c>) so a driver script can capture the window after it.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>The pause after each step, long enough for the canvas frame and a window capture.</summary>
    private const int DarkHighlightStepDelayMilliseconds = 3000;

    /// <summary>
    /// Applies <c>--dark-highlight-steps live</c> on the first page of the startup PDF: add a highlight, move it, recolour it,
    /// then undo all three (logging <c>DARKHL ready|added|moved|recoloured|undone</c>).
    /// </summary>
    /// <param name="switches">The command-line switches.</param>
    private void ApplyDarkHighlightSwitches(IReadOnlyDictionary<string, string> switches)
    {
        if (!switches.TryGetValue("dark-highlight-steps", out var scenario))
        {
            return;
        }

        if (string.Equals(scenario?.Trim(), "export", StringComparison.OrdinalIgnoreCase))
        {
            RunGuarded(RunDarkHighlightExportCheckAsync, "Dark highlight export check");
            return;
        }

        if (!string.Equals(scenario?.Trim(), "live", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        RunGuarded(
            async () =>
            {
                await WaitForStartupDocumentAsync();
                await Task.Delay(DarkHighlightStepDelayMilliseconds);
                if (ViewModel.ActiveDocument is not { Payload: PdfDocState { PageOrder.Count: > 0 } pdf, Overlay: OverlaySceneGraph graph } doc)
                {
                    _logger.LogWarning("DARKHL: no PDF with an overlay scene graph is open.");
                    return;
                }

                _logger.LogInformation("DARKHL ready (dark appearance {Dark}).", ViewModel.IsDarkAppearance);
                await Task.Delay(DarkHighlightStepDelayMilliseconds);

                var item = new TextMarkupItem
                {
                    MarkupKind = TextMarkupKind.Highlight,
                    PageIndex = 0,
                    PageId = pdf.PageOrder[0].Id,
                    Quads = [new RectD(72, 565, 160, 13)],
                    Style = OverlayStyle.Default with { StrokeColor = ColorRgba.HighlightYellow, StrokeWidth = 1 },
                };
                await doc.UndoStack.ExecuteAsync(new AddOverlayItemsCommand(graph, [item], select: false, description: "Highlight"));
                _logger.LogInformation("DARKHL added {Id}.", item.Id);
                await Task.Delay(DarkHighlightStepDelayMilliseconds);

                var moved = item with { Quads = [new RectD(232, 565, 160, 13)] };
                await doc.UndoStack.ExecuteAsync(new EditOverlayItemsCommand(graph, OverlayEditKind.Move, [item], [moved]));
                _logger.LogInformation("DARKHL moved.");
                await Task.Delay(DarkHighlightStepDelayMilliseconds);

                var recoloured = moved with { Style = moved.Style with { StrokeColor = ColorRgba.HighlightBlue } };
                await doc.UndoStack.ExecuteAsync(new EditOverlayItemsCommand(graph, OverlayEditKind.StyleChange, [moved], [recoloured]));
                _logger.LogInformation("DARKHL recoloured.");
                await Task.Delay(DarkHighlightStepDelayMilliseconds);

                for (var i = 0; i < 3; i++)
                {
                    await doc.UndoStack.UndoAsync();
                }

                _logger.LogInformation("DARKHL undone (items on page 1: {Count}).", graph.GetItemsOnPage(0).Count);
            },
            "Dark highlight steps");
    }
}
