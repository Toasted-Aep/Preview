using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Interaction;

namespace PreviewClone.App;

/// <summary>
/// Scripted set-up for the search and redaction end-to-end check (test switch <c>--search-steps redact:&lt;text&gt;</c>): once
/// the startup PDF is open, the first occurrence of the text (page order) is staged for redaction with the same undoable
/// command Redaction Selection runs over selected text, never with synthesised mouse or keyboard input. A driver script then
/// searches through UI Automation and checks that the staged text is not listed, saves (Redact and Save) and checks that the
/// list follows the reloaded document. Logs <c>SEARCHSTEPS staged …</c>.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>Applies <c>--search-steps redact:&lt;text&gt;</c>.</summary>
    /// <param name="switches">The command-line switches.</param>
    private void ApplySearchStepSwitches(IReadOnlyDictionary<string, string> switches)
    {
        const string Redact = "redact:";
        if (!switches.TryGetValue("search-steps", out var scenario) || string.IsNullOrWhiteSpace(scenario))
        {
            return;
        }

        if (!scenario.StartsWith(Redact, StringComparison.OrdinalIgnoreCase) || scenario[Redact.Length..].Trim() is not { Length: > 0 } text)
        {
            _logger.LogWarning("SEARCHSTEPS: unknown scenario '{Scenario}' (expected redact:<text>).", scenario);
            return;
        }

        RunGuarded(
            async () =>
            {
                await WaitForStartupDocumentAsync();
                await Task.Delay(1500);
                if (ViewModel.ActiveDocument is not { Payload: PdfDocState pdf, Overlay: OverlaySceneGraph graph } doc
                    || _services.GetRequiredService<EngineServices>().GetPdfHandle(doc) is not { } handle)
                {
                    _logger.LogWarning("SEARCHSTEPS: no PDF with an overlay scene graph is open.");
                    return;
                }

                var hits = await handle.SearchAsync(text, new PdfSearchOptions(false, false, 1));
                if (hits.Count == 0 || hits[0].PageIndex >= pdf.PageCount)
                {
                    _logger.LogWarning("SEARCHSTEPS: '{Text}' was not found.", text);
                    return;
                }

                var hit = hits[0];
                if (RedactionSelection.CreateCommand(graph, hit.PageIndex, pdf.PageOrder[hit.PageIndex].Id, hit.Quads, padding: 1.0) is not { } command)
                {
                    _logger.LogWarning("SEARCHSTEPS: no redaction box could be made for '{Text}'.", text);
                    return;
                }

                await doc.UndoStack.ExecuteAsync(command);
                _logger.LogInformation("SEARCHSTEPS staged a redaction over '{Text}' on page {Page} (excerpt '{Excerpt}').", text, hit.PageIndex + 1, hit.Excerpt);
            },
            "Search steps");
    }
}
