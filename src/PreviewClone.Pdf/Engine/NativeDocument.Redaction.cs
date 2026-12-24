using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Redaction;

namespace PreviewClone.Pdf.Engine;

internal sealed unsafe partial class NativeDocument
{
    private readonly List<string> _redactedText = [];

    /// <summary>Gets the text removed by <see cref="Redact"/> so far (a sanitized save scrubs repeats of it).</summary>
    internal IReadOnlyList<string> RedactedText => _redactedText;

    /// <summary>Gets a value indicating whether <see cref="Redact"/> has changed this document.</summary>
    internal bool IsRedacted { get; private set; }

    /// <summary>Takes over the managed state of a document this one replaces (reload after a file-structure edit).</summary>
    /// <param name="previous">The document being replaced.</param>
    internal void AdoptStateFrom(NativeDocument previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        _redactedText.AddRange(previous._redactedText);
        IsRedacted |= previous.IsRedacted;
    }

    /// <summary>
    /// Permanently redacts pages (M2-DESIGN §4) through <see cref="PageRedactor"/>. Every page's content is regenerated,
    /// and the page cache is dropped afterwards so pages, text pages and form views reload from the edited document.
    /// </summary>
    /// <param name="pages">The redaction rectangles (PDF user space) per page index.</param>
    /// <param name="options">The options.</param>
    /// <param name="ct">A cancellation token, checked between pages and phases.</param>
    /// <returns>The combined report.</returns>
    public RedactionReport Redact(IReadOnlyDictionary<int, IReadOnlyList<RectD>> pages, RedactionOptions options, CancellationToken ct)
    {
        EnsureAlive();
        var report = RedactionReport.Empty;
        try
        {
            foreach (var (index, rects) in pages.OrderBy(p => p.Key))
            {
                ct.ThrowIfCancellationRequested();
                IsRedacted = true;
                using var pin = PinPage(index);
                DiscardTextPage(index);
                ReleaseGeneratedAppearances(pin.Page);
                var redactor = new PageRedactor(this, pin.Page, index, rects, options);
                var pageReport = redactor.Run(ct);
                _redactedText.AddRange(redactor.RedactedText);
                if (PdfiumNative.FPDFPage_GenerateContent(pin.Page) == 0)
                {
                    throw new InvalidOperationException($"PDFium could not regenerate the content of page {index + 1}.");
                }

                report = report.Combine(pageReport);
            }
        }
        finally
        {
            InvalidatePages();
        }

        return report;
    }

    /// <summary>
    /// Returns everything a page shows as text, the appearances of its annotations and form fields included. It draws them
    /// into the page, so it is meant for private copies.
    /// </summary>
    /// <param name="index">The page index.</param>
    /// <returns>The text.</returns>
    public string ReadShownText(int index)
    {
        var page = GetPage(index);
        if (PdfiumNative.FPDFPage_GetAnnotCount(page) > 0 && PdfiumNative.FPDFPage_Flatten(page, 0 /* FLAT_NORMALDISPLAY */) != PdfiumConstants.FlattenFail)
        {
            InvalidatePages();
        }

        return GetPageText(index).Text;
    }

    /// <summary>Closes the cached text page of a page (its object handles become invalid when text objects change).</summary>
    /// <param name="index">The page index.</param>
    private void DiscardTextPage(int index)
    {
        if (_pages.TryGetValue(index, out var node) && node.Value.TextPage != 0)
        {
            PdfiumNative.FPDFText_ClosePage(node.Value.TextPage);
            node.Value.TextPage = 0;
        }

        _texts.Remove(index);
    }
}
