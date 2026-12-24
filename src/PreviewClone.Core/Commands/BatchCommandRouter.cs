using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;

namespace PreviewClone.Core.Commands;

/// <summary>
/// Turns single-document actions into batch operations (SPEC §1 multi-file grouping): multi-selected sidebar items get
/// one command each, pushed on <b>that document's own</b> stack; multi-selected pages of one PDF get one command on
/// that document. A failing item never aborts the batch or throws; it is reported in the <see cref="BatchResult"/>.
/// </summary>
public sealed class BatchCommandRouter
{
    /// <summary>The reason reported for documents the action does not apply to.</summary>
    public const string NotApplicableReason = "The action does not apply to this document.";

    /// <summary>The reason reported for read-only documents.</summary>
    public const string ReadOnlyReason = "The document is read-only.";

    /// <summary>The reason reported when the action produced no command.</summary>
    public const string NothingToDoReason = "There is nothing to change.";

    /// <summary>
    /// Returns the natural scope for the group's current selection: <see cref="BatchScope.SelectedItems"/> when several
    /// sidebar items are selected, <see cref="BatchScope.SelectedPages"/> when several pages of the active document are
    /// selected, otherwise <see cref="BatchScope.ActiveItem"/>.
    /// </summary>
    /// <param name="group">The document group.</param>
    /// <returns>The scope.</returns>
    public BatchScope ResolveScope(DocumentGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.SelectedItemIds.Count > 1)
        {
            return BatchScope.SelectedItems;
        }

        return group.ActiveItem is { } active && active.ViewState.SelectedPageIds.Count > 1
            ? BatchScope.SelectedPages
            : BatchScope.ActiveItem;
    }

    /// <summary>
    /// Resolves the documents (and pages) an action applies to. <see cref="BatchScope.SelectedItems"/> yields every
    /// selected document with an empty page list (whole document). The other scopes yield the active document with its
    /// selected pages in page order or, for a PDF without page selection, its current page.
    /// </summary>
    /// <param name="group">The document group.</param>
    /// <param name="scope">The scope.</param>
    /// <returns>The targets in sidebar order (empty when the group has no active item).</returns>
    public IReadOnlyList<BatchTarget> ResolveTargets(DocumentGroup group, BatchScope scope)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (scope == BatchScope.SelectedItems)
        {
            var selected = group.SelectedItems;
            if (selected.Count > 0)
            {
                return selected.Select(d => new BatchTarget(d, [])).ToArray();
            }
        }

        var active = group.ActiveItem;
        if (active is null)
        {
            return [];
        }

        return [new BatchTarget(active, ResolvePages(active))];
    }

    /// <summary>Applies <paramref name="action"/> with the natural scope of the group's selection.</summary>
    /// <param name="action">The action.</param>
    /// <param name="group">The document group.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The per-document results.</returns>
    public Task<BatchResult> ExecuteAsync(IBatchableAction action, DocumentGroup group, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        return ExecuteAsync(action, group, ResolveScope(group), null, ct);
    }

    /// <summary>Applies <paramref name="action"/> to the targets of <paramref name="scope"/>.</summary>
    /// <param name="action">The action.</param>
    /// <param name="group">The document group.</param>
    /// <param name="scope">The scope.</param>
    /// <param name="progress">Receives the completed fraction (0..1) after each document.</param>
    /// <param name="ct">Cancellation token; cancellation stops the batch with <see cref="OperationCanceledException"/>.</param>
    /// <returns>The per-document results.</returns>
    public async Task<BatchResult> ExecuteAsync(
        IBatchableAction action,
        DocumentGroup group,
        BatchScope scope,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(group);
        var targets = ResolveTargets(group, scope);
        var results = new List<BatchItemResult>(targets.Count);
        for (var i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await ExecuteOneAsync(action, targets[i], ct));
            progress?.Report((double)(i + 1) / targets.Count);
        }

        return new BatchResult(scope, results);
    }

    private static async Task<BatchItemResult> ExecuteOneAsync(IBatchableAction action, BatchTarget target, CancellationToken ct)
    {
        var doc = target.Document;
        try
        {
            if (doc.IsReadOnly)
            {
                return BatchItemResult.Skipped(doc.Id, ReadOnlyReason);
            }

            if (!action.AppliesTo(doc))
            {
                return BatchItemResult.Skipped(doc.Id, NotApplicableReason);
            }

            var command = await action.CreateCommandAsync(doc, target.PageIds, ct);
            if (command is null)
            {
                return BatchItemResult.Skipped(doc.Id, NothingToDoReason);
            }

            await doc.UndoStack.ExecuteAsync(command, ct);
            return BatchItemResult.Succeeded(doc.Id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return BatchItemResult.Failed(doc.Id, ex);
        }
    }

    private static IReadOnlyList<Guid> ResolvePages(PreviewDocument doc)
    {
        var view = doc.ViewState;
        if (doc.Payload is PdfDocState pdf)
        {
            if (view.SelectedPageIds.Count > 0)
            {
                // Page order, existing pages only.
                return pdf.GetPageIndices(view.SelectedPageIds).Select(i => pdf.PageOrder[i].Id).ToArray();
            }

            return view.ActiveIndex < pdf.PageOrder.Count
                ? [pdf.PageOrder[view.ActiveIndex].Id]
                : [];
        }

        return view.SelectedPageIds.Distinct().ToArray();
    }
}
