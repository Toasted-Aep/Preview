using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Pdf.Commands;

/// <summary>
/// Deletes pages. Undo restores an in-memory snapshot of the document taken before the deletion (reloaded into the same
/// handle object), which brings back the deleted pages with every object they referenced.
/// </summary>
public sealed class PdfDeletePagesCommand : PdfStructureCommand
{
    private readonly Guid[] _pageIds;
    private byte[]? _snapshot;
    private List<(int Index, PdfPageRef Page)>? _removed;
    private Dictionary<Guid, RectD>? _removedCrops;

    /// <summary>Initializes the command.</summary>
    /// <param name="document">The PDF document (opened by the PDFium engine).</param>
    /// <param name="editor">The structure editor.</param>
    /// <param name="pageIds">The pages to delete.</param>
    /// <param name="description">The undo menu text.</param>
    public PdfDeletePagesCommand(PreviewDocument document, IPdfStructureEditor editor, IReadOnlyList<Guid> pageIds, string description = "Delete Pages")
        : base(document, editor, description)
    {
        ArgumentNullException.ThrowIfNull(pageIds);
        _pageIds = [.. pageIds.Distinct()];
        if (_pageIds.Length == 0)
        {
            throw new ArgumentException("At least one page must be deleted.", nameof(pageIds));
        }
    }

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        var handle = RequirePdfiumHandle();
        var indices = ResolveIndices(_pageIds);
        if (indices.Count >= State.PageCount)
        {
            throw new InvalidOperationException("A PDF document must keep at least one page.");
        }

        var snapshot = await handle.CaptureSnapshotAsync(ct);
        await Editor.DeletePagesAsync(Handle, indices, ct);
        _snapshot = snapshot;
        _removed = [.. indices.Select(i => (i, State.PageOrder[i]))];
        _removedCrops = [];
        foreach (var (index, page) in _removed.OrderByDescending(r => r.Index))
        {
            State.PageOrder.RemoveAt(index);
            if (State.CropBoxes.Remove(page.Id, out var crop))
            {
                _removedCrops[page.Id] = crop;
            }
        }
    }

    /// <inheritdoc />
    public override async ValueTask UndoAsync(CancellationToken ct)
    {
        if (_snapshot is null || _removed is null)
        {
            throw new InvalidOperationException("The command has not been executed.");
        }

        await RequirePdfiumHandle().RestoreSnapshotAsync(_snapshot, ct);
        foreach (var (index, page) in _removed.OrderBy(r => r.Index))
        {
            State.PageOrder.Insert(Math.Min(index, State.PageOrder.Count), page);
        }

        foreach (var (id, crop) in _removedCrops ?? [])
        {
            State.CropBoxes[id] = crop;
        }

        _snapshot = null;
        _removed = null;
        _removedCrops = null;
    }
}
