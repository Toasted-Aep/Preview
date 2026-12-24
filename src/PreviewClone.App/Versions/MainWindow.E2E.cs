using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Documents;

namespace PreviewClone.App;

/// <summary>
/// Scripted end-to-end scenarios for the Version Store and Auto-Save (test switch <c>--e2e</c>). They run the same view-model
/// commands the menus and shortcuts run (Rotate Right, Save), never synthesised mouse or keyboard input, and log each step
/// with the file's hash ("E2E …" lines) so a driver script can check the results from the log.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// Applies <c>--e2e &lt;scenario&gt;</c>: <c>save-twice</c> (two edits, each followed by Save; then the Version History
    /// browser opens) or <c>autosave</c> (with <c>--save-behaviour auto</c>: one edit left to the idle debounce, then a second
    /// edit right before the driver closes the window) or <c>save</c> (waits until another switch edited the document, then
    /// saves it) or <c>saveas:&lt;path&gt;</c> (File &gt; Save As, with the path in place of the file picker).
    /// </summary>
    /// <param name="switches">The command-line switches.</param>
    private void ApplyE2ESwitches(IReadOnlyDictionary<string, string> switches)
    {
        if (!switches.TryGetValue("e2e", out var scenario) || string.IsNullOrWhiteSpace(scenario))
        {
            return;
        }

        RunGuarded(async () =>
        {
            await WaitForStartupDocumentAsync();
            await Task.Delay(3000);
            if (ViewModel.ActiveDocument is not { } doc || doc.FilePath is not { } path)
            {
                _logger.LogWarning("E2E {Scenario}: no active file-backed document.", scenario);
                return;
            }

            if (scenario.StartsWith("saveas:", StringComparison.OrdinalIgnoreCase))
            {
                _testSavePath = scenario["saveas:".Length..];
                _logger.LogInformation("E2E saveas: saving.");
                await ViewModel.SaveAsCommand.ExecuteAsync(null);
                _logger.LogInformation("E2E saveas: done, dirty={Dirty}, now {Path}.", doc.IsDirty, doc.FilePath);
                return;
            }

            switch (scenario.Trim().ToLowerInvariant())
            {
                case "save-twice":
                    for (var i = 1; i <= 2; i++)
                    {
                        await ViewModel.RotateRightCommand.ExecuteAsync(null);
                        await Task.Delay(500);
                        await ViewModel.SaveCommand.ExecuteAsync(null);
                        await Task.Delay(1500);
                        _logger.LogInformation("E2E save-twice: save {Index} done, dirty={Dirty}, hash {Hash}.", i, doc.IsDirty, await HashAsync(path));
                    }

                    if (ViewModel.Versioning is { } versioning)
                    {
                        var versions = await versioning.ListVersionsAsync(doc);
                        _logger.LogInformation("E2E save-twice: {Count} versions [{Versions}].", versions.Count, string.Join("; ", versions.Select(v => $"{v.Reason}/{v.Mark}/{v.SizeBytes}")));
                    }

                    ShowVersionHistory();
                    break;
                case "autosave":
                    _logger.LogInformation("E2E autosave: auto-save mode={Mode}, hash before {Hash}.", ViewModel.IsAutoSaveMode, await HashAsync(path));
                    await ViewModel.RotateRightCommand.ExecuteAsync(null);
                    _logger.LogInformation("E2E autosave: edit 1 at {Time:HH:mm:ss.fff}.", DateTime.Now);
                    await Task.Delay(2000);
                    _logger.LogInformation("E2E autosave: +2 s dirty={Dirty}, hash {Hash}.", doc.IsDirty, await HashAsync(path));
                    await Task.Delay(6000);
                    _logger.LogInformation("E2E autosave: +8 s dirty={Dirty}, hash {Hash}.", doc.IsDirty, await HashAsync(path));
                    await ViewModel.RotateRightCommand.ExecuteAsync(null);
                    _logger.LogInformation("E2E autosave: edit 2 (close now), dirty={Dirty}.", doc.IsDirty);
                    break;
                case "autosave-redaction":
                    // Staged redactions are never auto-saved (M3-DESIGN §8): stage one, wait past the debounce, then the
                    // driver closes the window and the explicit redaction confirmation must appear instead of a silent save.
                    if (doc.Overlay is PreviewClone.Overlay.OverlaySceneGraph graph)
                    {
                        Guid? pageId = doc.Payload is PdfDocState pdf && pdf.PageOrder.Count > 0 ? pdf.PageOrder[0].Id : null;
                        var items = PreviewClone.Overlay.Interaction.RedactionSelection.CreateItems([new PreviewClone.Overlay.Interaction.TextSelectionQuads(0, pageId, [new PreviewClone.Core.Geometry.RectD(72, 680, 240, 24)])]);
                        await doc.UndoStack.ExecuteAsync(new PreviewClone.Overlay.Commands.AddOverlayItemsCommand(graph, items, select: false, description: "Redact"));
                    }

                    _logger.LogInformation("E2E autosave-redaction: staged {Count} redaction(s), auto-save mode={Mode}, hash {Hash}.", Versions.VersioningShell.HasStagedRedactions(doc) ? 1 : 0, ViewModel.IsAutoSaveMode, await HashAsync(path));
                    await Task.Delay(8000);
                    _logger.LogInformation("E2E autosave-redaction: +8 s dirty={Dirty}, hash {Hash} (close now).", doc.IsDirty, await HashAsync(path));
                    break;
                case "save":
                    // Waits for another switch (--forms / --sign) to edit the document, then saves it like Ctrl+S.
                    for (var i = 0; i < 80 && !doc.IsDirty; i++)
                    {
                        await Task.Delay(500);
                    }

                    // ...and until its edits settled (no new undo step for 3 s).
                    var steps = -1;
                    for (var i = 0; i < 60 && doc.UndoStack.GetUndoDescriptions().Count != steps; i++)
                    {
                        steps = doc.UndoStack.GetUndoDescriptions().Count;
                        await Task.Delay(3000);
                    }

                    _logger.LogInformation("E2E save: dirty={Dirty} before save.", doc.IsDirty);
                    await ViewModel.SaveCommand.ExecuteAsync(null);
                    await Task.Delay(1000);
                    _logger.LogInformation("E2E save: done, dirty={Dirty}, hash {Hash}.", doc.IsDirty, await HashAsync(path));
                    break;
                default:
                    _logger.LogWarning("E2E: unknown scenario {Scenario}.", scenario);
                    break;
            }
        }, "E2E scenario");
    }

    /// <summary>
    /// Test switches act on the document given on the command line, which opens asynchronously after the window: waits (up to
    /// 30 s) until a document is active; returns at once when one is already open.
    /// </summary>
    /// <returns>A task.</returns>
    private async Task WaitForStartupDocumentAsync()
    {
        for (var i = 0; i < 150 && ViewModel.ActiveDocument is null; i++)
        {
            await Task.Delay(200);
        }
    }

    private static async Task<string> HashAsync(string path)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream))[..12];
        }
        catch (IOException ex)
        {
            return "unreadable: " + ex.Message;
        }
    }
}
