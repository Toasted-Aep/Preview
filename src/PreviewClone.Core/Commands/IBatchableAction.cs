using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Commands;

/// <summary>
/// A single-document action (Rotate, Flip, Resize, Crop, ...) that <see cref="BatchCommandRouter"/> can apply to several
/// documents or pages.
/// </summary>
public interface IBatchableAction
{
    /// <summary>Gets the user-facing action name.</summary>
    string Name { get; }

    /// <summary>Returns whether the action applies to <paramref name="doc"/> (others are skipped).</summary>
    /// <param name="doc">The candidate document.</param>
    /// <returns>Whether the action applies.</returns>
    bool AppliesTo(PreviewDocument doc);

    /// <summary>
    /// Creates the command for one document. <paramref name="pageIds"/> lists the target pages
    /// (<see cref="PdfPageRef.Id"/>, in page order); an empty list means the whole document. Return
    /// <see langword="null"/> when there is nothing to do (the item is reported as skipped).
    /// </summary>
    /// <param name="doc">The target document.</param>
    /// <param name="pageIds">The target pages, or empty for the whole document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The command, or <see langword="null"/>.</returns>
    ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct);
}
