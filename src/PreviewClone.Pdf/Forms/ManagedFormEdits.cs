using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Forms;

/// <summary>
/// AcroForm reads and edits on the file structure for what PDFium's form layer cannot do: inherited <c>/MaxLen</c> of kid
/// widgets and switching a radio group off (PDFium's radio buttons only ever turn on).
/// </summary>
internal static class ManagedFormEdits
{
    private const int MaxDepth = 32;

    /// <summary>Reads an inheritable integer (such as <c>/MaxLen</c>) from a widget or its ancestor fields.</summary>
    /// <param name="reader">The file.</param>
    /// <param name="pageIndex">The widget's page.</param>
    /// <param name="annotIndex">The widget's index in the page's <c>/Annots</c>.</param>
    /// <param name="key">The key.</param>
    /// <returns>The value, or <see langword="null"/>.</returns>
    public static int? ReadInheritedInteger(PdfFileReader reader, int pageIndex, int annotIndex, string key)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var node = ResolveWidget(reader, pageIndex, annotIndex, out _);
        for (var depth = 0; node is not null && depth < MaxDepth; depth++)
        {
            if (reader.Resolve(node[key]) is PdfNumber number)
            {
                return (int)Math.Clamp(number.AsLong, int.MinValue, int.MaxValue);
            }

            node = reader.ResolveDictionary(node["Parent"]);
        }

        return null;
    }

    /// <summary>
    /// Switches the radio group of a widget off: the terminal field's <c>/V</c> and every kid widget's <c>/AS</c> become
    /// <c>/Off</c> (names only, so this is valid for encrypted files too).
    /// </summary>
    /// <param name="update">The update to record the changes in.</param>
    /// <param name="pageIndex">The widget's page.</param>
    /// <param name="annotIndex">The widget's index in the page's <c>/Annots</c>.</param>
    /// <exception cref="InvalidOperationException">The widget is not an indirect object.</exception>
    public static void TurnRadioGroupOff(PdfIncrementalUpdate update, int pageIndex, int annotIndex)
    {
        ArgumentNullException.ThrowIfNull(update);
        var reader = update.Reader;
        var widget = ResolveWidget(reader, pageIndex, annotIndex, out var widgetRef)
            ?? throw new InvalidOperationException("The radio button widget was not found in the file.");
        if (widgetRef is null)
        {
            throw new InvalidOperationException("The radio button widget is not an indirect object and cannot be updated.");
        }

        // The terminal field is the nearest node (the widget itself or an ancestor) carrying the partial name /T.
        var fieldRef = widgetRef;
        var field = widget;
        for (var depth = 0; !field.ContainsKey("T") && depth < MaxDepth && field["Parent"] is PdfReference parentRef
            && reader.ResolveDictionary(parentRef) is { } parent; depth++)
        {
            fieldRef = parentRef;
            field = parent;
        }

        var off = new PdfName("Off");
        field["V"] = off;
        update.Replace(fieldRef.Number, reader.GetObject(fieldRef.Number) ?? field);
        if (reader.Resolve(field["Kids"]) is PdfArray kids)
        {
            foreach (var kid in kids.Items)
            {
                if (kid is PdfReference kidRef && reader.ResolveDictionary(kidRef) is { } kidDict && !kidDict.ContainsKey("T"))
                {
                    kidDict["AS"] = off;
                    update.Replace(kidRef.Number, reader.GetObject(kidRef.Number) ?? kidDict);
                }
            }
        }
        else
        {
            field["AS"] = off;
        }
    }

    private static PdfDictionary? ResolveWidget(PdfFileReader reader, int pageIndex, int annotIndex, out PdfReference? reference)
    {
        reference = null;
        var pages = reader.GetPages();
        if (pageIndex < 0 || pageIndex >= pages.Count || reader.Resolve(pages[pageIndex]["Annots"]) is not PdfArray annots
            || annotIndex < 0 || annotIndex >= annots.Count)
        {
            return null;
        }

        reference = annots[annotIndex] as PdfReference;
        return reader.ResolveDictionary(annots[annotIndex]);
    }
}
