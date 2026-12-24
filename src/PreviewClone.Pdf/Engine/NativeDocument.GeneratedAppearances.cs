using System.Globalization;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

/// <remarks>
/// <para><b>Appearances PDFium makes up.</b> PDFium writes an appearance stream into every annotation that has none, as soon
/// as it builds the annotation list of a page: for the form view while a page is loaded, and for every rendering that shows
/// annotations. A text loses all the characters there that Helvetica does not have. In a saved file such an appearance would
/// stop other viewers from drawing the annotation themselves.</para>
/// <para>So the annotations without an appearance are noted when a page is loaded, and what PDFium added to them is taken
/// away again before the document is written and when the page is closed. Annotations of this app are left out of this,
/// except a text box: it has no appearance when no font here can show its text.</para>
/// </remarks>
internal sealed unsafe partial class NativeDocument
{
    /// <summary>The key PDFium sets in an annotation when it makes up its appearance (its form view does not set it).</summary>
    private const string PdfiumMarkerKey = "PDFIUM_HasGeneratedAP";

    /// <summary>An annotation that had no appearance when its page was loaded.</summary>
    /// <param name="Index">The index in the page's annotation list.</param>
    /// <param name="IsWidget">Whether it is a form field.</param>
    /// <param name="IsText">Whether it is a text box with characters PDFium leaves out.</param>
    /// <param name="Rect">Its rectangle, which PDFium widens by the line of an ink annotation.</param>
    private sealed record AnnotationWithoutAppearance(int Index, bool IsWidget, bool IsText, FsRectF? Rect)
    {
        /// <summary>Gets or sets the appearance the form view gave a field while the page was loaded.</summary>
        public string? Generated { get; set; }

        /// <summary>Gets or sets a value indicating whether <see cref="ShowMissingTexts"/> wrote an appearance.</summary>
        public bool IsWritten { get; set; }
    }

    /// <summary>Attaches a loaded page to the form view, which must not write into the annotations of the file.</summary>
    /// <param name="cached">The page that was just loaded.</param>
    private void AttachToFormView(CachedPage cached)
    {
        cached.WithoutAppearance = FindAnnotationsWithoutAppearance(cached.Page);
        if (FormHandle == 0)
        {
            return;
        }

        // PDFium makes up no appearance for a hidden annotation. Form fields stay visible: the view has to show them.
        var hidden = new List<(int Index, int Flags)>();
        foreach (var annotation in cached.WithoutAppearance.Where(a => !a.IsWidget))
        {
            WithAnnotation(cached.Page, annotation.Index, annot => HideAnnotation(annot, annotation.Index, hidden));
        }

        try
        {
            PdfiumNative.FORM_OnAfterLoadPage(cached.Page, FormHandle);
        }
        finally
        {
            RestoreAnnotationFlags(cached.Page, hidden);
        }

        foreach (var field in cached.WithoutAppearance.Where(a => a.IsWidget))
        {
            WithAnnotation(cached.Page, field.Index, annot => field.Generated = GetAppearance(annot));
        }
    }

    /// <summary>Takes away what PDFium added to the annotations of the loaded pages (before the document is written).</summary>
    private void RemoveGeneratedAppearances()
    {
        foreach (var cached in _lru.ToArray())
        {
            var fields = RemoveGeneratedAppearances(cached);
            if (fields && cached.Pins == 0 && _pages.TryGetValue(cached.Index, out var node) && ReferenceEquals(node.Value, cached))
            {
                // Only loading a page again gives its form fields an appearance to show.
                _lru.Remove(node);
                _pages.Remove(cached.Index);
                ClosePage(cached);
            }
        }
    }

    /// <summary>Takes away what PDFium added to the annotations of a loaded page.</summary>
    /// <param name="cached">The page.</param>
    /// <returns>Whether a form field lost its appearance.</returns>
    private static bool RemoveGeneratedAppearances(CachedPage cached)
    {
        var fields = false;
        cached.ShowsMissingTexts = false;
        foreach (var annotation in cached.WithoutAppearance)
        {
            WithAnnotation(cached.Page, annotation.Index, annot =>
            {
                // A field the user filled in has another appearance by now.
                var isGenerated = annotation.IsWidget
                    ? annotation.Generated is { } generated && GetAppearance(annot) == generated
                    : annotation.IsWritten || HasKey(annot, PdfiumMarkerKey);
                if (isGenerated && HasKey(annot, "AP") && PdfiumNative.FPDFAnnot_SetAP(annot, PdfiumConstants.AnnotAppearanceNormal, null) != 0)
                {
                    fields |= annotation.IsWidget;
                    annotation.IsWritten = false;
                    if (annotation.Rect is { } rect && !rect.Equals(GetAnnotationRect(annot)))
                    {
                        _ = PdfiumNative.FPDFAnnot_SetRect(annot, &rect);
                    }
                }
            });
        }

        return fields;
    }

    /// <summary>
    /// Forgets the annotations without an appearance after cleaning them; for edits that change the annotation list of a page
    /// and load it again afterwards.
    /// </summary>
    /// <param name="page">The page.</param>
    private void ReleaseGeneratedAppearances(nint page)
    {
        if (_lru.FirstOrDefault(c => c.Page == page) is { } cached)
        {
            RemoveGeneratedAppearances(cached);
            cached.WithoutAppearance = [];
        }
    }

