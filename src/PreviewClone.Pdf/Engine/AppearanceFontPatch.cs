using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Engine;

/// <summary>
/// Adds the <c>/Resources</c> (a Helvetica font with WinAnsi encoding plus <c>/Differences</c> for other characters, and the
/// graphics states that set opacities) to the FreeText appearance streams written through <c>FPDFAnnot_SetAP</c>, which cannot
/// write resources. Only dictionaries of names and numbers are added to existing stream objects, so the edit is valid for
/// encrypted files too.
/// </summary>
internal static class AppearanceFontPatch
{
    /// <summary>Records the resource additions for the pending appearances of a page.</summary>
    /// <param name="update">The update.</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="pending">The appearances written by <see cref="NativeDocument.ReplaceMarkupAnnotations"/>.</param>
    /// <returns>The number of appearance streams updated.</returns>
    public static int Apply(PdfIncrementalUpdate update, int pageIndex, IReadOnlyList<PendingAppearanceResources> pending)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(pending);
        var reader = update.Reader;
        var pages = reader.GetPages();
        if (pageIndex < 0 || pageIndex >= pages.Count || reader.Resolve(pages[pageIndex]["Annots"]) is not PdfArray annots)
        {
            return 0;
        }

        var updated = 0;
        foreach (var item in pending)
        {
            if (item.AnnotIndex < 0 || item.AnnotIndex >= annots.Count
                || reader.ResolveDictionary(annots[item.AnnotIndex]) is not { } annot
                || reader.ResolveDictionary(annot["AP"]) is not { } ap
                || ap["N"] is not PdfReference normalRef
                || reader.GetObject(normalRef.Number) is not PdfStream stream)
            {
                continue;
            }

            stream.Dictionary["Resources"] = CreateResources(item.Differences, item.Alphas);
            update.Replace(normalRef.Number, stream);
            updated++;
        }

        return updated;
    }

    /// <summary>Creates the resource dictionary of a generated FreeText appearance.</summary>
    /// <param name="differences">The codes outside WinAnsi and their glyph names; <see langword="null"/> for no font.</param>
    /// <param name="alphas">The opacities the appearance selects.</param>
    /// <returns>The dictionary.</returns>
    public static PdfDictionary CreateResources(IReadOnlyList<(int Code, string GlyphName)>? differences, IReadOnlyList<byte> alphas)
    {
        ArgumentNullException.ThrowIfNull(alphas);
        var resources = new PdfDictionary { ["ProcSet"] = new PdfArray([new PdfName("PDF"), new PdfName("Text")]) };
        if (differences is not null)
        {
            resources["Font"] = new PdfDictionary { [AppearanceStreams.FontResourceName] = CreateFont(differences) };
        }

        if (alphas.Count > 0)
        {
            var states = new PdfDictionary();
            foreach (var alpha in alphas)
            {
                states[AppearanceStreams.OpacityResourceName(alpha)] = new PdfDictionary
                {
                    ["Type"] = new PdfName("ExtGState"),
                    ["CA"] = new PdfNumber(Math.Round(alpha / 255.0, 4), false),
                    ["ca"] = new PdfNumber(Math.Round(alpha / 255.0, 4), false),
                };
            }

            resources["ExtGState"] = states;
        }

        return resources;
    }

    private static PdfDictionary CreateFont(IReadOnlyList<(int Code, string GlyphName)> differences)
    {
        var font = new PdfDictionary
        {
            ["Type"] = new PdfName("Font"),
            ["Subtype"] = new PdfName("Type1"),
            ["BaseFont"] = new PdfName("Helvetica"),
        };
        if (differences.Count == 0)
        {
            font["Encoding"] = new PdfName("WinAnsiEncoding");
        }
        else
        {
            var array = new PdfArray();
            foreach (var (code, name) in differences.OrderBy(d => d.Code))
            {
                array.Items.Add(new PdfNumber(code, true));
                array.Items.Add(new PdfName(name));
            }

            font["Encoding"] = new PdfDictionary
            {
                ["Type"] = new PdfName("Encoding"),
                ["BaseEncoding"] = new PdfName("WinAnsiEncoding"),
                ["Differences"] = array,
            };
        }

        return font;
    }
}
