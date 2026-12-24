using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Redaction;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>One extracted character with its tight box and origin.</summary>
public sealed record CharBox(string Text, RectD Box, PointD Origin);

/// <summary>Shared helpers for the redaction tests.</summary>
internal static class RedactionTestHelpers
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Applies redactions given as (page index, rectangle) pairs.</summary>
    public static Task<RedactionReport> RedactAsync(PdfiumDocumentHandle handle, params (int Page, RectD Rect)[] rects)
        => RedactAsync(handle, RedactionOptions.Default, rects);

    /// <summary>Applies redactions with explicit options.</summary>
    public static Task<RedactionReport> RedactAsync(PdfiumDocumentHandle handle, RedactionOptions options, params (int Page, RectD Rect)[] rects)
    {
        var order = Enumerable.Range(0, handle.PageCount).Select(_ => Guid.NewGuid()).ToArray();
        var redactions = rects.Select(r => new RedactionRect(Guid.NewGuid(), order[r.Page], r.Rect)).ToList();
        return new PdfiumRedactionService().ApplyAsync(handle, redactions, options with { PageOrder = order }, Ct);
    }

    /// <summary>Returns the union of the search-hit quads of a (case-sensitive) phrase on a page.</summary>
    public static async Task<RectD> FindAsync(PdfiumDocumentHandle handle, int page, string phrase)
    {
        var hits = await handle.SearchAsync(phrase, new PdfSearchOptions(MatchCase: true, PageIndices: [page]), Ct);
        Assert.True(hits.Count > 0, $"'{phrase}' was not found on page {page}.");
        return hits[0].Quads.Aggregate((a, b) => a.Union(b));
    }

    /// <summary>Reads every non-generated character of a page with its tight box and origin.</summary>
    public static Task<List<CharBox>> ReadCharsAsync(PdfiumDocumentHandle handle, int page)
        => handle.InvokeAsync(d => ReadChars(d, page), Ct);

    /// <summary>Saves (optionally sanitized), reopens and returns the reopened handle and the saved bytes.</summary>
    public static async Task<(PdfiumDocumentHandle Handle, byte[] Bytes)> SaveAndReopenAsync(PdfFixture fixture, PdfiumDocumentHandle handle, bool sanitize = true)
    {
        var path = fixture.NewPath("redacted.pdf");
        await fixture.Editor.SaveAsync(handle, path, new PdfSaveOptions { Sanitize = sanitize }, Ct);
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        var reopened = await fixture.OpenAsync(path);
        return (fixture.Handle(reopened), bytes);
    }

    /// <summary>Asserts that every character outside the redactions survived with its box within 0.5 pt.</summary>
    public static void AssertSurvivorsUnmoved(IReadOnlyList<CharBox> before, IReadOnlyList<CharBox> after, IReadOnlyList<RectD> redactions)
    {
        foreach (var c in before)
        {
            if (string.IsNullOrWhiteSpace(c.Text) || redactions.Any(r => Overlaps(r, c.Box)))
            {
                continue;
            }

            var match = after.FirstOrDefault(a => a.Text == c.Text && Near(a.Box, c.Box, 0.5));
            Assert.True(match is not null, $"'{c.Text}' at {c.Box} moved or vanished.");
        }
    }

    /// <summary>Asserts that no character box intersects a redaction.</summary>
    public static void AssertNothingUnder(IReadOnlyList<CharBox> chars, IReadOnlyList<RectD> redactions)
    {
        var leaked = chars.Where(c => !c.Box.IsEmpty && redactions.Any(r => Overlaps(r, c.Box))).ToList();
        Assert.True(leaked.Count == 0, "Characters remain under a redaction: " + string.Concat(leaked.Select(c => c.Text)));
    }

    /// <summary>Lists the top-level page objects of a page as (type, bounds, fill colour).</summary>
    public static Task<List<(int Type, RectD Bounds, (uint R, uint G, uint B, uint A) Fill)>> ReadObjectsAsync(PdfiumDocumentHandle handle, int page)
        => handle.InvokeAsync(d => ReadObjects(d, page), Ct);

    private static unsafe List<(int Type, RectD Bounds, (uint R, uint G, uint B, uint A) Fill)> ReadObjects(NativeDocument d, int page)
    {
                var p = d.GetPage(page);
                var list = new List<(int, RectD, (uint, uint, uint, uint))>();
                for (var i = 0; i < PdfiumNative.FPDFPage_CountObjects(p); i++)
                {
                    var o = PdfiumNative.FPDFPage_GetObject(p, i);
                    float l, b, r, t;
                    PdfiumNative.FPDFPageObj_GetBounds(o, &l, &b, &r, &t);
                    uint cr = 0, cg = 0, cb = 0, ca = 0;
                    PdfiumNative.FPDFPageObj_GetFillColor(o, &cr, &cg, &cb, &ca);
                    list.Add((PdfiumNative.FPDFPageObj_GetType(o), RectD.FromLTRB(l, b, r, t), (cr, cg, cb, ca)));
                }

                return list;
    }

    public static bool Overlaps(RectD a, RectD b) => RedactionGeometry.Overlaps(a, b);

    private static bool Near(RectD a, RectD b, double tolerance)
        => Math.Abs(a.Left - b.Left) <= tolerance && Math.Abs(a.Right - b.Right) <= tolerance && Math.Abs(a.Top - b.Top) <= tolerance && Math.Abs(a.Bottom - b.Bottom) <= tolerance;

    private static unsafe List<CharBox> ReadChars(NativeDocument document, int page)
    {
        var textPage = document.GetTextPage(page);
        var chars = new List<CharBox>();
        var count = PdfiumNative.FPDFText_CountChars(textPage);
        for (var i = 0; i < count; i++)
        {
            if (PdfiumNative.FPDFText_IsGenerated(textPage, i) == 1)
            {
                continue;
            }

            double l, r, b, t, x, y;
            PdfiumNative.FPDFText_GetCharBox(textPage, i, &l, &r, &b, &t);
            PdfiumNative.FPDFText_GetCharOrigin(textPage, i, &x, &y);
            var unicode = PdfiumNative.FPDFText_GetUnicode(textPage, i);
            chars.Add(new CharBox(((char)unicode).ToString(), RectD.FromLTRB(l, b, r, t), new PointD(x, y)));
        }

        return chars;
    }
}
