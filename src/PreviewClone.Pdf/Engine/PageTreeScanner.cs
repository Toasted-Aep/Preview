using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Engine;

/// <summary>What the page-tree scan found for one page.</summary>
/// <param name="Geometry">
/// The boxes and rotation read from the page dictionary (with <c>/Parent</c> inheritance), or <see langword="null"/> when the
/// page has no usable <c>/MediaBox</c> (PDFium's own reading then derives the boxes from the page size).
/// </param>
/// <param name="MayHaveMarkup">
/// Whether the page's <c>/Annots</c> may hold an annotation the overlay imports (a markup subtype, or an entry the scan could
/// not resolve); pages with only links, widgets and popups report <see langword="false"/>.
/// </param>
internal readonly record struct ScannedPage(PdfPageGeometry? Geometry, bool MayHaveMarkup);

/// <summary>
/// Lazy open (MILESTONES "PDF viewing"): reads every page's boxes, rotation and annotation subtypes straight from the
/// page tree with the managed <see cref="PdfFileReader"/>, so opening never has to load (and therefore content-parse) a
/// page through PDFium just to learn its size or whether it carries markup. The engine verifies each result against
/// PDFium's cheap <c>FPDF_GetPageSizeByIndexF</c> and falls back to a full page load for any page that disagrees, and to
/// the eager path for the whole document when the scan fails (damaged page tree, page dictionaries in encrypted object
/// streams, unusually large files).
/// </summary>
internal static class PageTreeScanner
{
    /// <summary>Files above this size are not copied for scanning (the eager path is used instead).</summary>
    public const long MaxScanBytes = 256L * 1024 * 1024;

    /// <summary>The <c>/Subtype</c> names the overlay imports (see <c>NativeDocument.IsManagedSubtype</c>).</summary>
    private static readonly HashSet<string> s_markupSubtypes = new(StringComparer.Ordinal)
    {
        "Text", "FreeText", "Line", "Square", "Circle", "Polygon", "Highlight", "Underline", "StrikeOut", "Stamp", "Ink",
    };

    /// <summary>
    /// Scans the page tree of a PDF file. The caller must discard the result when its page count differs from PDFium's
    /// (the two parsers then disagree about the page tree).
    /// </summary>
    /// <param name="data">The file bytes.</param>
    /// <param name="ct">Checked between pages.</param>
    /// <returns>One entry per page in document order, or <see langword="null"/> when the file cannot be scanned reliably.</returns>
    public static IReadOnlyList<ScannedPage>? TryScan(byte[] data, CancellationToken ct = default) => TryScan(data, null, ct, out _);

