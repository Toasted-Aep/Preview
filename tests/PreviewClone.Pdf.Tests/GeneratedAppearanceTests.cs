using System.Text;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Forms;
using PreviewClone.Pdf.Redaction;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.DirectTextRenderer;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Annotations of other programs that have no appearance stream. PDFium makes one up as soon as it builds the annotation list
/// of a page, writes it into the annotation and leaves out every character its Helvetica does not have. The next save kept
/// that, and other viewers then showed the text without those characters instead of drawing it themselves.
/// </summary>
public sealed class GeneratedAppearanceTests(PdfFixture fixture)
{
    private const string Mixed = "Grüße 天地 Привет";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(PdfRenderRequest.CanvasDisplayFlags, false)]
    [InlineData(PdfRenderFlags.Annotations, false)]
    [InlineData(PdfRenderFlags.Annotations, true)]
    [InlineData(PdfRenderRequest.DefaultDisplayFlags, true)]
    public async Task AnUntouchedAnnotationWithoutAnAppearance_IsSavedWithoutOne(PdfRenderFlags flags, bool incremental)
    {
        var handle = fixture.Handle(await fixture.OpenAsync(ForeignPdf()));

        // What the App does before a save: thumbnails, the canvas, the annotation list, another change on the page.
        await handle.RenderAsync(new PdfRenderRequest(0, 0.2, null, flags, PdfRenderPurpose.Display), Ct);
        await handle.RenderAsync(new PdfRenderRequest(0, 1, null, flags, PdfRenderPurpose.Display), Ct);
        var read = await handle.GetAnnotationsAsync(0, Ct);
        var added = new AnnotationRecord(Guid.NewGuid(), AnnotationKind.Square, 0, new RectD(300, 20, 40, 40), ColorRgba.Black, null, 2, null, null, null, null, null, null, false);
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, [.. read, added], Ct);
        await handle.RenderAsync(new PdfRenderRequest(0, 1, null, flags, PdfRenderPurpose.Display), Ct);
        var (_, bytes) = await M3TestHelpers.SaveAndReopenAsync(fixture, handle, PdfSaveOptions.Default with { Incremental = incremental });

        AssertUntouched(bytes, 4);

        // The open document can be shown and saved again.
        await handle.RenderAsync(new PdfRenderRequest(0, 1, null, flags, PdfRenderPurpose.Display), Ct);
        (_, bytes) = await M3TestHelpers.SaveAndReopenAsync(fixture, handle);
        AssertUntouched(bytes, 4);
    }

    [Fact]
    public async Task TheOpenDocument_StillShowsThem_AlsoAfterASave()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(ForeignPdf()));
        for (var i = 0; i < 2; i++)
        {
            var image = await M3TestHelpers.RenderAsync(handle);
            Assert.True(M3TestHelpers.Count(image, 40, 100, 260, 160, M3TestHelpers.Dark, 300) > 100, "the text box");
            Assert.True(M3TestHelpers.Count(image, 40, 200, 140, 220, (b, g, r) => b < 100 && r > 200, 300) > 500, "the highlight");
            Assert.True(M3TestHelpers.Count(image, 40, 20, 240, 40, M3TestHelpers.Dark, 300) > 30, "the form field");
            await M3TestHelpers.SaveAndReopenAsync(fixture, handle);
        }
    }

    [Fact]
    public async Task RenderingAndFlattening_ShowTheWholeText_NotOnlyTheLatinPart()
    {
        RequireFonts(Mixed);
        var handle = fixture.Handle(await fixture.OpenAsync(ForeignPdf()));
        var shown = await handle.RenderAsync(new PdfRenderRequest(0, 4, null, PdfRenderFlags.Annotations, PdfRenderPurpose.Display), Ct);
        var (flat, _) = await M3TestHelpers.SaveAndReopenAsync(fixture, handle, PdfSaveOptions.Default with { FlattenAnnotations = true });
        var flattened = await handle.RenderAsync(new PdfRenderRequest(0, 4, null, PdfRenderFlags.Annotations, PdfRenderPurpose.Display), Ct);
        var expected = Draw(400, 300, 4, new Piece(Mixed, "Segoe UI", 12, 40 + 1 + 2, 300 - 160 + 1 + 2, 200 - 6));

        foreach (var image in new[] { shown, flattened, await flat.RenderAsync(new PdfRenderRequest(0, 4, null, PdfRenderFlags.None, PdfRenderPurpose.Display), Ct) })
        {
            var ink = new bool[1200, 1600];
            for (var y = (300 - 158) * 4; y < (300 - 102) * 4; y++)
            {
                for (var x = 42 * 4; x < 238 * 4; x++)
                {
                    ink[y, x] = image.GetPixel(x, y)[1] < 128;
                }
            }

            var (missing, _) = Coverage(expected, ink);
            var (extra, _) = Coverage(ink, expected);
            Assert.True(missing > 0.97 && extra > 0.97, $"{missing:P0} shown, {extra:P0} expected");
        }
    }

    [Fact]
    public async Task ATextBoxPdfiumShowsWithoutItsText_IsNotReadAsABlackBox()
    {
        // PDFium leaves the whole text out here and draws the border as a filled frame; that frame is no background.
        var handle = fixture.Handle(await fixture.OpenAsync(ForeignPdf()));
        var box = Assert.Single(await handle.GetAnnotationsAsync(0, Ct), r => r.Kind == AnnotationKind.FreeText);
        Assert.Equal((null, 1.0, ColorRgba.Black, Mixed), (box.Fill, box.StrokeWidth, box.Stroke, box.Contents));
    }

    [Fact]
    public async Task AFieldTheUserFillsIn_GetsItsAppearance_TheOthersDoNot()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(ForeignPdf()));
        await M3TestHelpers.RenderAsync(handle);
        var forms = new PdfiumFormFieldService();
        var field = Assert.Single(await handle.GetFormFieldsAsync(0, Ct), f => f.Name == "first");
        await forms.SetValueAsync(handle, field, FormFieldValue.FromText("typed"), Ct);
        await M3TestHelpers.RenderAsync(handle);
        var (_, bytes) = await M3TestHelpers.SaveAndReopenAsync(fixture, handle);

        var reader = PdfFileReader.Open(bytes);
        Assert.NotNull(Annotations(reader).Single(a => (a["T"] as PdfString)?.ToText() == "first")["AP"]);
        Assert.Null(Annotations(reader).Single(a => (a["T"] as PdfString)?.ToText() == "second")["AP"]);
        AssertUntouched(bytes, 3, exceptFirst: true);
    }

    [Fact]
    public async Task AnAppearanceOfTheFile_IsNeverRemoved()
    {
        // The same marker PDFium leaves in the files it writes; this appearance was in the file before.
        const string Appearance = "0 0 1 rg 45 105 20 20 re f";
        var handle = fixture.Handle(await fixture.OpenAsync(ForeignPdf(
            $" /PDFIUM_HasGeneratedAP true /AP << /N APPEARANCE >>",
            $"<< /Type /XObject /Subtype /Form /BBox [40 100 240 160] /Length {Appearance.Length} >>\nstream\n{Appearance}\nendstream")));
        await M3TestHelpers.RenderAsync(handle);
        var (_, bytes) = await M3TestHelpers.SaveAndReopenAsync(fixture, handle);

        var reader = PdfFileReader.Open(bytes);
        var box = Annotations(reader).Single(a => a.GetName("Subtype") == "FreeText");
        var normal = Assert.IsType<PdfStream>(reader.Resolve(reader.ResolveDictionary(box["AP"])!["N"]));
        Assert.Contains("45 105 20 20 re", Encoding.Latin1.GetString(PdfFilters.Decode(normal, reader.Resolve)!), StringComparison.Ordinal);
    }

    /// <summary>
    /// PDFium widens the rectangle of an ink annotation by half its line when it makes up the appearance, every time.
    /// </summary>
    [Fact]
    public async Task AnUntouchedDrawing_KeepsItsRectangle_HoweverOftenItIsShownAndSaved()
    {
        var b = new PdfByteBuilder();
        var pages = b.Reserve();
        var ink = b.Add("<< /Type /Annot /Subtype /Ink /Foreign 1 /Rect [40 100 240.5 160] /InkList [[50 110 230 150]] /C [1 0 0] /BS << /W 8 >> /F 4 /NM (ink) >>");
        b.Set(pages, $"<< /Type /Pages /Count 1 /Kids [{b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 400 300] /Annots [{ink} 0 R] >>")} 0 R] >>");
        var handle = fixture.Handle(await fixture.OpenAsync(b.Build(b.Add($"<< /Type /Catalog /Pages {pages} 0 R >>"))));
        for (var i = 0; i < 3; i++)
        {
            var image = await M3TestHelpers.RenderAsync(handle);
            Assert.True(M3TestHelpers.Count(image, 40, 100, 240, 160, (blue, _, r) => blue < 100 && r > 200, 300) > 500, "the drawing");
            var read = await handle.GetAnnotationsAsync(0, Ct);
            var added = new AnnotationRecord(Guid.NewGuid(), AnnotationKind.Square, 0, new RectD(300, 20 + (50 * i), 40, 40), ColorRgba.Black, null, 2, null, null, null, null, null, null, false);
            await fixture.Editor.WriteAnnotationsAsync(handle, 0, [.. read, added], Ct);
            var (_, bytes) = await M3TestHelpers.SaveAndReopenAsync(fixture, handle);

            AssertUntouched(bytes, 1);
            var saved = Annotations(PdfFileReader.Open(bytes)).Single(a => a.GetName("Subtype") == "Ink");
            Assert.Equal([40, 100, 240.5, 160], ((PdfArray)saved["Rect"]!).Items.Select(v => ((PdfNumber)v).Value));
        }
    }

    [Fact]
    public async Task RedactingThePage_LeavesTheOtherAnnotationsWithoutAnAppearance()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(ForeignPdf()));
        await M3TestHelpers.RenderAsync(handle);
        var pageId = Guid.NewGuid();
        await new PdfiumRedactionService().ApplyAsync(handle, [new RedactionRect(Guid.NewGuid(), pageId, new RectD(38, 198, 110, 24))], RedactionOptions.Default with { PageOrder = [pageId] }, Ct);
        await M3TestHelpers.RenderAsync(handle);
        var (_, bytes) = await M3TestHelpers.SaveAndReopenAsync(fixture, handle);

        AssertUntouched(bytes, 3);
    }

    private static List<PdfDictionary> Annotations(PdfFileReader reader)
        => ((PdfArray)reader.Resolve(reader.GetPages()[0]["Annots"])!).Items.Select(reader.ResolveDictionary).OfType<PdfDictionary>().ToList();

    private static void AssertUntouched(byte[] file, int count, bool exceptFirst = false)
    {
        var reader = PdfFileReader.Open(file);
        var foreign = Annotations(reader).Where(a => (a["Foreign"] as PdfNumber)?.Value == 1 && !(exceptFirst && (a["T"] as PdfString)?.ToText() == "first")).ToList();
        Assert.Equal(count, foreign.Count);
        Assert.All(foreign, a => Assert.True(a["AP"] is null, $"{a.GetName("Subtype")} has an appearance PDFium made up"));
        if (foreign.SingleOrDefault(a => a.GetName("Subtype") == "FreeText") is { } box)
        {
            Assert.Equal(Mixed, ((PdfString)box["Contents"]!).ToText());
        }
    }

    /// <summary>A text box, a highlight and two form fields, none of them with an appearance.</summary>
    private static byte[] ForeignPdf(string textBoxKeys = "", string? extraObject = null)
    {
        var contents = Convert.ToHexString([0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(Mixed)]);
        var b = new PdfByteBuilder();
        var pages = b.Reserve();
        var font = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        if (extraObject is not null)
        {
            textBoxKeys = textBoxKeys.Replace("APPEARANCE", $"{b.Add(extraObject)} 0 R", StringComparison.Ordinal);
        }

        var box = b.Add($"<< /Type /Annot /Subtype /FreeText /Foreign 1 /Rect [40 100 240 160] /F 4 /Contents <{contents}> /DA (/Helv 12 Tf 0 0 0 rg) /NM (box){textBoxKeys} >>");
        var highlight = b.Add("<< /Type /Annot /Subtype /Highlight /Foreign 1 /Rect [40 200 140 220] /QuadPoints [40 220 140 220 40 200 140 200] /C [1 1 0] /F 4 /NM (mark) >>");
        var first = b.Add($"<< /Type /Annot /Subtype /Widget /Foreign 1 /FT /Tx /T (first) /V (one {(char)0xA0}field) /DA (/F1 12 Tf 0 g) /Rect [40 20 140 40] /F 4 >>");
        var second = b.Add("<< /Type /Annot /Subtype /Widget /Foreign 1 /FT /Tx /T (second) /V (two fields) /DA (/F1 12 Tf 0 g) /Rect [150 20 240 40] /F 4 >>");
        var page = b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 400 300] /Resources << /Font << /F1 {font} 0 R >> >> /Annots [{box} 0 R {highlight} 0 R {first} 0 R {second} 0 R] >>");
        b.Set(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] >>");
        return b.Build(b.Add($"<< /Type /Catalog /Pages {pages} 0 R /AcroForm << /Fields [{first} 0 R {second} 0 R] /DA (/F1 12 Tf 0 g) /DR << /Font << /F1 {font} 0 R >> >> >> >>"));
    }
}
