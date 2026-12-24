using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Export.Tests;

/// <summary>
/// M2-DESIGN §4 "Export scrubs too", end to end with the real PDF engine and scrubber (PDFium): a generated two-page PDF
/// gets one staged redaction in <see cref="PdfDocState.StagedRedactions"/> (page 1) and one staged overlay redaction (page
/// 2). The exported PDF must not contain the redacted strings in its raw bytes, any decoded stream or its extracted text;
/// exported page images must show only the black box where the text was; the open document must still contain the text and
/// keep both staged boxes. The fakes-based rules are in <see cref="ExportRedactionTests"/>.
/// </summary>
public sealed class RealPdfExportRedactionTests : IAsyncDisposable
{
    private const string FirstSecret = "SECRET-4111-2222";
    private const string SecondSecret = "HIDDEN-9876-5432";
    private const string PublicText = "Public line stays";
    private const double Scale = ExportService.DefaultPdfRenderDpi / 72.0;

    private readonly string _folder = TestDocs.NewFolder();
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddSingleton<IOverlaySceneGraphFactory, InMemoryOverlayFactory>()
        .AddPreviewClonePdf()
        .BuildServiceProvider();

    private readonly FakeCodecRegistry _codecs = new(TestDocs.Png, TestDocs.Tiff);
    private readonly List<PreviewDocument> _opened = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var document in _opened)
        {
            await document.DisposeAsync();
        }

        await _services.DisposeAsync();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task PdfToPdf_RemovesTheStagedContent_FromBytesStreamsAndText_AndTheOpenDocumentKeepsIt()
    {
        var (doc, original) = await OpenStagedAsync();
        var output = Path.Combine(_folder, "export.pdf");

        var result = await Service().ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Pdf, output), null, Ct);

        Assert.True(result.Succeeded, result.Message ?? result.Error?.ToString());
        Assert.NotNull(result.RedactionReport);
        Assert.True(result.RedactionReport.GlyphsRemoved >= FirstSecret.Length + SecondSecret.Length, result.RedactionReport.ToString());
        Assert.True(result.RedactionReport.Verified, string.Join("; ", result.RedactionReport.Warnings));

        // Positive control: the source really holds both strings.
        Assert.True(PdfRawInspector.ContainsText(original, FirstSecret));
        Assert.True(PdfRawInspector.ContainsText(original, SecondSecret));

        var written = await File.ReadAllBytesAsync(output, Ct);
        Assert.False(PdfRawInspector.ContainsText(written, FirstSecret), "The export still contains the first redacted string.");
        Assert.False(PdfRawInspector.ContainsText(written, SecondSecret), "The export still contains the second redacted string.");
        Assert.False(PdfRawInspector.ContainsText(written, "4111"));
        Assert.False(PdfRawInspector.ContainsText(written, "9876"));

        var text = await ExtractTextAsync(output);
        Assert.DoesNotContain("SECRET", text, StringComparison.Ordinal);
        Assert.DoesNotContain("HIDDEN", text, StringComparison.Ordinal);
        Assert.Contains(PublicText, text, StringComparison.Ordinal);
        Assert.Contains("Second page", text, StringComparison.Ordinal);

        await AssertOpenDocumentKeepsItsStagedContentAsync(doc);
        AssertNoRedactedCopiesLeft();
    }

    [Fact]
    public async Task PdfToPdf_PageSubset_IsExtractedFromTheRedactedCopy()
    {
        var (doc, _) = await OpenStagedAsync();
        var output = Path.Combine(_folder, "page-2.pdf");

        // The page subset that sidebar drag-out also writes.
        var result = await Service().ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Pdf, output, PageIndices: [1]), null, Ct);

        Assert.True(result.Succeeded, result.Message ?? result.Error?.ToString());
        var written = await File.ReadAllBytesAsync(output, Ct);
        Assert.False(PdfRawInspector.ContainsText(written, SecondSecret));
        Assert.False(PdfRawInspector.ContainsText(written, FirstSecret));
        var text = await ExtractTextAsync(output);
        Assert.Contains("Second page", text, StringComparison.Ordinal);
        Assert.DoesNotContain(PublicText, text, StringComparison.Ordinal);
        Assert.DoesNotContain("HIDDEN", text, StringComparison.Ordinal);

        await AssertOpenDocumentKeepsItsStagedContentAsync(doc);
        AssertNoRedactedCopiesLeft();
    }

    [Fact]
    public async Task PdfToPng_RendersOnlyTheBlackBox_WhereTheStagedTextWas_AndTheOpenDocumentKeepsIt()
    {
        var (doc, _) = await OpenStagedAsync();
        var live = doc.EngineHandle as IPdfDocumentHandle ?? throw new InvalidOperationException("No engine handle.");
        var firstBox = await FindAsync(live, 0, FirstSecret);
        var secondBox = await FindAsync(live, 1, SecondSecret);
        var publicBox = await FindAsync(live, 0, PublicText);

        var result = await Service().ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Png, Path.Combine(_folder, "pages.png")), null, Ct);

        Assert.True(result.Succeeded, result.Message ?? result.Error?.ToString());
        Assert.NotNull(result.RedactionReport);
        Assert.Equal(2, _codecs.Encodes.Count);
        var page1 = Assert.Single(_codecs.Encodes[0].Frames);
        var page2 = Assert.Single(_codecs.Encodes[1].Frames);

        // Positive control: the live page renders ink and paper inside the same boxes.
        var livePage1 = await live.RenderAsync(new PdfRenderRequest(0, Scale, null, PdfRenderFlags.Annotations | PdfRenderFlags.FormFields, PdfRenderPurpose.Export), Ct);
        var (liveMin, liveMax) = LumaRange(livePage1, firstBox);
        Assert.True(liveMin < 100 && liveMax > 200, $"live render of the secret: luma {liveMin}..{liveMax}");

        // Exported pixels: a uniform black box (no glyph ink, no paper) under both redactions; the public line is intact.
        var (min1, max1) = LumaRange(page1, firstBox);
        var (min2, max2) = LumaRange(page2, secondBox);
        Assert.True(max1 < 16, $"page 1 box luma {min1}..{max1}");
        Assert.True(max2 < 16, $"page 2 box luma {min2}..{max2}");
        var (publicMin, publicMax) = LumaRange(page1, publicBox);
        Assert.True(publicMin < 100 && publicMax > 200, $"public line luma {publicMin}..{publicMax}");

        await AssertOpenDocumentKeepsItsStagedContentAsync(doc);
        AssertNoRedactedCopiesLeft();
    }

    [Fact]
    public async Task PdfToMultiPageTiff_RendersEveryFrameFromTheRedactedCopy()
    {
        var (doc, _) = await OpenStagedAsync();
        var live = doc.EngineHandle as IPdfDocumentHandle ?? throw new InvalidOperationException("No engine handle.");
        var firstBox = await FindAsync(live, 0, FirstSecret);
        var secondBox = await FindAsync(live, 1, SecondSecret);
        var publicBox = await FindAsync(live, 0, PublicText);

        var result = await Service().ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Tiff, Path.Combine(_folder, "pages.tif")), null, Ct);

        Assert.True(result.Succeeded, result.Message ?? result.Error?.ToString());
        Assert.NotNull(result.RedactionReport);
        var encode = Assert.Single(_codecs.Encodes);
        Assert.Equal(2, encode.Frames.Count);
        Assert.True(LumaRange(encode.Frames[0], firstBox).Max < 16, "page 1 frame still shows the first secret");
        Assert.True(LumaRange(encode.Frames[1], secondBox).Max < 16, "page 2 frame still shows the second secret");
        var (publicMin, publicMax) = LumaRange(encode.Frames[0], publicBox);
        Assert.True(publicMin < 100 && publicMax > 200, $"public line luma {publicMin}..{publicMax}");

        await AssertOpenDocumentKeepsItsStagedContentAsync(doc);
        AssertNoRedactedCopiesLeft();
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------

    private ExportService Service()
        => new(
            _codecs,
            _services.GetRequiredService<IPdfEngine>(),
            _services.GetRequiredService<IPdfStructureEditor>(),
            _services.GetRequiredService<IPdfDocumentFactory>(),
            pdfSecurity: null,
            redaction: _services.GetRequiredService<IPdfRedactionService>());

    /// <summary>Opens the generated PDF and stages one payload redaction (page 1) and one overlay redaction (page 2).</summary>
    private async Task<(PreviewDocument Document, byte[] Original)> OpenStagedAsync()
    {
        if (!_services.GetRequiredService<PdfiumWorker>().IsAvailable)
        {
            Assert.Skip("PDFium is not available on this machine: " + _services.GetRequiredService<PdfiumWorker>().UnavailableReason);
        }

        var bytes = BuildPdf();
        var path = Path.Combine(_folder, "source.pdf");
        await File.WriteAllBytesAsync(path, bytes, Ct);
        var engine = _services.GetRequiredService<IPdfEngine>();
        var doc = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, Ct);
        _opened.Add(doc);
        var handle = engine.GetHandle(doc);
        var pdf = (PdfDocState)doc.Payload;

        var first = Inflate(await FindAsync(handle, 0, FirstSecret), 2);
        var second = Inflate(await FindAsync(handle, 1, SecondSecret), 2);
        pdf.StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), pdf.PageOrder[0].Id, first));
        doc.Overlay.LoadFrom([new AnnotationRecord(Guid.NewGuid(), AnnotationKind.Redact, 1, second, ColorRgba.Black, ColorRgba.Black, 0, null, null, null, null, null, null, false)]);
        return (doc, bytes);
    }

    private async Task AssertOpenDocumentKeepsItsStagedContentAsync(PreviewDocument doc)
    {
        var handle = _services.GetRequiredService<IPdfEngine>().GetHandle(doc);
        Assert.Same(handle, doc.EngineHandle);
        Assert.Single(((PdfDocState)doc.Payload).StagedRedactions);
        Assert.Single(doc.Overlay.ToAnnotationRecords(), r => r.Kind == AnnotationKind.Redact);
        Assert.Contains(FirstSecret, await handle.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
        Assert.Contains(SecondSecret, await handle.GetPageTextAsync(1, Ct), StringComparison.Ordinal);
    }

    private static void AssertNoRedactedCopiesLeft()
    {
        // The folder is shared by every process of the user: another run of these tests, or the App, may be exporting right
        // now. RedactedPdfCopy deletes its file before the export returns, so a copy of these pages that stays is a leftover,
        // and one that goes away belongs to somebody else.
        var folder = Path.Combine(Path.GetTempPath(), "PreviewClone", "RedactedExports");
        if (!Directory.Exists(folder))
        {
            return;
        }

        var started = DateTime.UtcNow;
        var recent = Directory.GetFiles(folder).Where(f => File.GetLastWriteTimeUtc(f) > started.AddMinutes(-1)).ToList();
        while (recent.RemoveAll(f => !HoldsTheTestPages(f)) >= 0 && recent.Count > 0)
        {
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15), "A redacted temporary copy was left behind: " + string.Join(", ", recent));
            Thread.Sleep(200);
        }

        static bool HoldsTheTestPages(string file)
        {
            try
            {
                // Shared for deleting: reading must not keep the owner from removing its file.
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                return PdfRawInspector.ContainsText(buffer.ToArray(), "Second page");
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return true; // Being written or removed: look again.
            }
        }
    }

    private async Task<string> ExtractTextAsync(string path)
    {
        var engine = _services.GetRequiredService<IPdfEngine>();
        var doc = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, Ct);
        try
        {
            var handle = engine.GetHandle(doc);
            var pages = new List<string>();
            for (var p = 0; p < handle.PageCount; p++)
            {
                pages.Add(await handle.GetPageTextAsync(p, Ct));
            }

            return string.Join("\n", pages);
        }
        finally
        {
            await doc.DisposeAsync();
        }
    }

    private static async Task<RectD> FindAsync(IPdfDocumentHandle handle, int page, string text)
    {
        var hits = await handle.SearchAsync(text, new PdfSearchOptions(MatchCase: true, PageIndices: [page]), Ct);
        var hit = Assert.Single(hits);
        return RectD.BoundingBox(hit.Quads.SelectMany(q => new[] { q.TopLeft, q.BottomRight }));
    }

    private static RectD Inflate(RectD r, double by) => new(r.X - by, r.Y - by, r.Width + (2 * by), r.Height + (2 * by));

    /// <summary>The luma range of the pixels inside a user-space box (shrunk by one point) of a Letter page rendered at <see cref="Scale"/>.</summary>
    private static (int Min, int Max) LumaRange(ImageFrameBuffer frame, RectD userBox)
    {
        Assert.True(frame.Format is PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight, frame.Format.ToString());
        var x0 = (int)Math.Ceiling((userBox.Left + 1) * Scale);
        var x1 = (int)Math.Floor((userBox.Right - 1) * Scale);
        var y0 = (int)Math.Ceiling((792 - userBox.Bottom + 1) * Scale);
        var y1 = (int)Math.Floor((792 - userBox.Top - 1) * Scale);
        Assert.True(x1 > x0 && y1 > y0, $"box {userBox} maps to no pixels");
        int min = 255, max = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = frame.GetRow(y);
            for (var x = x0; x < x1; x++)
            {
                var luma = ((row[(x * 4) + 2] * 299) + (row[(x * 4) + 1] * 587) + (row[x * 4] * 114)) / 1000;
                min = Math.Min(min, luma);
                max = Math.Max(max, luma);
            }
        }

        return (min, max);
    }

    /// <summary>Two Letter pages in Helvetica: page 1 holds the first secret and a public line, page 2 the second secret.</summary>
    private static byte[] BuildPdf()
    {
        string[] contents =
        [
            $"BT /F1 14 Tf 72 720 Td (Account:) Tj ET BT /F1 14 Tf 180 720 Td ({FirstSecret}) Tj ET BT /F1 14 Tf 72 660 Td ({PublicText}) Tj ET",
            $"BT /F1 14 Tf 72 720 Td (Second page) Tj ET BT /F1 14 Tf 72 680 Td ({SecondSecret}) Tj ET",
        ];
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [4 0 R 6 0 R] /Count 2 >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 5 0 R /Resources << /Font << /F1 3 0 R >> >> >>",
            Stream(contents[0]),
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 7 0 R /Resources << /Font << /F1 3 0 R >> >> >>",
            Stream(contents[1]),
        };

        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());

        static string Stream(string content) => $"<< /Length {content.Length} >>\nstream\n{content}\nendstream";
    }

    /// <summary>Overlay stand-in (the Overlay layer is not referenced by the Export tests).</summary>
    private sealed class InMemoryOverlayFactory : IOverlaySceneGraphFactory
    {
        public IOverlaySceneGraph Create(DocumentKind kind) => new InMemoryOverlaySceneGraph();
    }
}
