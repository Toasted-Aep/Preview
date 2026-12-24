using System.Text;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Colours of markup written by other applications. Acrobat, macOS Preview and most editors store an appearance stream
/// (<c>/AP</c>) with every highlight, and PDFium's <c>FPDFAnnot_GetColor</c> refuses to report <c>/C</c> for annotations
/// that have one. The importer must then take the colour from the appearance: the fill of a highlight's filled band, the
/// stroke of a stroked underline or ink path, and the fill of an underline drawn as a thin filled rectangle.
/// </summary>
public sealed class ForeignMarkupColourTests(PdfFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MarkupWithAppearanceStreams_ImportsTheAppearanceColour_NotBlack()
    {
        var document = await fixture.OpenAsync(CreateForeignMarkupPdf());
        var records = await fixture.Engine.GetHandle(document).GetAnnotationsAsync(0, Ct);

        var highlight = Assert.Single(records, r => r.Kind == AnnotationKind.Highlight && r.Contents == "acrobat highlight");
        Assert.Equal((255, 230, 0), Rgb(highlight.Stroke));

        var greenHighlight = Assert.Single(records, r => r.Kind == AnnotationKind.Highlight && r.Contents == "highlight without C");
        Assert.Equal((51, 204, 51), Rgb(greenHighlight.Stroke));

        var underline = Assert.Single(records, r => r.Kind == AnnotationKind.Underline);
        Assert.Equal((0, 0, 255), Rgb(underline.Stroke));

        var strike = Assert.Single(records, r => r.Kind == AnnotationKind.StrikeOut);
        Assert.Equal((255, 0, 0), Rgb(strike.Stroke));

        var ink = Assert.Single(records, r => r.Kind == AnnotationKind.Ink);
        Assert.Equal((0, 128, 0), Rgb(ink.Stroke));

        var square = Assert.Single(records, r => r.Kind == AnnotationKind.Square);
        Assert.Equal((128, 0, 128), Rgb(square.Stroke));
        Assert.NotNull(square.Fill);
        Assert.Equal((255, 255, 204), Rgb(square.Fill.Value));

        // Line widths: most applications write /BS, which PDFium does not report; the appearance strokes with that width.
        Assert.Equal(3, ink.StrokeWidth, 3);
        Assert.Equal(2, square.StrokeWidth, 3);

        // The quads still come from /QuadPoints, untouched by the appearance.
        Assert.Equal(RectD.FromLTRB(72, 690, 300, 712), Assert.Single(highlight.QuadRects!));
    }

    [Fact]
    public async Task ForeignFreeText_ImportsTheTextColourFromDA_AndTheBackgroundAsFill()
    {
        var document = await fixture.OpenAsync(CreateForeignTextPdf());
        var handle = fixture.Engine.GetHandle(document);
        var records = await handle.GetAnnotationsAsync(0, Ct);

        // An Acrobat-style text box: white background, blue border, red text in /DA. Before the fix the background
        // (the appearance's first fill) came in as the text colour: white text on a white box.
        var box = Assert.Single(records, r => r.Contents == "Text box");
        Assert.Equal((255, 0, 0), Rgb(box.Stroke));
        Assert.Equal(255, box.Stroke.A);
        Assert.NotNull(box.Fill);
        Assert.Equal((255, 255, 255), Rgb(box.Fill.Value));

        // A typewriter text (text only): the blue text colour of /DA, no background.
        var typewriter = Assert.Single(records, r => r.Contents == "Typewriter");
        Assert.Equal((0, 0, 255), Rgb(typewriter.Stroke));
        Assert.Null(typewriter.Fill);

        // Borders: the width the appearance strokes (1), none for typewriter text or an appearance without a border.
        Assert.Equal(1, box.StrokeWidth, 3);
        Assert.Equal(0, typewriter.StrokeWidth);

        // Without an appearance stream /C is the background (as this engine writes it), never the text colour; a CMYK
        // /DA colour is converted.
        var plain = Assert.Single(records, r => r.Contents == "No appearance");
        Assert.Equal((0, 128, 0), Rgb(plain.Stroke));
        Assert.NotNull(plain.Fill);
        Assert.Equal((255, 255, 204), Rgb(plain.Fill.Value));
        var cmyk = Assert.Single(records, r => r.Contents == "CMYK text");
        Assert.Equal((0, 255, 255), Rgb(cmyk.Stroke));

        // PDFium generates an appearance for these two, with the default 1 pt border as a filled frame in the text colour.
        // That frame is the border and never the background: the box would hide its text behind its own colour.
        Assert.Null(cmyk.Fill);
        Assert.Equal(1, cmyk.StrokeWidth, 3);
        Assert.Equal(1, plain.StrokeWidth, 3);

        // No /DA colour: the fill of the appearance's text, not its background.
        var fromAppearance = Assert.Single(records, r => r.Contents == "Text colour from appearance");
        Assert.Equal((204, 0, 204), Rgb(fromAppearance.Stroke));
        Assert.Equal(0, fromAppearance.StrokeWidth);
        Assert.NotNull(fromAppearance.Fill);
        Assert.Equal((230, 230, 230), Rgb(fromAppearance.Fill.Value));

        // A sticky note with an icon appearance (dark outline, yellow body) takes the body colour, not the outline.
        var note = Assert.Single(records, r => r.Kind == AnnotationKind.Note);
        Assert.Equal((255, 255, 0), Rgb(note.Stroke));
    }

    [Fact]
    public async Task ForeignFreeText_MovedAndSaved_KeepsItsTextAndBackgroundColours()
    {
        var document = await fixture.OpenAsync(CreateForeignTextPdf());
        var handle = fixture.Engine.GetHandle(document);
        var records = await handle.GetAnnotationsAsync(0, Ct);
        var box = Assert.Single(records, r => r.Contents == "Text box");

        // The user moves the box: the record is rewritten by this engine and saved.
        var moved = box with { Bounds = box.Bounds.Offset(0, -40) };
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, records.Select(r => r.Id == box.Id ? moved : r).ToArray(), Ct);
        var path = fixture.NewPath("free-text.pdf");
        await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct);

        var reopened = await fixture.OpenAsync(path);
        var after = Assert.Single(await fixture.Engine.GetHandle(reopened).GetAnnotationsAsync(0, Ct), r => r.Contents == "Text box");
        Assert.Equal((255, 0, 0), Rgb(after.Stroke));
        Assert.NotNull(after.Fill);
        Assert.Equal((255, 255, 255), Rgb(after.Fill.Value));
        var text = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(path, Ct));
        Assert.Contains("1 0 0 rg)", text, StringComparison.Ordinal); // /DA keeps the red text colour
    }

    [Fact]
    public async Task ForeignFreeText_ImportsItsBorderColour_WhenItIsNotTheTextColour()
    {
        var records = await fixture.Engine.GetHandle(await fixture.OpenAsync(CreateForeignTextPdf())).GetAnnotationsAsync(0, Ct);

        // The border of the Acrobat-style box is stroked blue, its text is red.
        Assert.Equal(new ColorRgba(0, 0, 255, 255), Assert.Single(records, r => r.Contents == "Text box").BorderColor);

        // No border, or nothing that says it differs from the text.
        Assert.All(records.Where(r => r.Contents != "Text box"), r => Assert.Null(r.BorderColor));
    }

    [Fact]
    public async Task ForeignFreeText_WithAStyleString_TakesTheTextColourFromIt_AndTheBorderFromDA()
    {
        // Adobe's convention: /DA holds the border colour as soon as the style string /DS names the text colour.
        var document = await fixture.OpenAsync(CreateFreeTextPdf(
            "/Contents (Styled) /DA (0 0 1 rg /Helv 12 Tf) /DS (font: Helvetica 12.0pt; text-align:left; background-color:#00FF00; color:#E52237) /C [1 1 1]",
            "/Contents (Stroke operator) /DA (0 0.502 0 RG 1 0 0 rg /Helv 12 Tf)",
            "/Contents (Same colour) /DA (0 0 1 rg /Helv 12 Tf) /DS (color:#0000FF)",
            "/Contents (Borderless) /DA (0 0 1 rg /Helv 12 Tf) /DS (color:#E52237) /Border [0 0 0]"));
        var records = await fixture.Engine.GetHandle(document).GetAnnotationsAsync(0, Ct);

        var styled = Assert.Single(records, r => r.Contents == "Styled");
        Assert.Equal((0xE5, 0x22, 0x37), Rgb(styled.Stroke));
        Assert.Equal(new ColorRgba(0, 0, 255, 255), styled.BorderColor);
        var operators = Assert.Single(records, r => r.Contents == "Stroke operator");
        Assert.Equal((255, 0, 0), Rgb(operators.Stroke));
        Assert.Equal(new ColorRgba(0, 128, 0, 255), operators.BorderColor);
        Assert.Null(Assert.Single(records, r => r.Contents == "Same colour").BorderColor);
        Assert.Null(Assert.Single(records, r => r.Contents == "Borderless").BorderColor);
    }

    [Fact]
    public async Task FreeTextWithABorderColour_IsWrittenSoThatEveryViewerDrawsBothColours()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(CreateForeignTextPdf()));
        var records = await handle.GetAnnotationsAsync(0, Ct);
        var box = Assert.Single(records, r => r.Contents == "Text box");
        var edited = box with { Bounds = new RectD(100, 440, 120, 60), Contents = "Text box with enough words to need a second line", StrokeWidth = 4 };
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, records.Select(r => r.Id == box.Id ? edited : r).ToArray(), Ct);
        var path = fixture.NewPath("bordered.pdf");
        await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct);

        var reopened = fixture.Handle(await fixture.OpenAsync(path));
        var after = Assert.Single(await reopened.GetAnnotationsAsync(0, Ct), r => r.Id == box.Id);
        Assert.Equal(new ColorRgba(0, 0, 255, 255), after.BorderColor);
        Assert.Equal((255, 0, 0), Rgb(after.Stroke));
        Assert.Equal(new ColorRgba(255, 255, 255, 255), after.Fill);
        Assert.Equal(4, after.StrokeWidth, 3);
        Assert.Null(after.FontSize);

        // PDFium draws the stored appearance: a blue border, and red text on two lines inside it.
        var image = await M3TestHelpers.RenderAsync(reopened, 0, PdfRenderFlags.Annotations);
        Assert.Equal((255, 0, 0), M3TestHelpers.PixelAt(image, 102, 470));      // BGR: blue
        Assert.Equal((255, 0, 0), M3TestHelpers.PixelAt(image, 160, 498));
        Assert.Equal((255, 255, 255), M3TestHelpers.PixelAt(image, 214, 446));  // the white background
        static bool Red(byte b, byte g, byte r) => r > 180 && g < 120 && b < 120;
        Assert.True(M3TestHelpers.Count(image, 104, 484, 216, 496, Red) > 20, "no red text on the first line");
        Assert.True(M3TestHelpers.Count(image, 104, 470, 216, 482, Red) > 20, "no red text on the second line");
    }

    [Fact]
    public async Task FreeTextWithoutABorderColour_IsWrittenAsBefore()
    {
        var handle = fixture.Handle(await fixture.OpenStandardAsync());
        var record = new AnnotationRecord(Guid.NewGuid(), AnnotationKind.FreeText, 0, new RectD(100, 500, 200, 60), ColorRgba.MarkupRed, ColorRgba.White, 1, "Plain", null, null, null, null, null, false);
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, [record], Ct);
        var path = fixture.NewPath("plain.pdf");
        await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct);

        var text = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(path, Ct));
        Assert.Contains("PreviewCloneStroke", text, StringComparison.Ordinal);
        Assert.DoesNotContain("BorderColor", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/AP", text, StringComparison.Ordinal);
        var after = Assert.Single(await fixture.Handle(await fixture.OpenAsync(path)).GetAnnotationsAsync(0, Ct));
        Assert.Null(after.BorderColor);
        Assert.Equal(ColorRgba.MarkupRed, after.Stroke);
    }

    [Theory]
    [InlineData("/Helv 12 Tf 1 0 0 rg", 255, 0, 0)]
    [InlineData("0.5 g /Helv 0 Tf", 128, 128, 128)]
    [InlineData("/F1 9 Tf 0 0 0 1 k", 0, 0, 0)]
    [InlineData("/F1 9 Tf 1 0 0 0 k", 0, 255, 255)]
    [InlineData("0 0 1 RG /F1 9 Tf 0 1 0 rg", 0, 255, 0)]
    [InlineData("/Helv 12 Tf 2 -1 0.5 rg", 255, 0, 128)]
    public void DefaultAppearanceColour_IsTheLastNonStrokingColourOperator(string da, byte r, byte g, byte b)
    {
        Assert.True(PreviewClone.Pdf.Engine.NativeDocument.TryParseDefaultAppearanceColor(da, out var color));
        Assert.Equal((r, g, b), Rgb(color));
        Assert.Equal(255, color.A);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/Helv 12 Tf")]
    [InlineData("0 0 1 RG /Helv 12 Tf")]
    [InlineData("x y z rg")]
    public void DefaultAppearanceColour_WithoutAFillOperator_IsNotFound(string? da)
        => Assert.False(PreviewClone.Pdf.Engine.NativeDocument.TryParseDefaultAppearanceColor(da, out _));

    private static (byte R, byte G, byte B) Rgb(ColorRgba c) => (c.R, c.G, c.B);

    /// <summary>One page with free-text annotations that have no appearance stream, one above the other.</summary>
    private static byte[] CreateFreeTextPdf(params string[] entries)
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Reserve();
        var annotations = entries.Select((e, i) => b.Add($"<< /Type /Annot /Subtype /FreeText /Rect [100 {700 - (i * 60)} 300 {740 - (i * 60)}] /F 4 {e} >>")).ToList();
        b.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Annots [{string.Join(' ', annotations.Select(a => $"{a} 0 R"))}] >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }

    /// <summary>
    /// One page with free-text annotations and a note as other editors write them (no private colour keys): an Acrobat
    /// text box (white background fill, blue border, red text, <c>/DA</c> red, <c>/C</c> white), a typewriter text (blue,
    /// text only), a box without appearance (<c>/C</c> pale yellow, <c>/DA</c> green), one with a CMYK <c>/DA</c>, one whose
    /// text colour is only in its appearance (magenta text on a pale grey background), and a sticky note whose icon is a
    /// yellow body with a black outline.
    /// </summary>
    private static byte[] CreateForeignTextPdf()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Reserve();
        var font = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        var content = b.Add(PdfByteBuilder.Stream("BT /F1 12 Tf 72 720 Td (Page text) Tj ET"));
        int Ap(string bbox, string ops) => b.Add($"<< /Type /XObject /Subtype /Form /BBox [{bbox}] /Resources << /Font << /Helv {font} 0 R >> >> /Length {Encoding.ASCII.GetByteCount(ops)} >>\nstream\n{ops}\nendstream");

        var boxAp = Ap("100 500 300 560", "1 1 1 rg 100 500 200 60 re f 0 0 1 RG 1 w 100.5 500.5 199 59 re S BT 1 0 0 rg /Helv 12 Tf 105 540 Td (Text box) Tj ET");
        var box = b.Add($"<< /Type /Annot /Subtype /FreeText /Rect [100 500 300 560] /Contents (Text box) /DA (/Helv 12 Tf 1 0 0 rg) /C [1 1 1] /F 4 /AP << /N {boxAp} 0 R >> >>");
        var twAp = Ap("100 400 300 420", "BT 0 0 1 rg /Helv 12 Tf 100 405 Td (Typewriter) Tj ET");
        var typewriter = b.Add($"<< /Type /Annot /Subtype /FreeText /IT /FreeTextTypeWriter /Rect [100 400 300 420] /Contents (Typewriter) /DA (/Helv 12 Tf 0 0 1 rg) /F 4 /AP << /N {twAp} 0 R >> >>");
        var plain = b.Add("<< /Type /Annot /Subtype /FreeText /Rect [100 300 300 340] /Contents (No appearance) /DA (/Helv 12 Tf 0 0.502 0 rg) /C [1 1 0.8] /F 4 >>");
        var cmyk = b.Add("<< /Type /Annot /Subtype /FreeText /Rect [100 250 300 280] /Contents (CMYK text) /DA (/Helv 10 Tf 1 0 0 0 k) /F 4 >>");
        var apOnlyAp = Ap("320 500 520 540", "0.9 0.9 0.9 rg 320 500 200 40 re f BT 0.8 0 0.8 rg /Helv 12 Tf 325 515 Td (Text colour from appearance) Tj ET");
        var apOnly = b.Add($"<< /Type /Annot /Subtype /FreeText /Rect [320 500 520 540] /Contents (Text colour from appearance) /DA (/Helv 12 Tf) /F 4 /AP << /N {apOnlyAp} 0 R >> >>");
        var noteAp = Ap("400 600 420 620", "0 0 0 RG 1 1 0 rg 400.5 600.5 19 19 re B");
        var note = b.Add($"<< /Type /Annot /Subtype /Text /Rect [400 600 420 620] /Contents (note) /C [1 1 0] /F 4 /AP << /N {noteAp} 0 R >> >>");

        b.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Resources << /Font << /F1 {font} 0 R >> >> "
            + $"/Annots [{box} 0 R {typewriter} 0 R {plain} 0 R {cmyk} 0 R {apOnly} 0 R {note} 0 R] >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }

    /// <summary>
    /// One Letter page with five markup annotations as another editor writes them, each with an appearance stream and
    /// none with Preview Clone's private colour keys: a highlight (filled band, multiply blend, <c>/C</c> yellow), a
    /// highlight without <c>/C</c> (green band), an underline (stroked blue line), a strike-out drawn as a thin red filled
    /// rectangle, an ink path (stroked green) and a square (pale yellow interior, purple outline).
    /// </summary>
    private static byte[] CreateForeignMarkupPdf()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Reserve();
        var font = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        var content = b.Add(PdfByteBuilder.Stream("BT /F1 18 Tf 72 695 Td (Highlighted words) Tj 0 -60 Td (Underlined words) Tj ET"));
        var multiply = b.Add("<< /Type /ExtGState /BM /Multiply /CA 1 /ca 1 >>");

        int Appearance(string bbox, string ops, bool withMultiply = false)
        {
            var resources = withMultiply ? $" /Resources << /ExtGState << /GS0 {multiply} 0 R >> >>" : string.Empty;
            return b.Add($"<< /Type /XObject /Subtype /Form /BBox [{bbox}]{resources} /Length {Encoding.ASCII.GetByteCount(ops)} >>\nstream\n{ops}\nendstream");
        }

        var highlightAp = Appearance("72 690 300 712", "/GS0 gs 1 0.902 0 rg 72 690 m 300 690 l 300 712 l 72 712 l h f", withMultiply: true);
        var highlight = b.Add("<< /Type /Annot /Subtype /Highlight /Rect [72 690 300 712] /QuadPoints [72 712 300 712 72 690 300 690] "
            + $"/C [1 0.902 0] /Contents (acrobat highlight) /T (Other app) /F 4 /AP << /N {highlightAp} 0 R >> >>");
        var greenAp = Appearance("72 600 300 622", "/GS0 gs 0.2 0.8 0.2 rg 72 600 228 22 re f", withMultiply: true);
        var green = b.Add("<< /Type /Annot /Subtype /Highlight /Rect [72 600 300 622] /QuadPoints [72 622 300 622 72 600 300 600] "
            + $"/Contents (highlight without C) /F 4 /AP << /N {greenAp} 0 R >> >>");
        var underlineAp = Appearance("72 630 300 640", "0 0 1 RG 1.2 w 72 633 m 300 633 l S");
        var underline = b.Add("<< /Type /Annot /Subtype /Underline /Rect [72 630 300 640] /QuadPoints [72 652 300 652 72 632 300 632] "
            + $"/C [0 0 1] /F 4 /AP << /N {underlineAp} 0 R >> >>");
        var strikeAp = Appearance("72 560 300 575", "1 0 0 rg 72 566 228 1.5 re f");
        var strike = b.Add("<< /Type /Annot /Subtype /StrikeOut /Rect [72 560 300 575] /QuadPoints [72 575 300 575 72 560 300 560] "
            + $"/C [1 0 0] /F 4 /AP << /N {strikeAp} 0 R >> >>");
        var inkAp = Appearance("100 400 260 480", "0 0.502 0 RG 3 w 1 J 1 j 105 405 m 180 470 l 255 410 l S");
        var ink = b.Add("<< /Type /Annot /Subtype /Ink /Rect [100 400 260 480] /InkList [[105 405 180 470 255 410]] /BS << /W 3 >> "
            + $"/C [0 0.502 0] /F 4 /AP << /N {inkAp} 0 R >> >>");

        var squareAp = Appearance("380 400 480 460", "1 1 0.8 rg 0.502 0 0.502 RG 2 w 381 401 98 58 re B");
        var square = b.Add("<< /Type /Annot /Subtype /Square /Rect [380 400 480 460] /C [0.502 0 0.502] /IC [1 1 0.8] /BS << /W 2 >> "
            + $"/F 4 /AP << /N {squareAp} 0 R >> >>");

        b.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Resources << /Font << /F1 {font} 0 R >> >> "
            + $"/Annots [{highlight} 0 R {green} 0 R {underline} 0 R {strike} 0 R {ink} 0 R {square} 0 R] >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }
}
