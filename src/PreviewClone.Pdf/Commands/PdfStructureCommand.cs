using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Pdf.Engine;

namespace PreviewClone.Pdf.Commands;

/// <summary>
/// Base class of the undoable PDF page-structure commands. Each command mutates the native document through
/// <see cref="IPdfStructureEditor"/> and then mirrors the change in <see cref="PdfDocState.PageOrder"/> /
/// <see cref="PdfDocState.CropBoxes"/>, so the payload always describes the native page order.
/// </summary>
/// <remarks>
/// Targets are identified by <see cref="PdfPageRef.Id"/> and resolved to indices when the command runs, so commands stay
/// correct when other commands changed the order in between. Continuations deliberately keep the caller's
/// synchronization context: payload collections are bound to the UI.
/// </remarks>
public abstract class PdfStructureCommand : DocumentCommand
{
    /// <summary>Initializes the command.</summary>
    /// <param name="document">The PDF document (opened by the PDFium engine).</param>
    /// <param name="editor">The structure editor.</param>
    /// <param name="description">The undo menu text.</param>
    protected PdfStructureCommand(PreviewDocument document, IPdfStructureEditor editor, string description)
        : base(description, CommandCategory.Structural)
    {
        ArgumentNullException.ThrowIfNull(document);
        Document = document;
        Editor = editor ?? throw new ArgumentNullException(nameof(editor));
        State = document.Payload as PdfDocState ?? throw new ArgumentException("The document is not a PDF.", nameof(document));
        Handle = document.EngineHandle as IPdfDocumentHandle
            ?? throw new ArgumentException("The PDF document has no open engine handle.", nameof(document));
    }

    /// <summary>Gets the document.</summary>
    public PreviewDocument Document { get; }

    /// <summary>Gets the payload kept in sync with the native document.</summary>
    protected PdfDocState State { get; }

    /// <summary>Gets the native document handle.</summary>
    protected IPdfDocumentHandle Handle { get; }

    /// <summary>Gets the structure editor.</summary>
    protected IPdfStructureEditor Editor { get; }

    /// <summary>Returns the PDFium handle (snapshot-based undo needs it).</summary>
    /// <returns>The handle.</returns>
    /// <exception cref="InvalidOperationException">The handle belongs to another engine.</exception>
    protected PdfiumDocumentHandle RequirePdfiumHandle()
        => Handle as PdfiumDocumentHandle
           ?? throw new InvalidOperationException("Snapshot-based undo requires a document opened by the PDFium engine.");

    /// <summary>Resolves page ids to current indices (page order; unknown ids are ignored).</summary>
    /// <param name="pageIds">The ids.</param>
    /// <returns>The indices.</returns>
    /// <exception cref="InvalidOperationException">None of the pages exists any more.</exception>
    protected IReadOnlyList<int> ResolveIndices(IReadOnlyList<Guid> pageIds)
    {
        var indices = State.GetPageIndices(pageIds);
        if (indices.Count == 0)
        {
            throw new InvalidOperationException("None of the target pages exists in the document.");
        }

        return indices;
    }

    /// <summary>Rearranges <see cref="PdfDocState.PageOrder"/> so position <c>i</c> holds the page previously at <c>order[i]</c>.</summary>
    /// <param name="order">The permutation.</param>
    protected void ApplyOrder(IReadOnlyList<int> order)
    {
        var pages = order.Select(i => State.PageOrder[i]).ToArray();
        for (var target = 0; target < pages.Length; target++)
        {
            var current = State.PageOrder.IndexOf(pages[target]);
            if (current != target)
            {
                State.PageOrder.Move(current, target);
            }
        }
    }
}
