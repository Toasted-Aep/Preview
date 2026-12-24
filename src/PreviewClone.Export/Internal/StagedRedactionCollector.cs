using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Documents;

namespace PreviewClone.Export.Internal;

/// <summary>
/// Gathers a PDF document's staged redactions: the <see cref="PdfDocState.StagedRedactions"/> list plus the overlay's
/// staged redaction items (exchanged as <see cref="AnnotationKind.Redact"/> records), de-duplicated by identifier.
/// </summary>
internal static class StagedRedactionCollector
{
    /// <summary>Returns the staged redactions to apply, in page order.</summary>
    /// <param name="document">The PDF document.</param>
    /// <param name="pdf">Its payload.</param>
    /// <param name="logger">Receives a warning for every redaction whose page no longer exists (nothing left to redact).</param>
    /// <returns>The redaction rectangles (empty when nothing is staged).</returns>
    public static IReadOnlyList<RedactionRect> Collect(PreviewDocument document, PdfDocState pdf, ILogger logger)
    {
        var result = new List<RedactionRect>();
        var seen = new HashSet<Guid>();
        var pageIds = new HashSet<Guid>(pdf.PageOrder.Select(p => p.Id));
        foreach (var staged in pdf.StagedRedactions)
        {
            var bounds = staged.BoundsInPagePoints.Normalize();
            if (bounds.IsEmpty || !seen.Add(staged.Id))
            {
                continue;
            }

            if (!pageIds.Contains(staged.PageId))
            {
                logger.LogWarning("Staged redaction {Id} refers to a page that was removed; it is skipped.", staged.Id);
                continue;
            }

            result.Add(staged with { BoundsInPagePoints = bounds });
        }

        foreach (var record in document.Overlay.ToAnnotationRecords())
        {
            if (record.Kind != AnnotationKind.Redact)
            {
                continue;
            }

            var bounds = record.Bounds.Normalize();
            if (bounds.IsEmpty || !seen.Add(record.Id))
            {
                continue;
            }

            if (record.PageIndex < 0 || record.PageIndex >= pdf.PageOrder.Count)
            {
                logger.LogWarning("Staged redaction {Id} is on page {Page}, which no longer exists; it is skipped.", record.Id, record.PageIndex + 1);
                continue;
            }

            result.Add(new RedactionRect(record.Id, pdf.PageOrder[record.PageIndex].Id, bounds));
        }

        return result;
    }
}
