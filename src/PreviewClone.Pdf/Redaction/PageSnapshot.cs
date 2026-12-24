using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Redaction;

/// <summary>
/// A throw-away single-page copy of a page's <em>regenerated</em> content (<c>FPDFPage_GenerateContent</c> followed by
/// <c>FPDF_ImportPagesByIndex</c> into a new document). Parsing the copy shows exactly what a reader will see after the
/// save: where every glyph lands, and which character codes each text object shows. Worker thread only.
/// </summary>
internal sealed unsafe class PageSnapshot : IDisposable
{
    private nint _document;

    private PageSnapshot(nint document)
    {
        _document = document;
    }

    /// <summary>Regenerates a page's content and copies the page into a new document.</summary>
    /// <param name="source">The source document.</param>
    /// <param name="page">The loaded source page.</param>
    /// <param name="pageIndex">Its index.</param>
    /// <returns>The snapshot (dispose it).</returns>
    /// <exception cref="InvalidOperationException">PDFium could not regenerate or copy the page.</exception>
    public static PageSnapshot Take(NativeDocument source, nint page, int pageIndex)
    {
        if (PdfiumNative.FPDFPage_GenerateContent(page) == 0)
        {
            throw new InvalidOperationException($"PDFium could not regenerate the content of page {pageIndex + 1}.");
        }

        var copy = PdfiumNative.FPDF_CreateNewDocument();
        if (copy == 0)
        {
            throw new InvalidOperationException("PDFium could not create a scratch document.");
        }

        var index = pageIndex;
        if (PdfiumNative.FPDF_ImportPagesByIndex(copy, source.Handle, &index, 1, 0) == 0)
        {
            PdfiumNative.FPDF_CloseDocument(copy);
            throw new InvalidOperationException($"PDFium could not copy page {pageIndex + 1}.");
        }

        return new PageSnapshot(copy);
    }

    /// <summary>Re-parses the copy and returns the placement of each top-level image object, in page-object order.</summary>
    /// <returns>The image keys, or <see langword="null"/> when the copy cannot be loaded.</returns>
    public List<PageRedactor.ImageKey>? ObserveImages()
    {
        var page = PdfiumNative.FPDF_LoadPage(_document, 0);
        if (page == 0)
        {
            return null;
        }

        try
        {
            var result = new List<PageRedactor.ImageKey>();
            var count = PdfiumNative.FPDFPage_CountObjects(page);
            for (var i = 0; i < count; i++)
            {
                var item = PdfiumNative.FPDFPage_GetObject(page, i);
                if (item != 0 && PdfiumNative.FPDFPageObj_GetType(item) == PdfiumConstants.PageObjImage)
                {
                    result.Add(PageRedactor.ImageKey.Read(item));
                }
            }

            return result;
        }
        finally
        {
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    /// <summary>Re-parses the copy and returns the glyph slots of each top-level text object, in page-object order.</summary>
    /// <returns>The slots per text object, or <see langword="null"/> when the copy cannot be loaded.</returns>
    public List<List<PageRedactor.Slot>>? ObserveText()
    {
        var page = PdfiumNative.FPDF_LoadPage(_document, 0);
        if (page == 0)
        {
            return null;
        }

        try
        {
            var indices = new Dictionary<nint, int>();
            var count = PdfiumNative.FPDFPage_CountObjects(page);
            for (var i = 0; i < count; i++)
            {
                var item = PdfiumNative.FPDFPage_GetObject(page, i);
                if (item != 0 && PdfiumNative.FPDFPageObj_GetType(item) == PdfiumConstants.PageObjText)
                {
                    indices[item] = indices.Count;
                }
            }

            var result = Enumerable.Range(0, indices.Count).Select(_ => new List<PageRedactor.Slot>()).ToList();
            var textPage = PdfiumNative.FPDFText_LoadPage(page);
            if (textPage == 0)
            {
                return null;
            }

            try
            {
                foreach (var (handle, slots) in PageRedactor.ReadSlots(textPage, h => indices.ContainsKey(h) ? h : 0))
                {
                    result[indices[handle]] = slots;
                }
            }
            finally
            {
                PdfiumNative.FPDFText_ClosePage(textPage);
            }

            return result;
        }
        finally
        {
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    /// <summary>Serializes the single-page copy (its page content exactly as stored after the regeneration).</summary>
    /// <returns>The file bytes.</returns>
    public byte[] SaveToArray() => PdfiumWriter.SaveToArray(_document, PdfiumConstants.SaveNoIncremental);

    /// <summary>Reads the text-showing operations (character codes) of the copy's content.</summary>
    /// <returns>The operations, or <see langword="null"/> when the content cannot be read.</returns>
    public IReadOnlyList<TextShowRecord>? ReadTextShows()
    {
        try
        {
            return TextShowReader.Read(PdfiumWriter.SaveToArray(_document, PdfiumConstants.SaveNoIncremental));
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_document != 0)
        {
            PdfiumNative.FPDF_CloseDocument(_document);
            _document = 0;
        }
    }
}
