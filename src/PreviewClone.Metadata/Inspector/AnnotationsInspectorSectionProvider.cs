using System.Globalization;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Documents;

namespace PreviewClone.Metadata.Inspector;

/// <summary>
/// The Inspector "Annotations" tab: one row per markup annotation of <see cref="PreviewDocument.Overlay"/> in reading
/// order (page, then top-to-bottom, left-to-right). Row <c>i</c> corresponds to <see cref="GetOrderedRecords"/>[<c>i</c>]
/// so the App can select the annotation when a row is clicked and write edited comments back.
/// </summary>
public sealed class AnnotationsInspectorSectionProvider : IInspectorSectionProvider
{
    /// <inheritdoc/>
    public InspectorTab Tab => InspectorTab.Annotations;

    /// <inheritdoc/>
    public bool AppliesTo(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Kind is DocumentKind.Image or DocumentKind.Pdf;
    }

    /// <summary>Returns the document's annotations in the order of the rows produced by <see cref="Build"/>.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The ordered annotation records.</returns>
    public static IReadOnlyList<AnnotationRecord> GetOrderedRecords(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var records = document.Overlay.ToAnnotationRecords();
        var isPdf = document.Kind == DocumentKind.Pdf;

        // PDF user space is y-up (top of the page = largest Y); image pixels are y-down.
        return records
            .OrderBy(r => r.PageIndex)
            .ThenBy(r => isPdf ? -(r.Bounds.Y + r.Bounds.Height) : r.Bounds.Y)
            .ThenBy(r => r.Bounds.X)
            .ToArray();
    }

    /// <inheritdoc/>
    public IReadOnlyList<InspectorField> Build(PreviewDocument document, DocumentViewState? viewState)
    {
        ArgumentNullException.ThrowIfNull(document);
        var fields = new InspectorFieldBuilder();
        var editable = !document.IsReadOnly;
        var pdf = document.Payload as PdfDocState;
        foreach (var record in GetOrderedRecords(document))
        {
            var group = pdf is null ? "Annotations" : PageGroup(pdf, record.PageIndex);
            fields.AddRow(DisplayName(record.Kind), Summarize(record), editable, group);
        }

        return fields.Build();
    }

    /// <summary>Returns the user-facing name of an annotation kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The name.</returns>
    public static string DisplayName(AnnotationKind kind)
        => kind switch
        {
            AnnotationKind.Highlight => "Highlight",
            AnnotationKind.Underline => "Underline",
            AnnotationKind.StrikeOut => "Strikethrough",
            AnnotationKind.Ink => "Sketch",
            AnnotationKind.Line => "Line",
            AnnotationKind.Arrow => "Arrow",
            AnnotationKind.Square => "Rectangle",
            AnnotationKind.Circle => "Oval",
            AnnotationKind.Polygon => "Polygon",
            AnnotationKind.FreeText => "Text",
            AnnotationKind.Note => "Note",
            AnnotationKind.Stamp => "Signature",
            AnnotationKind.Redact => "Redaction",
            _ => kind.ToString(),
        };

    private static string? Summarize(AnnotationRecord record)
    {
        if (!string.IsNullOrWhiteSpace(record.Contents))
        {
            return record.Contents.Trim();
        }

        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(record.Author))
        {
            parts.Add(record.Author.Trim());
        }

        if (record.Modified is { } modified)
        {
            parts.Add(modified.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static string PageGroup(PdfDocState pdf, int pageIndex)
    {
        var label = pageIndex >= 0 && pageIndex < pdf.PageCount ? pdf.PageOrder[pageIndex].Label : null;
        return string.IsNullOrWhiteSpace(label)
            ? string.Create(CultureInfo.InvariantCulture, $"Page {pageIndex + 1}")
            : "Page " + label;
    }
}