    /// <summary>
    /// Lets PDFium make up the missing appearances of a loaded page. The records are read from them: without one PDFium
    /// reports a colour for every annotation, also for one whose file names none.
    /// </summary>
    /// <param name="index">The page index.</param>
    private void PrepareForReading(int index)
    {
        if (!_pages.TryGetValue(index, out var node) || node.Value.WithoutAppearance.All(a => a.IsWidget))
        {
            return;
        }

        foreach (var annotation in node.Value.WithoutAppearance.Where(a => a.IsWritten))
        {
            WithAnnotation(node.Value.Page, annotation.Index, annot => PdfiumNative.FPDFAnnot_SetAP(annot, PdfiumConstants.AnnotAppearanceNormal, null));
            annotation.IsWritten = false;
        }

        node.Value.ShowsMissingTexts = false;
        EnsureAppearanceStreams(node.Value.Page);
    }

    /// <summary>
    /// Gives the text boxes without an appearance one that shows their whole text, for a rendering or before flattening. Only
    /// the texts PDFium would show in parts; <see cref="RemoveGeneratedAppearances()"/> takes them away again.
    /// </summary>
    /// <param name="index">The page index.</param>
    private void ShowMissingTexts(int index)
    {
        if (!_pages.TryGetValue(index, out var node) || node.Value.ShowsMissingTexts || !node.Value.WithoutAppearance.Any(a => a.IsText))
        {
            return;
        }

        PrepareForReading(index);
        node.Value.ShowsMissingTexts = true;
        foreach (var annotation in node.Value.WithoutAppearance.Where(a => a.IsText))
        {
            WithAnnotation(node.Value.Page, annotation.Index, annot =>
            {
                if (ReadAnnotation(annot, index, annotation.Index) is not { } record)
                {
                    return;
                }

                var appearance = AppearanceStreams.FreeText(
                    record.Bounds,
                    record.Contents,
                    ReadDefaultFontSize(annot) ?? DefaultFreeTextFontSize,
                    0,
                    record.Stroke.WithAlpha(255),
                    record.Fill?.WithAlpha(255),
                    record.HasBorder ? record.StrokeWidth : 0,
                    record.BorderColor?.WithAlpha(255),
                    wrap: true);
                if (appearance is { FontResourceName: null })
                {
                    SetAppearance(annot, appearance.Content);
                    annotation.IsWritten = true;
                }
            });
        }
    }

    private static List<AnnotationWithoutAppearance> FindAnnotationsWithoutAppearance(nint page)
    {
        var result = new List<AnnotationWithoutAppearance>();
        var count = PdfiumNative.FPDFPage_GetAnnotCount(page);
        for (var i = 0; i < count; i++)
        {
            WithAnnotation(page, i, annot =>
            {
                var subtype = PdfiumNative.FPDFAnnot_GetSubtype(annot);
                if (!HasKey(annot, "AP") && subtype != PdfiumConstants.AnnotLink && (subtype == PdfiumConstants.AnnotFreeText || !HasKey(annot, StrokeKey)))
                {
                    var isText = subtype == PdfiumConstants.AnnotFreeText && !AppearanceStreams.IsWinAnsi(GetString(annot, "Contents"));
                    result.Add(new AnnotationWithoutAppearance(i, subtype == PdfiumConstants.AnnotWidget, isText, GetAnnotationRect(annot)));
                }
            });
        }

        return result;
    }

    private static FsRectF? GetAnnotationRect(nint annot)
    {
        FsRectF rect;
        return PdfiumNative.FPDFAnnot_GetRect(annot, &rect) != 0 ? rect : null;
    }

    private static void WithAnnotation(nint page, int index, Action<nint> action)
    {
        var annot = PdfiumNative.FPDFPage_GetAnnot(page, index);
        if (annot == 0)
        {
            return;
        }

        try
        {
            action(annot);
        }
        finally
        {
            PdfiumNative.FPDFPage_CloseAnnot(annot);
        }
    }

    private static void HideAnnotation(nint annot, int index, List<(int Index, int Flags)> hidden)
    {
        var flags = PdfiumNative.FPDFAnnot_GetFlags(annot);
        if ((flags & PdfiumConstants.AnnotFlagHidden) == 0 && PdfiumNative.FPDFAnnot_SetFlags(annot, flags | PdfiumConstants.AnnotFlagHidden) != 0)
        {
            hidden.Add((index, flags));
        }
    }

    private static bool HasKey(nint annot, string key)
    {
        fixed (byte* name = NativeText.Utf8Z(key))
        {
            return PdfiumNative.FPDFAnnot_HasKey(annot, name) != 0;
        }
    }

    /// <summary>Reads the font size of a default appearance string (<c>/Helv 12 Tf</c>).</summary>
    private static double? ReadDefaultFontSize(nint annot)
    {
        var tokens = GetString(annot, "DA")?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        var operation = Array.LastIndexOf(tokens, "Tf");
        return operation > 0 && double.TryParse(tokens[operation - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var size) && size is > 0 and <= 1000 ? size : null;
    }
}
