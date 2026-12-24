using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Documents;

/// <summary>
/// One page in a PDF's page order. <see cref="Id"/> is stable across reorder/insert/delete so selections, crop boxes,
/// redactions and bookmarks can refer to pages independently of their index.
/// </summary>
/// <param name="Id">The stable page identifier.</param>
/// <param name="SourcePageIndex">The zero-based index of the page in its source file.</param>
/// <param name="SourceFilePath">The file the page comes from (merged pages), or <see langword="null"/> for the document's own file.</param>
/// <param name="Geometry">The page boxes and rotation.</param>
/// <param name="Label">The logical page label (e.g. "iv"), if the document defines labels.</param>
public sealed record PdfPageRef(Guid Id, int SourcePageIndex, string? SourceFilePath, PdfPageGeometry Geometry, string? Label)
{
    /// <summary>Creates a page reference with a new identifier.</summary>
    /// <param name="sourcePageIndex">The page index in the source file.</param>
    /// <param name="geometry">The page geometry.</param>
    /// <param name="label">The logical label.</param>
    /// <param name="sourceFilePath">The source file for merged pages.</param>
    /// <returns>The page reference.</returns>
    public static PdfPageRef Create(int sourcePageIndex, PdfPageGeometry geometry, string? label = null, string? sourceFilePath = null)
        => new(Guid.NewGuid(), sourcePageIndex, sourceFilePath, geometry, label);
}

/// <summary>A staged (reversible) redaction box; it becomes permanent only on save (Milestone 2 scrubber).</summary>
/// <param name="Id">The redaction identifier.</param>
/// <param name="PageId">The <see cref="PdfPageRef.Id"/> of the page.</param>
/// <param name="BoundsInPagePoints">The area in PDF user space points.</param>
public sealed record RedactionRect(Guid Id, Guid PageId, RectD BoundsInPagePoints);

/// <summary>A user bookmark.</summary>
/// <param name="Id">The bookmark identifier.</param>
/// <param name="PageId">The <see cref="PdfPageRef.Id"/> of the page.</param>
/// <param name="Title">The display title.</param>
/// <param name="Location">The target point in PDF user space, or <see langword="null"/> for the top of the page.</param>
public sealed record PdfBookmark(Guid Id, Guid PageId, string Title, PointD? Location);

/// <summary>A navigation target inside a PDF (hyperlink history, Go to Page, outline clicks).</summary>
/// <param name="PageIndex">The zero-based page index.</param>
/// <param name="Location">The target point in PDF user space, or <see langword="null"/> for the top of the page.</param>
/// <param name="Zoom">The zoom to apply, or <see langword="null"/> to keep the current zoom.</param>
public sealed record PdfDestination(int PageIndex, PointD? Location = null, double? Zoom = null);
