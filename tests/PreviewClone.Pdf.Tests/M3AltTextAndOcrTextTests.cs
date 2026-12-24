using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Editing;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.M3TestHelpers;

namespace PreviewClone.Pdf.Tests;

/// <summary>Figure alt text (M3-DESIGN §5) and embedded invisible OCR text (M3-DESIGN §3).</summary>
public sealed class M3AltTextAndOcrTextTests(PdfFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PdfiumAltTextService _alt = new();

    [Fact]
    public async Task AltText_IsWrittenToTheFigure_AndSurvivesSaveAndReopen()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: true)));
        var image = new PdfImageObjectRef(0, 0);

        Assert.True(await _alt.IsTaggedAsync(handle, Ct));
        Assert.Null(await _alt.GetFigureAltTextAsync(handle, image, Ct));
        Assert.Equal(PdfAltTextResult.Written, await _alt.SetFigureAltTextAsync(handle, image, "A red and a blue rectangle", Ct));
        Assert.Equal("A red and a blue rectangle", await _alt.GetFigureAltTextAsync(handle, image, Ct));

        var (reopened, bytes) = await SaveAndReopenAsync(fixture, handle, PdfSaveOptions.Default with { Sanitize = true });
        Assert.Equal("A red and a blue rectangle", await _alt.GetFigureAltTextAsync(reopened, image, Ct));
        var reader = PdfFileReader.Open(bytes);
        var figure = reader.ObjectNumbers.Select(reader.GetObject).OfType<PdfDictionary>().Single(d => d.GetName("S") == "Figure");
        Assert.Equal("A red and a blue rectangle", ((PdfString)reader.Resolve(figure["Alt"])!).ToText());
        Assert.Equal("Caption text", (await reopened.GetPageTextAsync(0, Ct)).Trim()); // still a valid, readable file
    }

    [Fact]
    public async Task AltText_KeepsNonAsciiText_AndCanBeCleared()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: true)));
        var image = new PdfImageObjectRef(0, 0);

        await _alt.SetFigureAltTextAsync(handle, image, "Kırmızı ve mavi dikdörtgen", Ct);
        Assert.Equal("Kırmızı ve mavi dikdörtgen", await _alt.GetFigureAltTextAsync(handle, image, Ct));
        Assert.Equal(PdfAltTextResult.Written, await _alt.SetFigureAltTextAsync(handle, image, null, Ct));
        Assert.Null(await _alt.GetFigureAltTextAsync(handle, image, Ct));
    }

    [Fact]
    public async Task AltText_ReportsUntaggedDocuments_AndContentNotOwnedByAFigure()
    {
        var untagged = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: false)));
        var paragraph = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: true, ownerType: "P")));

        Assert.False(await _alt.IsTaggedAsync(untagged, Ct));
        Assert.Equal(PdfAltTextResult.NotTagged, await _alt.SetFigureAltTextAsync(untagged, new PdfImageObjectRef(0, 0), "x", Ct));
        Assert.Equal(PdfAltTextResult.NoFigure, await _alt.SetFigureAltTextAsync(paragraph, new PdfImageObjectRef(0, 0), "x", Ct));
    }

    [Fact]
    public async Task InvisibleText_IsExtractableAndSearchable_ButNotDrawn()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: false)));
        var plain = await RenderAsync(handle);
        var layer = Layer(0, ("Scanned", new RectD(300, 300, 80, 16)), ("invoice", new RectD(390, 300, 70, 16)));

        var (reopened, _) = await SaveAndReopenAsync(fixture, handle, PdfSaveOptions.Default with { InvisibleText = [layer] });

        var text = await reopened.GetPageTextAsync(0, Ct);
        Assert.Contains("Scanned", text, StringComparison.Ordinal);
        Assert.Contains("invoice", text, StringComparison.Ordinal);
        var hit = Assert.Single(await reopened.SearchAsync("invoice", new PdfSearchOptions(), Ct));
        Assert.True(hit.Quads.Any(r => r.Normalize().Intersect(new RectD(390, 300, 70, 16)).Width > 30), "the hit is not where the word was recognised");
        Assert.True((await RenderAsync(reopened)).ContentEquals(plain), "invisible text must not change the rendering");
        Assert.Equal("Caption text", (await handle.GetPageTextAsync(0, Ct)).Trim()); // the open document is unchanged
    }

    [Fact]
    public async Task InvisibleText_SkipsWordsOverNativeText()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: false)));
        var caption = await RedactionTestHelpers.FindAsync(handle, 0, "Caption");
        var layer = Layer(0, ("Caption", caption), ("Extra", new RectD(300, 200, 60, 16)));

        var (reopened, _) = await SaveAndReopenAsync(fixture, handle, PdfSaveOptions.Default with { InvisibleText = [layer] });

        var text = await reopened.GetPageTextAsync(0, Ct);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "Caption"));
        Assert.Contains("Extra", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvisibleText_OutsideWinAnsi_IsExtractableThroughToUnicodeFonts(bool sanitize)
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: false)));
        var plain = await RenderAsync(handle);
        var layer = Layer(
            0,
            ("Doğru", new RectD(300, 300, 60, 16)),
            ("şehir", new RectD(370, 300, 60, 16)),
            ("Invoice", new RectD(300, 250, 70, 16)),
            ("Ελλάδα", new RectD(380, 250, 80, 16)));

        var (reopened, bytes) = await SaveAndReopenAsync(fixture, handle, PdfSaveOptions.Default with { InvisibleText = [layer], Sanitize = sanitize });

        var text = await reopened.GetPageTextAsync(0, Ct);
        Assert.All(["Doğru", "şehir", "Invoice", "Ελλάδα"], w => Assert.Contains(w, text, StringComparison.Ordinal));
        var hit = Assert.Single(await reopened.SearchAsync("şehir", new PdfSearchOptions(), Ct));
        Assert.True(hit.Quads.Any(r => r.Normalize().Intersect(new RectD(370, 300, 60, 16)).Width > 25), "the hit is not where the word was recognised");
        Assert.True((await RenderAsync(reopened)).ContentEquals(plain), "invisible text must not change the rendering");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "Caption text"));
        Assert.Contains("/" + InvisibleTextPatch.FontPrefix, System.Text.Encoding.Latin1.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public void InvisibleTextPatch_SplitsCharactersAcrossFonts_WhenOneFontRunsOutOfCodes()
    {
        // 300 distinct CJK characters in 30 words need two simple fonts (254 codes each).
        var words = Enumerable.Range(0, 30).Select(i => new InvisibleWord(
            0,
            new string([.. Enumerable.Range(0x4E00 + (i * 10), 10).Select(c => (char)c)]),
            QuadD.FromRect(new RectD(20 + (i % 5 * 110), 100 + (i / 5 * 30), 100, 20)))).ToArray();
        var update = new PdfIncrementalUpdate(PdfFileReader.Open(M3Pdfs.CreateImagePdf(tagged: false)));

        Assert.Equal(30, InvisibleTextPatch.Apply(update, words));

        var reader = PdfFileReader.Open(update.Build());
        var page = PdfFileStructure.GetPageRefs(reader)[0].Page;
        var fonts = reader.ResolveDictionary(reader.ResolveDictionary(page["Resources"])!["Font"])!;
        Assert.Equal(2, fonts.Entries.Count(e => e.Key.StartsWith(InvisibleTextPatch.FontPrefix, StringComparison.Ordinal)));
        Assert.True(fonts.ContainsKey("F1"), "the page's own fonts are kept");
    }

    [Fact]
    public void InvisibleWordMatrix_MapsTheAdvanceOntoARotatedQuad()
    {
        // A word quad rotated by 30 degrees: 100 pt wide, 20 pt high, bottom-left at (200, 300).
        var rotation = Matrix2D.CreateRotation(30, new PointD(200, 300));
        var quad = new QuadD(new PointD(200, 320), new PointD(300, 320), new PointD(300, 300), new PointD(200, 300)).Transform(rotation);

        var m = NativeDocument.InvisibleWordMatrix(quad, advance: 4);

        Assert.True(m.Transform(new PointD(4, -0.21)).IsNear(quad.BottomRight, 1e-6), "the advance ends at the bottom-right corner");
        Assert.True(m.Transform(new PointD(0, 0.79)).IsNear(quad.TopLeft, 1e-6), "one em spans the quad height");
    }

    internal static TextLayer Layer(int page, params (string Text, RectD Box)[] words)
    {
        var ocrWords = words.Select(w =>
        {
            var r = w.Box.Normalize();
            var quad = new QuadD(new PointD(r.Left, r.Bottom), new PointD(r.Right, r.Bottom), new PointD(r.Right, r.Top), new PointD(r.Left, r.Top));
            return new OcrWord(w.Text, quad, 0.9);
        }).ToArray();
        return new TextLayer(page, CoordinateSpaceKind.PdfPagePoints, [OcrLine.FromWords(ocrWords)], TextLayerSource.Ocr, "en", VisionTier.CpuFallback);
    }
}
