using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Services;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.App.ViewModels;

/// <summary>Milestone 2 shell state: PDF Dark Appearance, HDR Display, Adjust Color and the permanent-redaction save.</summary>
internal sealed partial class ShellViewModel
{
    private IRelayCommand? _adjustColorCommand;

    /// <summary>Gets the command that shows or hides the Adjust Color panel (Tools › Adjust Color…, Ctrl+Alt+C).</summary>
    public IRelayCommand AdjustColorCommand => _adjustColorCommand ??= Sync(() => Host?.ToggleAdjustColor(), () => IsImage);

    /// <summary>Gets a value indicating whether the active PDF is shown in Dark Appearance (per document, never persisted).</summary>
    public bool IsDarkAppearance => _document?.ViewState is PdfViewState { UseDarkAppearance: true };

    /// <summary>
    /// Gets or sets a value indicating whether HDR content may use the display's extra brightness (View › HDR Display).
    /// Stored with the shell state so every window follows it.
    /// </summary>
    public bool IsHdrDisplayAllowed
    {
        get => !_shellState.Current.HdrDisabled;
        set
        {
            if (value == _shellState.Current.HdrDisabled)
            {
                _shellState.Update(s => s with { HdrDisabled = !value });
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Toggles Dark Appearance for the active PDF; tiles and thumbnails re-render.</summary>
    public void ToggleDarkAppearance()
    {
        if (_document?.ViewState is not PdfViewState view)
        {
            return;
        }

        view.UseDarkAppearance = !view.UseDarkAppearance;
        _logger.LogInformation("Dark Appearance {State} for {Document}.", view.UseDarkAppearance ? "on" : "off", _document.DisplayName);
        _pdfThumbCache.Clear();
        OnPropertyChanged(nameof(IsDarkAppearance));
        RebuildSidebar();
    }

    /// <summary>Counts the staged (not yet applied) redactions of a document.</summary>
    /// <param name="doc">The document.</param>
    /// <returns>The number of staged redaction boxes.</returns>
    private static int CountStagedRedactions(PreviewDocument doc)
    {
        var overlay = doc.Overlay is PreviewClone.Overlay.OverlaySceneGraph graph
            ? graph.Items.Count(i => i is PreviewClone.Overlay.Model.StagedRedactionItem)
            : 0;
        return Math.Max(overlay, doc.Payload is PdfDocState pdf ? pdf.StagedRedactions.Count : 0);
    }

    /// <summary>
    /// Finishes a save: when the persistence service wrote redactions but did not reload, the document is reloaded from
    /// disk and its undo history cleared here (redaction cannot be undone once written); the shell then re-reads the new
    /// payload.
    /// </summary>
    /// <param name="doc">The saved document.</param>
    /// <param name="result">The save result (<see langword="null"/> when the service does not report one).</param>
    /// <param name="previousPayload">The payload before the save.</param>
    /// <returns>
    /// Shows the note of the save (a copy without the original's layers) and the scrubber's warnings; <see langword="null"/> when
    /// there is nothing to say.
    /// </returns>
    private async Task<Func<Task>?> CompleteSaveAsync(PreviewDocument doc, DocumentSaveResult? result, MediaPayload? previousPayload)
    {
        if (result is { RequiresReload: true } && _engines.PersistenceService is { } persistence)
        {
            await persistence.RevertAsync(doc, CancellationToken.None).ConfigureAwait(true);
            doc.UndoStack.Clear();
            doc.UndoStack.MarkSaved();
            _logger.LogInformation("{Document} reloaded after the redaction save; undo history cleared.", doc.DisplayName);
        }

        if (!ReferenceEquals(previousPayload, doc.Payload))
        {
            OnDocumentReloaded(doc, previousPayload as PdfDocState);
        }

        var report = result?.RedactionReport;
        if (report is not null)
        {
            _logger.LogInformation(
                "Redaction applied: {Glyphs} glyphs, {Paths} paths removed, {Clipped} clipped, {Images} images modified, verified={Verified}.",
                report.GlyphsRemoved,
                report.PathsRemoved,
                report.PathsClipped,
                report.ImagesModified,
                report.Verified);
        }

        var note = result?.Note;
        var warnings = report is null ? null : Views.Sheets.DescribeRedactionWarnings(report);
        var name = doc.DisplayName;
        return note is null && warnings is null ? null : async () =>
        {
            if (note is not null)
            {
                await ShowMessageAsync($"“{name}” was saved.", note).ConfigureAwait(true);
            }

            if (warnings is not null)
            {
                await ShowMessageAsync("Redactions were applied with warnings.", warnings).ConfigureAwait(true);
            }
        };
    }

    /// <summary>Re-observes a document whose payload was replaced (reload after a redaction save, Revert To, Restore).</summary>
    /// <param name="doc">The document.</param>
    /// <param name="oldPdf">The previous PDF payload, if any.</param>
    private void OnDocumentReloaded(PreviewDocument doc, PdfDocState? oldPdf)
    {
        if (ReferenceEquals(doc, _document))
        {
            if (oldPdf is not null)
            {
                oldPdf.PageOrder.CollectionChanged -= OnPageOrderChanged;
                oldPdf.Bookmarks.CollectionChanged -= OnBookmarksChanged;
            }

            if (doc.Payload is PdfDocState pdf)
            {
                pdf.PageOrder.CollectionChanged += OnPageOrderChanged;
                pdf.Bookmarks.CollectionChanged += OnBookmarksChanged;
            }
        }

        OverlayPageTracking.Attach(doc);
        _pdfThumbCache.Clear();
        OnSearchDocumentReloaded(doc); // its search results describe the old content: search the new content
        RefreshState();
        RebuildSidebar();
    }
}
