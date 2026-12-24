using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;

namespace PreviewClone.Pdf.Commands;

/// <summary>
/// Page-level batch rotation for <see cref="BatchCommandRouter"/>: rotates the target pages of every selected PDF (all pages
/// when the router passes no page ids) with one undoable <see cref="PdfRotatePagesCommand"/> per document.
/// </summary>
public sealed class PdfRotatePagesBatchAction : IBatchableAction
{
    private readonly IPdfStructureEditor _editor;

    /// <summary>Initializes the action.</summary>
    /// <param name="editor">The structure editor.</param>
    /// <param name="quarterTurnsClockwise">The rotation (negative = counter-clockwise).</param>
    public PdfRotatePagesBatchAction(IPdfStructureEditor editor, int quarterTurnsClockwise)
    {
        _editor = editor ?? throw new ArgumentNullException(nameof(editor));
        QuarterTurnsClockwise = quarterTurnsClockwise;
    }

    /// <summary>Gets the rotation in quarter turns (negative = counter-clockwise).</summary>
    public int QuarterTurnsClockwise { get; }

    /// <inheritdoc />
    public string Name => QuarterTurnsClockwise < 0 ? "Rotate Left" : "Rotate Right";

    /// <inheritdoc />
    public bool AppliesTo(PreviewDocument doc) => PdfBatchTargets.CanEdit(doc, DocumentCapabilities.Rotate);

    /// <inheritdoc />
    public ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ct.ThrowIfCancellationRequested();
        if (((QuarterTurnsClockwise % 4) + 4) % 4 == 0)
        {
            return ValueTask.FromResult<IDocumentCommand?>(null);
        }

        var targets = PdfBatchTargets.Resolve(doc, pageIds);
        return ValueTask.FromResult<IDocumentCommand?>(
            targets.Count == 0 ? null : new PdfRotatePagesCommand(doc, _editor, targets, QuarterTurnsClockwise, Name));
    }
}