    /// <summary>Scans the page tree of a PDF file and looks for structures PDFium must not get to see.</summary>
    /// <param name="data">The file bytes.</param>
    /// <param name="password">The password, for the objects an encrypted file keeps in object streams.</param>
    /// <param name="ct">Checked between pages.</param>
    /// <param name="findings">What was found (<see cref="HostileContent"/>).</param>
    /// <returns>One entry per page in document order, or <see langword="null"/> when the file cannot be scanned reliably.</returns>
    public static IReadOnlyList<ScannedPage>? TryScan(byte[] data, string? password, CancellationToken ct, out HostileFindings findings)
    {
        ArgumentNullException.ThrowIfNull(data);
        findings = HostileFindings.None;
        try
        {
            var reader = PdfFileReader.Open(data, password, PdfWorkBudget.ForObjects(data.Length, ct));
            findings = new HostileFindings(HostileContent.CanReadForm(reader, ct), null);
            if (reader.UsedRecovery && !HostileContent.CanRebuild(data))
            {
                findings = findings with { Refusal = "it is damaged in a way that would keep the app busy for a very long time" };
                return null;
            }

            var pages = CollectPages(reader);
            if (!HostileContent.CanReadFonts(reader, pages ?? reader.GetPages(), ct))
            {
                findings = findings with { Refusal = "one of its fonts has a table that would keep the app busy for a very long time" };
                return null;
            }

            if (reader.UsedRecovery || pages is not { Count: > 0 })
            {
                return null;
            }

            var result = new ScannedPage[pages.Count];
            for (var i = 0; i < pages.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                result[i] = new ScannedPage(ReadGeometry(reader, pages[i]), MayHaveMarkup(reader, pages[i]));
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or ArgumentException or InvalidOperationException
            or IndexOutOfRangeException or NotSupportedException or OverflowException or IOException)
        {
            if (!HostileContent.CanRebuild(data))
            {
                findings = findings with { Refusal = "it is damaged in a way that would keep the app busy for a very long time" };
            }

            return null;
        }
    }

    /// <summary>
    /// Collects the leaf pages the way PDFium's page tree traversal sees them: a node with <c>/Kids</c> is an intermediate
    /// node (whatever its <c>/Type</c>), anything else is a page. Irregular trees, where PDFium's <c>/Count</c>-driven
    /// traversal could map indices differently (a missing or wrong <c>/Count</c>, an unresolvable kid, a cycle, a page
    /// listed twice), are rejected so the caller falls back to loading pages through PDFium.
    /// </summary>
    /// <param name="reader">The reader.</param>
    /// <returns>The pages in document order, or <see langword="null"/> when the tree is irregular.</returns>
    internal static List<PdfDictionary>? CollectPages(PdfFileReader reader)
    {
        if (reader.GetCatalog() is not { } catalog || reader.ResolveDictionary(catalog["Pages"]) is not { } root)
        {
            return null;
        }

        var pages = new List<PdfDictionary>();
        var visited = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        return Walk(root, 0) ? pages : null;

        bool Walk(PdfDictionary node, int depth)
        {
            if (depth > 64 || !visited.Add(node) || reader.Resolve(node["Kids"]) is not PdfArray kids)
            {
                return false;
            }

            var before = pages.Count;
            foreach (var kid in kids.Items)
            {
                if (reader.ResolveDictionary(kid) is not { } child)
                {
                    return false;
                }

                if (child.ContainsKey("Kids"))
                {
                    if (!Walk(child, depth + 1))
                    {
                        return false;
                    }
                }
                else if (visited.Add(child))
                {
                    pages.Add(child);
                }
                else
                {
                    return false;
                }
            }

            return reader.Resolve(node["Count"]) is PdfNumber count && count.AsLong == pages.Count - before;
        }
    }

    /// <summary>Reads the geometry the same way <c>NativeDocument.ReadGeometry</c> reads it through PDFium.</summary>
    /// <param name="reader">The reader.</param>
    /// <param name="page">The page dictionary.</param>
    /// <returns>The geometry, or <see langword="null"/> when there is no <c>/MediaBox</c> array.</returns>
    internal static PdfPageGeometry? ReadGeometry(PdfFileReader reader, PdfDictionary page)
    {
        if (ReadBox(reader, reader.GetInherited(page, "MediaBox")) is not { } media)
        {
            return null;
        }

        RectD? crop = null;
        if (ReadBox(reader, reader.GetInherited(page, "CropBox")) is { } box && !box.IsEmpty && !box.IsNear(media, 0.01))
        {
            crop = box;
        }

        var rotate = reader.GetInherited(page, "Rotate") is PdfNumber number && double.IsFinite(number.Value)
            ? (int)Math.Clamp(Math.Truncate(number.Value), int.MinValue, int.MaxValue)
            : 0;
        var quarterTurns = (rotate / 90) % 4;
        if (quarterTurns < 0)
        {
            quarterTurns += 4;
        }

        return new PdfPageGeometry(media, crop, PageRotationExtensions.FromDegrees(quarterTurns * 90));
    }

    /// <summary>Returns whether a page's annotations may include one the overlay imports.</summary>
    /// <param name="reader">The reader.</param>
    /// <param name="page">The page dictionary.</param>
    /// <returns>Whether the page must be loaded to import its markup.</returns>
    internal static bool MayHaveMarkup(PdfFileReader reader, PdfDictionary page)
    {
        var annots = page["Annots"];
        if (annots is null || annots is PdfNull)
        {
            return false;
        }

        var resolvedAnnots = reader.Resolve(annots);
        if (resolvedAnnots is null)
        {
            // A reference the managed reader cannot resolve (e.g. inside an encrypted object stream): let PDFium decide.
            return annots is PdfReference;
        }

        if (resolvedAnnots is not PdfArray array)
        {
            return false; // PDFium ignores a non-array /Annots as well.
        }

        foreach (var item in array.Items)
        {
            var resolved = reader.Resolve(item);
            if (resolved is PdfNull)
            {
                continue;
            }

            if (resolved is not PdfDictionary annotation)
            {
                // PDFium counts only dictionaries, but an entry the managed reader cannot resolve might be one.
                if (item is PdfReference)
                {
                    return true;
                }

                continue;
            }

            if (reader.Resolve(annotation["Subtype"]) is PdfName subtype && s_markupSubtypes.Contains(subtype.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static RectD? ReadBox(PdfFileReader reader, PdfObject? value)
    {
        if (value is not PdfArray array)
        {
            return null;
        }

        // PDFium reads elements 0–3 (missing or non-numeric ones as 0).
        Span<double> v = stackalloc double[4];
        for (var i = 0; i < 4; i++)
        {
            v[i] = i < array.Count && reader.Resolve(array[i]) is PdfNumber n && double.IsFinite(n.Value) ? (float)n.Value : 0;
        }

        return RectD.FromLTRB(v[0], v[1], v[2], v[3]).Normalize();
    }
}
