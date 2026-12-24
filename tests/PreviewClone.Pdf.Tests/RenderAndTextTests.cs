using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

public sealed class RenderAndTextTests(PdfFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static int CountDarkPixels(ImageFrameBuffer buffer)
    {
        var count = 0;
        for (var y = 0; y < buffer.Height; y++)
        {
            var row = buffer.GetRowReadOnly(y);
            for (var x = 0; x < buffer.Width; x++)
            {
                var o = x * 4;
                if (row[o + 3] == 255 && row[o] < 128 && row[o + 1] < 128 && row[o + 2] < 128)
                {
                    count++;
                }
            }
        }

        return count;
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(2.0)]
    public async Task Render_WholePage_HasPageSizeOpaquePaperAndInk(double scale)
    {
        var document = await fixture.OpenStandardAsync();
        var handle = fixture.Engine.GetHandle(document);

        var buffer = await handle.RenderAsync(PdfRenderRequest.ForDisplay(0, scale), Ct);

        Assert.Equal(PixelFormatKind.Bgra8Premultiplied, buffer.Format);
        Assert.Equal((int)Math.Round(612 * scale), buffer.Width);
        Assert.Equal((int)Math.Round(792 * scale), buffer.Height);
        Assert.Equal([255, 255, 255, 255], buffer.GetPixel(2, 2).ToArray());
        Assert.True(CountDarkPixels(buffer) > 50 * scale * scale, "The text was not rendered.");
    }

    [Fact]
    public async Task Render_Tile_MatchesTheSameRegionOfTheWholePage()
    {
        var document = await fixture.OpenStandardAsync();
        var handle = fixture.Engine.GetHandle(document);
        const double scale = 1.5;
        var tileRect = new PixelRect(90, 110, 256, 128); // covers the start of "Hello World" (baseline y=700 → 138 px from top)

        var full = await handle.RenderAsync(PdfRenderRequest.ForDisplay(0, scale), Ct);
        var tile = await handle.RenderAsync(new PdfRenderRequest(0, scale, tileRect, PdfRenderRequest.DefaultDisplayFlags, PdfRenderPurpose.Display), Ct);

        Assert.Equal(tileRect.Width, tile.Width);
        Assert.Equal(tileRect.Height, tile.Height);
        Assert.True(CountDarkPixels(tile) > 20, "The tile shows no text.");
        long totalDifference = 0;
        for (var y = 0; y < tile.Height; y++)
        {
            var a = tile.GetRowReadOnly(y);
            var b = full.GetRowReadOnly(y + tileRect.Y).Slice(tileRect.X * 4, tileRect.Width * 4);
            for (var i = 0; i < a.Length; i++)
            {
                totalDifference += Math.Abs(a[i] - b[i]);
            }
        }

        var meanDifference = totalDifference / (double)(tile.Width * tile.Height * 4);
        Assert.True(meanDifference < 1.0, $"Tile differs from the page region by {meanDifference:F3} per channel.");
    }

    [Fact]
    public async Task Render_RotatedPageSwapsDimensions_AndGrayscaleFlagRemovesColour()
    {
        fixture.RequirePdfium();
        var bytes = await TestPdfFactory.CreateAsync(fixture.Worker, new TestPage(400, 300, Image: true, QuarterTurns: 0), new TestPage(400, 300, [new("Rotated", 50, 150)], QuarterTurns: 1));
        var document = await fixture.OpenAsync(bytes);
        var handle = fixture.Engine.GetHandle(document);

        var rotated = await handle.RenderAsync(PdfRenderRequest.ForDisplay(1, 1), Ct);
        var gray = await handle.RenderAsync(new PdfRenderRequest(0, 0.5, null, PdfRenderFlags.Grayscale, PdfRenderPurpose.Print), Ct);
        var colour = await handle.RenderAsync(new PdfRenderRequest(0, 0.5, null, PdfRenderFlags.None, PdfRenderPurpose.Print), Ct);

        Assert.Equal((300, 400), (rotated.Width, rotated.Height));
        var c = colour.GetPixel(100, 75).ToArray();
        Assert.True(Math.Abs(c[2] - c[0]) > 30, "The fixture image should be colourful.");
        var g = gray.GetPixel(100, 75).ToArray();
        Assert.True(Math.Abs(g[0] - g[1]) <= 1 && Math.Abs(g[1] - g[2]) <= 1, $"Grayscale render produced colour {string.Join(',', g)}.");
    }

    [Fact]
    public async Task Text_ExtractionSearchAndHitTesting()
    {
        var document = await fixture.OpenStandardAsync();
        var handle = fixture.Engine.GetHandle(document);

        Assert.Equal("Hello World from PDFium", (await handle.GetPageTextAsync(0, Ct)).Trim());

        var hits = await handle.SearchAsync("hello", PdfSearchOptions.Default, Ct);
        Assert.Equal([0, 2], hits.Select(h => h.PageIndex));
        var first = hits[0];
        Assert.Equal(0, first.CharIndex);
        Assert.Equal(5, first.CharCount);
        Assert.Contains("Hello World", first.Excerpt);
        var quad = Assert.Single(first.Quads);
        Assert.InRange(quad.Left, 70, 76);
        Assert.InRange(quad.Bottom, 690, 730);
        Assert.InRange(quad.Width, 30, 90);

        var rects = await handle.GetTextRectsAsync(0, 0, 5, Ct);
        var rect = Assert.Single(rects);
        Assert.True(rect.IsNear(quad, 0.5));
        var index = await handle.GetTextCharIndexAtAsync(0, rect.Center, Ct);
        Assert.InRange(index, 0, 4);
        Assert.Equal(-1, await handle.GetTextCharIndexAtAsync(0, new PointD(500, 50), Ct));
    }

    [Fact]
    public async Task Search_HonoursMatchCaseWholeWordPagesAndMaxHits()
    {
        var document = await fixture.OpenStandardAsync();
        var handle = fixture.Engine.GetHandle(document);

        Assert.Single(await handle.SearchAsync("Hello", new PdfSearchOptions(MatchCase: true), Ct));
        Assert.Empty(await handle.SearchAsync("hell", new PdfSearchOptions(WholeWord: true), Ct));
        Assert.Equal(2, (await handle.SearchAsync("hell", PdfSearchOptions.Default, Ct)).Count);
        Assert.Equal([2], (await handle.SearchAsync("hello", new PdfSearchOptions(PageIndices: [1, 2]), Ct)).Select(h => h.PageIndex));
        Assert.Single(await handle.SearchAsync("o", new PdfSearchOptions(MaxHits: 1), Ct));
    }

    [Fact]
    public async Task Outline_LinksAndFormFields_AreRead()
    {
        var document = await fixture.OpenAsync(PdfByteBuilder.CreateNavigationPdf());
        var handle = fixture.Engine.GetHandle(document);

        var outline = await handle.GetOutlineAsync(Ct);
        Assert.Equal(["Chapter 1", "Chapter 2"], outline.Select(n => n.Title));
        Assert.Equal(0, outline[0].PageIndex);
        Assert.Equal(2, outline[1].PageIndex);
        var child = Assert.Single(outline[0].Children);
        Assert.Equal(("Section 1.1", 1), (child.Title, child.PageIndex));

        var links = await handle.GetLinksAsync(0, Ct);
        Assert.Equal(2, links.Count);
        var internalLink = Assert.Single(links, l => l.IsInternal);
        Assert.Equal(3, internalLink.DestinationPageIndex);
        Assert.True(internalLink.Bounds.IsNear(new RectD(72, 600, 200, 30), 0.5), internalLink.Bounds.ToString());
        Assert.Equal("https://example.com/docs", Assert.Single(links, l => !l.IsInternal).Uri);

        Assert.Empty(await handle.GetFormFieldsAsync(0, Ct));
        var field = Assert.Single(await handle.GetFormFieldsAsync(1, Ct));
        Assert.Equal(("customer", PdfFormFieldKind.TextField, "Alice", 1), (field.Name, field.Kind, field.Value, field.PageIndex));
        Assert.Equal("ii", await handle.GetPageLabelAsync(1, Ct));
    }

    [Fact]
    public async Task ParallelRenders_FromManyThreads_AreSerialisedAndDeterministic()
    {
        var a = fixture.Engine.GetHandle(await fixture.OpenStandardAsync());
        var b = fixture.Engine.GetHandle(await fixture.OpenAsync(PdfByteBuilder.CreateNavigationPdf()));
        var reference = new[]
        {
            await a.RenderAsync(PdfRenderRequest.ForDisplay(0, 0.5), Ct),
            await b.RenderAsync(PdfRenderRequest.ForDisplay(0, 0.5), Ct),
        };

        var results = await Task.WhenAll(Enumerable.Range(0, 48).Select(i => Task.Run(
            async () => (Index: i % 2, Buffer: await (i % 2 == 0 ? a : b).RenderAsync(PdfRenderRequest.ForDisplay(0, 0.5), Ct)),
            Ct)));

        Assert.All(results, r => Assert.True(r.Buffer.ContentEquals(reference[r.Index]), $"Render {r.Index} differed."));
    }
}
