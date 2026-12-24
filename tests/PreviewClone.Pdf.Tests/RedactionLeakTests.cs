using System.Text;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Redaction;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.RedactionTestHelpers;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Acceptance tests for the places redacted content used to survive a sanitized save (form widgets reachable from the
/// AcroForm, annotations referenced by the structure tree, outline / document information / XMP / thumbnails) and for the
/// page content the redactor used to damage (inline images, stencil masks). Every fixture is written by hand here.
/// </summary>
public sealed class RedactionLeakTests(PdfFixture fixture)
{
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FormWidgetsUnderARedaction_AreDeletedWithTheirAppearanceAndField()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Reserve();
        var font = b.Add(Helvetica);
        var content = b.Add(PdfByteBuilder.Stream("BT /F1 12 Tf 100 700 Td (KEEP THIS LINE) Tj ET"));
        var merged = b.Reserve();
        var parentField = b.Reserve();
        var kid = b.Reserve();
        var ap1 = b.Add(Appearance(font, "WIDGETSECRET77"));
        var ap2 = b.Add(Appearance(font, "KIDSECRET55"));
        b.Set(merged, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (acct) /V (WIDGETSECRET77) /Rect [100 600 300 620] /P {page} 0 R /AP << /N {ap1} 0 R >> /F 4 >>");
        b.Set(parentField, $"<< /FT /Tx /T (ssn) /V (KIDSECRET55) /Kids [{kid} 0 R] >>");
        b.Set(kid, $"<< /Type /Annot /Subtype /Widget /Parent {parentField} 0 R /Rect [100 560 300 580] /P {page} 0 R /AP << /N {ap2} 0 R >> /F 4 >>");
        b.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {content} 0 R /Annots [{merged} 0 R {kid} 0 R] >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /AcroForm << /Fields [{merged} 0 R {parentField} 0 R] /DA (/F1 10 Tf 0 g) /DR << /Font << /F1 {font} 0 R >> >> >> >>");
        var handle = fixture.Handle(await fixture.OpenAsync(b.Build(catalog)));
        Assert.True(PdfRawInspector.ContainsText(await File.ReadAllBytesAsync(handle.FilePath!, Ct), "KIDSECRET55"));

        var (report, bytes) = await RedactToFileAsync(handle, (0, new RectD(90, 550, 230, 80)));

        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        Assert.False(PdfRawInspector.ContainsText(bytes, "WIDGETSECRET77"));
        Assert.False(PdfRawInspector.ContainsText(bytes, "KIDSECRET55"));
        Assert.True(PdfRawInspector.ContainsText(bytes, "KEEP THIS LINE"));
        Assert.DoesNotContain(PdfSanitizer.RedactedMarkerKey, Encoding.Latin1.GetString(bytes), StringComparison.Ordinal);
        var reopened = await ReopenAsync(bytes);
        Assert.Empty(await reopened.GetFormFieldsAsync(0, Ct));
    }

    [Fact]
    public async Task TaggedAnnotationsUnderARedaction_AreDeletedDespiteStructureTreeAndReplyReferences()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Reserve();
        var font = b.Add(Helvetica);
        var content = b.Add(PdfByteBuilder.Stream("BT /F1 12 Tf 100 700 Td (KEEP THIS LINE) Tj ET"));
        var link = b.Reserve();
        var note = b.Reserve();
        var popup = b.Reserve();
        var reply = b.Reserve();
        var root = b.Reserve();
        var document = b.Reserve();
        var linkElement = b.Reserve();
        var noteElement = b.Reserve();
        b.Set(link, $"<< /Type /Annot /Subtype /Link /Rect [100 640 300 660] /Border [0 0 0] /A << /S /URI /URI (mailto:LINKSECRET88@example.com) >> /StructParent 1 >>");
        b.Set(note, $"<< /Type /Annot /Subtype /Text /Rect [100 600 120 620] /Contents (NOTESECRET66) /Popup {popup} 0 R /StructParent 2 >>");
        b.Set(popup, $"<< /Type /Annot /Subtype /Popup /Parent {note} 0 R /Rect [350 600 450 650] >>");
        b.Set(reply, $"<< /Type /Annot /Subtype /Text /Rect [400 100 420 120] /IRT {note} 0 R /Contents (reply kept) >>");
        b.Set(root, $"<< /Type /StructTreeRoot /K [{document} 0 R] /ParentTree << /Nums [1 {linkElement} 0 R 2 {noteElement} 0 R] >> >>");
        b.Set(document, $"<< /Type /StructElem /S /Document /P {root} 0 R /K [{linkElement} 0 R {noteElement} 0 R] >>");
        b.Set(linkElement, $"<< /Type /StructElem /S /Link /P {document} 0 R /K [<< /Type /OBJR /Obj {link} 0 R /Pg {page} 0 R >>] >>");
        b.Set(noteElement, $"<< /Type /StructElem /S /Annot /P {document} 0 R /K << /Type /OBJR /Obj {note} 0 R >> >>");
        b.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {content} 0 R /Annots [{link} 0 R {note} 0 R {popup} 0 R {reply} 0 R] /StructParents 0 >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /StructTreeRoot {root} 0 R /MarkInfo << /Marked true >> >>");
        var handle = fixture.Handle(await fixture.OpenAsync(b.Build(catalog)));

        // The editor path: scrub the open document, then a sanitized save.
        var report = await RedactAsync(handle, (0, new RectD(90, 590, 220, 80)));
        var (reopened, bytes) = await SaveAndReopenAsync(fixture, handle);

        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        Assert.False(PdfRawInspector.ContainsText(bytes, "LINKSECRET88"));
        Assert.False(PdfRawInspector.ContainsText(bytes, "NOTESECRET66"));
        Assert.True(PdfRawInspector.ContainsText(bytes, "reply kept"));
        var text = Encoding.Latin1.GetString(bytes);
        Assert.Contains("/StructTreeRoot", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/OBJR", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/IRT", text, StringComparison.Ordinal);
        var annotations = await reopened.GetAnnotationsAsync(0, Ct);
        Assert.Single(annotations);
    }

    [Fact]
    public async Task OutlineInfoXmpAndThumbnails_ThatRepeatRedactedText_AreScrubbed()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Reserve();
        var font = b.Add(Helvetica);
        var content = b.Add(PdfByteBuilder.Stream(
            "BT /F1 12 Tf 100 700 Td (Customer: Jane Doe) Tj ET\nBT /F1 12 Tf 100 650 Td (Account 4111-2222-3333-4444) Tj ET\nBT /F1 12 Tf 100 600 Td (Summary of charges) Tj ET"));
        var outlines = b.Reserve();
        var first = b.Reserve();
        var second = b.Reserve();
        var info = b.Add("<< /Title (Statement for Jane Doe) /Subject (4111-2222-3333-4444) /Author (Billing Department) >>");
        const string Xmp = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:creator>Jane Doe</dc:creator></rdf:Description></rdf:RDF></x:xmpmeta>";
        var metadata = b.Add($"<< /Type /Metadata /Subtype /XML /Length {Xmp.Length} >>\nstream\n{Xmp}\nendstream");
        var thumb = b.Add("<< /Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /ASCIIHexDecode /Length 9 >>\nstream\n00FF00FF>\nendstream");
        b.Set(first, $"<< /Title (Jane Doe statement) /Parent {outlines} 0 R /Next {second} 0 R /Dest [{page} 0 R /XYZ 0 792 0] >>");
        b.Set(second, $"<< /Title (Summary) /Parent {outlines} 0 R /Prev {first} 0 R /Dest [{page} 0 R /XYZ 0 600 0] >>");
        b.Set(outlines, $"<< /Type /Outlines /First {first} 0 R /Last {second} 0 R /Count 2 >>");
        b.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {content} 0 R /Thumb {thumb} 0 R >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /Outlines {outlines} 0 R /Metadata {metadata} 0 R >>");
        var handle = fixture.Handle(await fixture.OpenAsync(b.Build(catalog, $" /Info {info} 0 R")));
        var name = await FindAsync(handle, 0, "Jane Doe");
        var account = await FindAsync(handle, 0, "4111-2222-3333-4444");

        var (report, bytes) = await RedactToFileAsync(handle, (0, name), (0, account));

        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        Assert.False(PdfRawInspector.ContainsText(bytes, "Jane"));
        Assert.False(PdfRawInspector.ContainsText(bytes, "4111-2222-3333-4444"));
        Assert.True(PdfRawInspector.ContainsText(bytes, "Billing Department"));
        Assert.True(PdfRawInspector.ContainsText(bytes, "Customer:"));
        var text = Encoding.Latin1.GetString(bytes);
        Assert.DoesNotContain("/Thumb", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/Metadata", text, StringComparison.Ordinal);
        var outline = await (await ReopenAsync(bytes)).GetOutlineAsync(Ct);
        Assert.Equal(["statement", "Summary"], outline.Select(n => n.Title));
    }

    [Fact]
    public async Task InlineImageFarFromEveryRedaction_SurvivesTheRedaction()
    {
        var bytes = SinglePage("q 50 0 0 50 300 300 cm BI /W 2 /H 2 /CS /G /BPC 8 /F /AHx ID 80FF1040> EI Q\nBT /F1 12 Tf 100 700 Td (SECRET LINE) Tj ET");
        var handle = fixture.Handle(await fixture.OpenAsync(bytes));
        Assert.Equal(1, await CountImagesAsync(handle));
        var secret = await FindAsync(handle, 0, "SECRET LINE");

        var (report, written) = await RedactToFileAsync(handle, (0, secret));

        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        Assert.False(PdfRawInspector.ContainsText(written, "SECRET"));
        var reopened = await ReopenAsync(written);
        Assert.Equal(1, await CountImagesAsync(reopened));
        var image = await reopened.RenderAsync(PdfRenderRequest.ForDisplay(0, 1.0), Ct);
        var pixel = image.GetPixel(325, 792 - 325);
        Assert.False(pixel[0] > 250 && pixel[1] > 250 && pixel[2] > 250, "The inline image is no longer painted.");
    }

    [Fact]
    public async Task InlineImageInsideAnExpandedForm_SurvivesTheRedaction()
    {
        // The form (no /Resources: it inherits the page's font) shows a secret line and an inline image; only the line is
        // redacted, so the form is expanded onto the page and its inline image must be re-created there.
        const string FormContent = "BT /F1 12 Tf 10 80 Td (FORMSECRET) Tj ET q 40 0 0 40 10 10 cm BI /W 2 /H 2 /CS /G /BPC 8 /F /AHx ID 80FF1040> EI Q";
        var form = $"<< /Type /XObject /Subtype /Form /BBox [0 0 200 100] /Length {FormContent.Length} >>\nstream\n{FormContent}\nendstream";
        var handle = fixture.Handle(await fixture.OpenAsync(SinglePage("q 1 0 0 1 100 500 cm /Fm1 Do Q", "/XObject << /Fm1 {0} 0 R >>", form)));
        var secret = await FindAsync(handle, 0, "FORMSECRET");

        var (report, written) = await RedactToFileAsync(handle, (0, secret));

        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        Assert.Empty(report.Warnings);
        Assert.False(PdfRawInspector.ContainsText(written, "FORMSECRET"));
        var reopened = await ReopenAsync(written);
        Assert.Equal(1, await CountImagesAsync(reopened));
        var pixel = (await reopened.RenderAsync(PdfRenderRequest.ForDisplay(0, 1.0), Ct)).GetPixel(130, 792 - 530);
        Assert.False(pixel[0] > 250 && pixel[1] > 250 && pixel[2] > 250, "The inline image is no longer painted.");
    }

    [Fact]
    public async Task ExpandedForm_KeepsItsClipPathAndBBoxClipOnThePage()
    {
        // In form space: a red fill clipped to x 0..50, a blue bar running far above the /BBox, and a short secret label.
        // Expanding the form (the label is redacted) must carry both clips to page space with the form matrix.
        const string FormContent = "q 0 0 50 100 re W n 1 0 0 rg 0 0 200 100 re f Q 0 0 1 rg 60 0 20 300 re f 0 g BT /F1 10 Tf 5 80 Td (AB) Tj ET";
        var form = $"<< /Type /XObject /Subtype /Form /BBox [0 0 100 100] /Length {FormContent.Length} >>\nstream\n{FormContent}\nendstream";
        var handle = fixture.Handle(await fixture.OpenAsync(SinglePage("q 1 0 0 1 100 400 cm /Fm1 Do Q", "/XObject << /Fm1 {0} 0 R >>", form)));
        var label = await FindAsync(handle, 0, "AB");

        var (report, written) = await RedactToFileAsync(handle, (0, label));

        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        var image = await (await ReopenAsync(written)).RenderAsync(PdfRenderRequest.ForDisplay(0, 1.0), Ct);
        byte[] Pixel(int x, int y) => image.GetPixel(x, 792 - y).ToArray();
        Assert.True(Pixel(120, 420) is [< 40, < 40, > 200, ..], "The clipped red fill vanished.");
        Assert.True(Pixel(190, 420) is [> 230, > 230, > 230, ..], "The red fill escaped its clip path.");
        Assert.True(Pixel(170, 450) is [> 200, < 40, < 40, ..], "The blue bar vanished.");
        Assert.True(Pixel(170, 550) is [> 230, > 230, > 230, ..], "The blue bar escaped the form's /BBox.");
    }

    [Fact]
    public async Task StencilMaskPartlyUnderARedaction_KeepsItsColourAndTransparency()
    {
        // Green page, then a red 8x8 checkerboard stencil over (100,100)-(300,300): 25 pt cells; the redaction covers the
        // two left columns. Row 0 is 0xAA: columns 2 and 3 are unpainted (green shows) and painted (red).
        const string Content = "0 1 0 rg 0 0 612 792 re f\n1 0 0 rg q 200 0 0 200 100 100 cm /Im1 Do Q";
        const string Stencil = "<< /Type /XObject /Subtype /Image /Width 8 /Height 8 /ImageMask true /BitsPerComponent 1 /Filter /ASCIIHexDecode /Length 17 >>\nstream\nAA55AA55AA55AA55>\nendstream";
        var handle = fixture.Handle(await fixture.OpenAsync(SinglePage(Content, $"/XObject << /Im1 {{0}} 0 R >>", Stencil)));

        var (report, bytes) = await RedactToFileAsync(handle, (0, new RectD(90, 90, 60, 220)));

        Assert.Equal(1, report.ImagesModified);
        Assert.DoesNotContain(report.Warnings, w => w.Contains("transparency", StringComparison.Ordinal));
        var text = Encoding.Latin1.GetString(bytes);
        Assert.DoesNotContain("/ImageMask", text, StringComparison.Ordinal);
        Assert.Contains("/SMask", text, StringComparison.Ordinal);
        var image = await (await ReopenAsync(bytes)).RenderAsync(PdfRenderRequest.ForDisplay(0, 1.0), Ct);
        var unpainted = image.GetPixel(162, 792 - 287);
        var painted = image.GetPixel(187, 792 - 287);
        var redacted = image.GetPixel(125, 792 - 287);
        Assert.True(unpainted[1] > 200 && unpainted[2] < 60, $"The background no longer shows through the stencil: {unpainted[0]},{unpainted[1]},{unpainted[2]}");
        Assert.True(painted[2] > 200 && painted[1] < 60, $"The stencil lost its fill colour: {painted[0]},{painted[1]},{painted[2]}");
        Assert.True(redacted[0] < 16 && redacted[1] < 16 && redacted[2] < 16, "The redaction is not black.");
    }

    [Fact]
    public async Task RedactToFile_LeavesTheOpenDocumentUntouched()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(SinglePage("BT /F1 12 Tf 100 700 Td (SECRET LINE) Tj ET")));
        var secret = await FindAsync(handle, 0, "SECRET LINE");
        var revision = handle.Revision;

        var (_, written) = await RedactToFileAsync(handle, (0, secret));

        Assert.False(PdfRawInspector.ContainsText(written, "SECRET"));
        Assert.Contains("SECRET LINE", await handle.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
        Assert.Equal(revision, handle.Revision);
    }

    [Fact]
    public async Task RedactToFile_EncryptedPdf_StaysOpenableWithItsPassword_AndIsVerified()
    {
        var path = fixture.WriteTemp(PdfByteBuilder.CreateEncryptedPdf("secret", "owner-pw"), "locked.pdf");
        var handle = fixture.Handle(await fixture.OpenAsync(path, "secret"));
        Assert.Equal("secret", handle.OpenPassword);

        var (report, written) = await RedactToFileAsync(handle, (0, new RectD(10, 10, 50, 50)));

        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        Assert.Empty(report.Warnings);
        var target = fixture.WriteTemp(written, "locked-redacted.pdf");
        await Assert.ThrowsAsync<PasswordRequiredException>(() => fixture.OpenAsync(target));
        Assert.Equal(1, fixture.Handle(await fixture.OpenAsync(target, "secret")).PageCount);
    }

    [Fact]
    public void Matcher_ScrubsWholeRunsAndIdentifyingWords_ButNotOrdinaryWordsOrLongerNames()
    {
        var fragments = RedactedTextMatcher.Fragments(["Jane  Doe", "the end", "acct 4111-2222"]);
        Assert.Contains(("Jane Doe", false), fragments);
        Assert.Contains(("Jane", true), fragments);
        Assert.Contains(("4111-2222", true), fragments);
        Assert.DoesNotContain(fragments, f => f.Text is "end" or "the" or "acct");

        var matcher = RedactedTextMatcher.Create(["Jane Doe"])!;
        Assert.True(matcher.TryScrub("Letter to JANE   DOE (copy)", out var scrubbed));
        Assert.Equal("Letter to  (copy)", scrubbed);
        Assert.True(matcher.TryScrub("Jane's file", out _));
        Assert.False(matcher.TryScrub("Janet Smith", out _));
        Assert.True(matcher.MatchesXml(Encoding.UTF8.GetBytes("<dc:creator>Jane &amp; Doe</dc:creator><x>Jane</x>")));
        Assert.Null(RedactedTextMatcher.Create(["a", " "]));
    }

    // ------------------------------------------------------------------ helpers

    private static string Appearance(int font, string text)
    {
        var stream = $"/Tx BMC BT /F1 10 Tf 2 5 Td ({text}) Tj ET EMC";
        return $"<< /Type /XObject /Subtype /Form /BBox [0 0 200 20] /Resources << /Font << /F1 {font} 0 R >> >> /Length {stream.Length} >>\nstream\n{stream}\nendstream";
    }

    /// <summary>A one-page Letter PDF with Helvetica as /F1 and an optional extra resource object (its number fills {0}).</summary>
    private static byte[] SinglePage(string content, string? extraResource = null, string? extraObject = null)
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Reserve();
        var font = b.Add(Helvetica);
        var stream = b.Add(PdfByteBuilder.Stream(content));
        var resources = $"/Font << /F1 {font} 0 R >>";
        if (extraResource is not null && extraObject is not null)
        {
            resources += " " + string.Format(System.Globalization.CultureInfo.InvariantCulture, extraResource, b.Add(extraObject));
        }

        b.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << {resources} >> /Contents {stream} 0 R >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }

    private async Task<(RedactionReport Report, byte[] Bytes)> RedactToFileAsync(PdfiumDocumentHandle handle, params (int Page, RectD Rect)[] rects)
    {
        var order = Enumerable.Range(0, handle.PageCount).Select(_ => Guid.NewGuid()).ToArray();
        var redactions = rects.Select(r => new RedactionRect(Guid.NewGuid(), order[r.Page], r.Rect)).ToList();
        var path = fixture.NewPath("redacted.pdf");
        var report = await new PdfiumRedactionService().RedactToFileAsync(handle, redactions, RedactionOptions.Default with { PageOrder = order }, path, Ct);
        return (report, await File.ReadAllBytesAsync(path, Ct));
    }

    private async Task<PdfiumDocumentHandle> ReopenAsync(byte[] bytes) => fixture.Handle(await fixture.OpenAsync(bytes));

    private static Task<int> CountImagesAsync(PdfiumDocumentHandle handle)
        => handle.InvokeAsync(
            d =>
            {
                var page = d.GetPage(0);
                var count = 0;
                for (var i = 0; i < PdfiumNative.FPDFPage_CountObjects(page); i++)
                {
                    if (PdfiumNative.FPDFPageObj_GetType(PdfiumNative.FPDFPage_GetObject(page, i)) == PdfiumConstants.PageObjImage)
                    {
                        count++;
                    }
                }

                return count;
            },
            Ct);
}
