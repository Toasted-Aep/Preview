using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;

namespace PreviewClone.Pdf.Commands;

/// <summary>Shared target resolution of the PDF batch actions.</summary>
internal static class PdfBatchTargets
{
    /// <summary>Returns whether <paramref name="doc"/> is an open, editable PDF with <paramref name="capability"/>.</summary>
    /// <param name="doc">The document.</param>
    /// <param name="capability">The capability the action needs.</param>
    /// <returns>Whether the action applies.</returns>
    public static bool CanEdit(PreviewDocument doc, DocumentCapabilities capability)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return !doc.IsDisposed && !doc.IsReadOnly && doc.Payload is PdfDocState && doc.EngineHandle is IPdfDocumentHandle
               && doc.HasCapability(capability);
    }

    /// <summary>Returns the existing target pages in page order (every page when <paramref name="pageIds"/> is empty).</summary>
    /// <param name="doc">The PDF document.</param>
    /// <param name="pageIds">The router's page ids.</param>
    /// <returns>The page ids.</returns>
    public static IReadOnlyList<Guid> Resolve(PreviewDocument doc, IReadOnlyList<Guid>? pageIds)
    {
        var state = doc.Payload as PdfDocState ?? throw new ArgumentException("The document is not a PDF.", nameof(doc));
        return pageIds is null || pageIds.Count == 0
            ? state.PageOrder.Select(p => p.Id).ToArray()
            : state.GetPageIndices(pageIds).Select(i => state.PageOrder[i].Id).ToArray();
    }
}
