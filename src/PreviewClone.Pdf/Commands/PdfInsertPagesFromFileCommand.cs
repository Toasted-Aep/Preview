using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;

namespace PreviewClone.Pdf.Commands;

/// <summary>
/// Inserts (merges) pages of another PDF. Undo restores an in-memory snapshot taken before the import, so no imported
/// objects linger in the file; redo reimports and keeps the same page ids.
/// </summary>
public sealed class PdfInsertPagesFromFileCommand : PdfStructureCommand
{
    private readonly int _index;
    private readonly string _path;
    private readonly int[]? _sourcePages;
    private readonly string? _password;
    private byte[]? _snapshot;
    private List<Guid>? _insertedIds;

    /// <summary>Initializes the command.</summary>
    /// <param name="document">The PDF document (opened by the PDFium engine).</param>
    /// <param name="editor">The structure editor.</param>
    /// <param name="index">The insertion index (0 … PageCount).</param>
    /// <param name="path">The source PDF.</param>
    /// <param name="sourcePages">The source pages in insertion order, or <see langword="null"/> for all.</param>
    /// <param name="password">The source's open password, if any.</param>
    /// <param name="description">The undo menu text.</param>
    public PdfInsertPagesFromFileCommand(
        PreviewDocument document,
        IPdfStructureEditor editor,
        int index,
        string path,
        IReadOnlyList<int>? sourcePages = null,
        string? password = null,
        string description = "Insert Pages from File")
        : base(document, editor, description)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _index = index;
        _path = Path.GetFullPath(path);
        _sourcePages = sourcePages?.ToArray();
        _password = password;
    }

    /// <summary>Gets the ids of the inserted pages (after execution).</summary>
    public IReadOnlyList<Guid> InsertedPageIds => _insertedIds ?? [];

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        var handle = RequirePdfiumHandle();
        var index = Math.Min(_index, State.PageCount);
        var snapshot = await handle.CaptureSnapshotAsync(ct);
        var inserted = await Editor.InsertPagesFromFileAsync(Handle, index, _path, _sourcePages, _password, ct);
        _snapshot = snapshot;
        var ids = new List<Guid>(inserted);
        for (var k = 0; k < inserted; k++)
        {
            var geometry = await Handle.GetPageGeometryAsync(index + k, ct);
            var label = await Handle.GetPageLabelAsync(index + k, ct);
            var sourceIndex = _sourcePages is null ? k : _sourcePages[k];
            var id = _insertedIds is { } previous && k < previous.Count ? previous[k] : Guid.NewGuid();
            State.PageOrder.Insert(index + k, new PdfPageRef(id, sourceIndex, _path, geometry, label));
            ids.Add(id);
        }

        _insertedIds = ids;
    }

    /// <inheritdoc />
    public override async ValueTask UndoAsync(CancellationToken ct)
    {
        if (_snapshot is null || _insertedIds is null)
        {
            throw new InvalidOperationException("The command has not been executed.");
        }

        await RequirePdfiumHandle().RestoreSnapshotAsync(_snapshot, ct);
        foreach (var id in _insertedIds)
        {
            var index = State.IndexOfPage(id);
            if (index >= 0)
            {
                State.PageOrder.RemoveAt(index);
            }
        }

        _snapshot = null;
    }
}
