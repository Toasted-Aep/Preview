using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Pdf.Engine;

namespace PreviewClone.Pdf.Commands;

/// <summary>Reorders pages (sidebar drag and drop). Undo applies the exact inverse permutation.</summary>
public sealed class PdfReorderPagesCommand : PdfStructureCommand
{
    private readonly int[] _order;
    private readonly int[] _inverse;

    /// <summary>Initializes the command.</summary>
    /// <param name="document">The PDF document.</param>
    /// <param name="editor">The structure editor.</param>
    /// <param name="newOrder">A permutation: new position <c>i</c> receives the page currently at <c>newOrder[i]</c>.</param>
    /// <param name="description">The undo menu text.</param>
    public PdfReorderPagesCommand(PreviewDocument document, IPdfStructureEditor editor, IReadOnlyList<int> newOrder, string description = "Move Pages")
        : base(document, editor, description)
    {
        ArgumentNullException.ThrowIfNull(newOrder);
        NativeDocument.ValidatePermutation(newOrder, State.PageCount);
        _order = [.. newOrder];
        _inverse = new int[_order.Length];
        for (var i = 0; i < _order.Length; i++)
        {
            _inverse[_order[i]] = i;
        }
    }

    /// <summary>Gets the permutation applied by <see cref="ExecuteAsync"/>.</summary>
    public IReadOnlyList<int> NewOrder => _order;

    /// <summary>Creates a command that moves pages, as a block in page order, to a destination position.</summary>
    /// <param name="document">The PDF document.</param>
    /// <param name="editor">The structure editor.</param>
    /// <param name="pageIds">The pages to move.</param>
    /// <param name="destinationIndex">The index of the first moved page in the resulting order.</param>
    /// <returns>The command, or <see langword="null"/> when the order would not change.</returns>
    public static PdfReorderPagesCommand? MovePages(PreviewDocument document, IPdfStructureEditor editor, IReadOnlyList<Guid> pageIds, int destinationIndex)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(pageIds);
        var state = document.Payload as PdfDocState ?? throw new ArgumentException("The document is not a PDF.", nameof(document));
        var moved = state.GetPageIndices(pageIds);
        var movedSet = moved.ToHashSet();
        var remaining = Enumerable.Range(0, state.PageCount).Where(i => !movedSet.Contains(i)).ToList();
        remaining.InsertRange(Math.Clamp(destinationIndex, 0, remaining.Count), moved);
        return remaining.Select((value, index) => value == index).All(same => same)
            ? null
            : new PdfReorderPagesCommand(document, editor, remaining);
    }

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        await Editor.ReorderPagesAsync(Handle, _order, ct);
        ApplyOrder(_order);
    }

    /// <inheritdoc />
    public override async ValueTask UndoAsync(CancellationToken ct)
    {
        await Editor.ReorderPagesAsync(Handle, _inverse, ct);
        ApplyOrder(_inverse);
    }
}
