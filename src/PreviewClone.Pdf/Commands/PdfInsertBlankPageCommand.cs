using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Pdf.Commands;

/// <summary>Inserts an empty page. Undo deletes exactly that page; redo reinserts it with the same page id.</summary>
public sealed class PdfInsertBlankPageCommand : PdfStructureCommand
{
    private readonly int _index;
    private readonly SizeD _size;
    private PdfPageRef? _page;

    /// <summary>Initializes the command.</summary>
    /// <param name="document">The PDF document.</param>
    /// <param name="editor">The structure editor.</param>
    /// <param name="index">The insertion index (0 … PageCount).</param>
    /// <param name="sizePoints">The page size in points.</param>
    /// <param name="description">The undo menu text.</param>
    public PdfInsertBlankPageCommand(PreviewDocument document, IPdfStructureEditor editor, int index, SizeD sizePoints, string description = "Insert Blank Page")
        : base(document, editor, description)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        _index = index;
        _size = sizePoints;
    }

    /// <summary>Gets the inserted page (after the first execution).</summary>
    public PdfPageRef? InsertedPage => _page;

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        var index = Math.Min(_index, State.PageCount);
        await Editor.InsertBlankPageAsync(Handle, index, _size, ct);
        var geometry = await Handle.GetPageGeometryAsync(index, ct);
        _page = _page is null ? PdfPageRef.Create(-1, geometry) : _page with { Geometry = geometry };
        State.PageOrder.Insert(index, _page);
    }

    /// <inheritdoc />
    public override async ValueTask UndoAsync(CancellationToken ct)
    {
        var index = _page is null ? -1 : State.IndexOfPage(_page.Id);
        if (index < 0)
        {
            throw new InvalidOperationException("The inserted page no longer exists.");
        }

        await Editor.DeletePagesAsync(Handle, [index], ct);
        State.PageOrder.RemoveAt(index);
    }
}
