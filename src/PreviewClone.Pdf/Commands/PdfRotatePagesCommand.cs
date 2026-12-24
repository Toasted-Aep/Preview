using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;

namespace PreviewClone.Pdf.Commands;

/// <summary>Rotates pages by quarter turns (<c>/Rotate</c>). Undo rotates back by the exact inverse.</summary>
public sealed class PdfRotatePagesCommand : PdfStructureCommand
{
    private readonly Guid[] _pageIds;

    /// <summary>Initializes the command.</summary>
    /// <param name="document">The PDF document.</param>
    /// <param name="editor">The structure editor.</param>
    /// <param name="pageIds">The pages to rotate.</param>
    /// <param name="quarterTurnsClockwise">The quarter turns (negative = counter-clockwise).</param>
    /// <param name="description">The undo menu text (defaults to Rotate Left/Right).</param>
    public PdfRotatePagesCommand(PreviewDocument document, IPdfStructureEditor editor, IReadOnlyList<Guid> pageIds, int quarterTurnsClockwise, string? description = null)
        : base(document, editor, description ?? (quarterTurnsClockwise < 0 ? "Rotate Left" : "Rotate Right"))
    {
        ArgumentNullException.ThrowIfNull(pageIds);
        _pageIds = [.. pageIds.Distinct()];
        QuarterTurnsClockwise = quarterTurnsClockwise;
    }

    /// <summary>Gets the rotation applied by <see cref="ExecuteAsync"/>.</summary>
    public int QuarterTurnsClockwise { get; }

    /// <inheritdoc />
    public override ValueTask ExecuteAsync(CancellationToken ct) => RotateAsync(QuarterTurnsClockwise, ct);

    /// <inheritdoc />
    public override ValueTask UndoAsync(CancellationToken ct) => RotateAsync(-QuarterTurnsClockwise, ct);

    private async ValueTask RotateAsync(int quarterTurns, CancellationToken ct)
    {
        var indices = ResolveIndices(_pageIds);
        await Editor.RotatePagesAsync(Handle, indices, quarterTurns, ct);
        foreach (var index in indices)
        {
            var page = State.PageOrder[index];
            State.PageOrder[index] = page with { Geometry = page.Geometry.RotatedBy(quarterTurns) };
        }
    }
}
