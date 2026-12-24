using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Export.Internal;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Export.Tests;

/// <summary>
/// M3 Export: "Embed recognised text", SignatureItem / FormTextItem written by PDF export and burned into saved images,
/// and the image alt text written into the saved file.
/// </summary>
public sealed class M3ExportTests : IDisposable
{
    private readonly string _folder = TestDocs.NewFolder();
    private readonly FakeCodecRegistry _codecs = TestDocs.Codecs();
    private readonly FakePdfEngine _engine = new();
    private readonly FakePdfEditor _editor = new();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task EmbedRecognizedText_WholeDocument_PassesOnlyOcrPagesAsInvisibleText()
    {
        var doc = await PdfAsync("scan.pdf", pages: 3);
        var layers = new FakeTextLayers { [0] = Layer(0, TextLayerSource.Native), [1] = Layer(1, TextLayerSource.Ocr), [2] = Layer(2, TextLayerSource.Mixed) };

        var result = await Service(layers).ExportAsync(Spec(doc, "out.pdf") with { EmbedRecognizedText = true }, null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        var embedded = Assert.Single(Assert.Single(_editor.SaveOptions).InvisibleText!);
        Assert.Equal(1, embedded.PageIndex);
        Assert.Equal("Invoice 2026", embedded.Text);
        Assert.Contains("1 page", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmbedRecognizedText_WithoutOcrPages_SavesWithoutInvisibleText()
    {
        var doc = await PdfAsync("born-digital.pdf", pages: 2);
        var layers = new FakeTextLayers { [0] = Layer(0, TextLayerSource.Native), [1] = TextLayer.Empty(1, CoordinateSpaceKind.PdfPagePoints) with { Source = TextLayerSource.Ocr } };

        var result = await Service(layers).ExportAsync(Spec(doc, "out.pdf") with { EmbedRecognizedText = true }, null, default);

        Assert.Null(Assert.Single(_editor.SaveOptions).InvisibleText);
        Assert.Equal(2, layers.Requests);
        Assert.True(string.IsNullOrEmpty(result.Message));
    }

    [Fact]
    public async Task EmbedRecognizedText_Off_NeverQueriesTheTextLayers()
    {
        var doc = await PdfAsync("scan.pdf", pages: 2);
        var layers = new FakeTextLayers { [0] = Layer(0, TextLayerSource.Ocr) };

        await Service(layers).ExportAsync(Spec(doc, "out.pdf"), null, default);

        Assert.Equal(0, layers.Requests);
        Assert.Null(Assert.Single(_editor.SaveOptions).InvisibleText);
    }

    [Fact]
    public async Task EmbedRecognizedText_PageSubset_WritesRenumberedLayersIntoAPrivateExtractedCopy()
    {
        var doc = await PdfAsync("scan.pdf", pages: 3);
        var layers = new FakeTextLayers { [0] = Layer(0, TextLayerSource.Native), [2] = Layer(2, TextLayerSource.Ocr) };
        var output = Path.Combine(_folder, "part.pdf");

        var result = await Service(layers).ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Pdf, output, PageIndices: [2, 0]) { EmbedRecognizedText = true }, null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.Equal(["extract:2,0", "save"], _editor.Calls);
        Assert.Same((FakePdfHandle)doc.EngineHandle!, _editor.ExtractedFrom[0]);
        var embedded = Assert.Single(Assert.Single(_editor.SaveOptions).InvisibleText!);
        Assert.Equal(0, embedded.PageIndex);
        Assert.Null(embedded.PageId);
        Assert.Equal("FAKEPDF:2", await File.ReadAllTextAsync(output));
        var copy = Assert.Single(_engine.Opened);
        Assert.False(File.Exists(copy.FilePath), "The private copy must be deleted.");
    }

    [Fact]
    public async Task EmbedRecognizedText_WithStagedRedactions_IsNeverEmbedded()
    {
        var doc = await PdfAsync("contract.pdf", pages: 2);
        var pdf = (PdfDocState)doc.Payload;
        pdf.StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), pdf.PageOrder[0].Id, new RectD(1, 1, 5, 5)));
        var layers = new FakeTextLayers { [0] = Layer(0, TextLayerSource.Ocr) };
        var service = new ExportService(_codecs, _engine, _editor, redaction: new FakeRedactionService(_editor.Calls), textLayers: layers);

        var result = await service.ExportAsync(Spec(doc, "out.pdf") with { EmbedRecognizedText = true }, null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.Equal(0, layers.Requests);
        Assert.Empty(_editor.SaveOptions);
        Assert.Contains("not embedded", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmbedRecognizedText_WithoutTextRecognition_ExportsAndSaysSo()
    {
        var doc = await PdfAsync("scan.pdf", pages: 1);

        var result = await Service(textLayers: null).ExportAsync(Spec(doc, "out.pdf") with { EmbedRecognizedText = true }, null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.Null(Assert.Single(_editor.SaveOptions).InvisibleText);
        Assert.Contains("not available", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RecognizedTextPlanner_RenumbersToCopyOrder_AndFiltersEmbeddableLayers()
    {
        var ocr2 = Layer(2, TextLayerSource.Ocr) with { PageId = Guid.NewGuid() };
        var ocr5 = Layer(5, TextLayerSource.Ocr);

        var renumbered = RecognizedTextPlanner.Renumber([ocr2, ocr5], [5, 1, 2, 5]);

        Assert.Equal([0, 2, 3], renumbered.Select(l => l.PageIndex));
        Assert.All(renumbered, l => Assert.Null(l.PageId));
        Assert.True(RecognizedTextPlanner.IsEmbeddable(ocr2));
        Assert.False(RecognizedTextPlanner.IsEmbeddable(Layer(0, TextLayerSource.Mixed)));
        Assert.False(RecognizedTextPlanner.IsEmbeddable(Layer(0, TextLayerSource.Ocr) with { Space = CoordinateSpaceKind.ImagePixels }));
        Assert.False(RecognizedTextPlanner.IsEmbeddable(null));
    }

    [Fact]
    public async Task PdfExport_SignatureAndFormText_AreWrittenLikeSave()
    {
        var path = Path.Combine(_folder, "form.pdf");
        await File.WriteAllTextAsync(path, "FAKEPDF:2");
        var graph = new OverlaySceneGraph(DocumentKind.Pdf);
        var payload = new PdfDocState(Enumerable.Range(0, 2).Select(i => PdfPageRef.Create(i, PdfPageGeometry.Letter)));
        var doc = new PreviewDocument(payload, path, graph) { EngineHandle = new FakePdfHandle(2) };
        var signature = SignatureItem.Create(TwoBarSignature(), new RectD(72, 100, 144, 72), isYAxisUp: true, SignatureItem.BlueInk) with { PageIndex = 1 };
        graph.Add(signature);
        graph.Add(FormTextItem.FromField(new VirtualFormField(Guid.NewGuid(), 0, new RectD(72, 600, 200, 20), DetectedFormFieldKind.Text), "Alex Example"));

        var result = await Service(null).ExportAsync(Spec(doc, "signed.pdf"), null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        var handle = (FakePdfHandle)doc.EngineHandle!;
        var stamp = Assert.Single(handle.Annotations[1]);
        Assert.True(stamp.IsSignatureStamp);
        Assert.Equal(AnnotationPrivateMarkers.Signature, stamp.PrivateMarker);
        Assert.Equal(SignatureItem.BlueInk, stamp.VectorAppearance!.Fill);
        var text = Assert.Single(handle.Annotations[0]);
        Assert.Equal(AnnotationPrivateMarkers.FormText, text.PrivateMarker);
        Assert.Equal("Alex Example", text.Contents);
        Assert.False(text.HasBorder);
    }

    [Fact]
    public async Task ImageSave_SignatureAndFormText_AreBurnedIntoThePixels()
    {
        var path = Path.Combine(_folder, "receipt.png");
        await File.WriteAllTextAsync(path, "original");
        var graph = new OverlaySceneGraph(DocumentKind.Image);
        var image = new ImageDocState([ImageFrameBuffer.CreateFilled(40, 20, 255, 255, 255, 255)]) { SourceFormatId = WellKnownFormatIds.Png, DpiX = 72, DpiY = 72 };
        var doc = new PreviewDocument(image, path, graph);
        graph.Add(SignatureItem.Create(TwoBarSignature(), new RectD(2, 2, 16, 8), isYAxisUp: false, SignatureItem.BlueInk));
        graph.Add(FormTextItem.FromField(new VirtualFormField(Guid.NewGuid(), 0, new RectD(20, 10, 18, 8), DetectedFormFieldKind.Text), "Sam"));
        await TestDocs.MakeDirtyAsync(doc);
        var rasterizer = new GeometryBurnInRasterizer();

        await new DocumentPersistenceService(_codecs, rasterizer: rasterizer).SaveAsync(doc, default);

        var saved = Assert.Single(Assert.Single(_codecs.Encodes).Frames);
        Assert.Equal(Bgra(SignatureItem.BlueInk), Pixel(saved, 3, 5));
        Assert.Equal(Bgra(SignatureItem.BlueInk), Pixel(saved, 16, 5));
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(saved, 10, 5));
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(saved, 30, 2));
        Assert.Contains(rasterizer.Texts, t => t == "Sam");
    }

    [Fact]
    public async Task ImageSave_ChangedAltText_IsWrittenIntoTheSavedFile()
    {
        var path = Path.Combine(_folder, "photo.jpg");
        await File.WriteAllTextAsync(path, "original");
        var doc = TestDocs.Image(path);
        doc.Metadata.AltText = "  A lighthouse on a cliff ";
        await TestDocs.MakeDirtyAsync(doc);
        var metadata = new FakeMetadataService { StoredAltText = null };

        await new DocumentPersistenceService(_codecs, metadata: metadata).SaveAsync(doc, default);

        Assert.Equal(["A lighthouse on a cliff"], metadata.Writes);
    }

    [Fact]
    public async Task ImageSave_AltTextAlreadyInFileOrUnsupported_NeverFailsOrRewrites()
    {
        var path = Path.Combine(_folder, "photo.jpg");
        await File.WriteAllTextAsync(path, "original");
        var doc = TestDocs.Image(path);
        doc.Metadata.AltText = "Same";
        await TestDocs.MakeDirtyAsync(doc);
        var unchanged = new FakeMetadataService { StoredAltText = "Same" };
        await new DocumentPersistenceService(_codecs, metadata: unchanged).SaveAsync(doc, default);
        Assert.Empty(unchanged.Writes);

        doc.Metadata.AltText = "Different";
        await TestDocs.MakeDirtyAsync(doc);
        var refusing = new FakeMetadataService { StoredAltText = null, Refuse = true };
        await new DocumentPersistenceService(_codecs, metadata: refusing).SaveAsync(doc, default);
        Assert.False(doc.IsDirty);
    }

    private static VectorSignature TwoBarSignature() => new(
        Guid.NewGuid(),
        "Test Signer",
        new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
        [],
        [
            BezierContour.FromPolygon([new PointD(0, 0), new PointD(0.5, 0), new PointD(0.5, 1), new PointD(0, 1)]),
            BezierContour.FromPolygon([new PointD(1.5, 0), new PointD(2, 0), new PointD(2, 1), new PointD(1.5, 1)]),
        ],
        new RectD(0, 0, 2, 1),
        0.75,
        SignatureSource.Image);

    private static TextLayer Layer(int page, TextLayerSource source)
    {
        var words = new[]
        {
            new OcrWord("Invoice", QuadD.FromRect(new RectD(72, 700, 60, 12))),
            new OcrWord("2026", QuadD.FromRect(new RectD(136, 700, 30, 12))),
        };
        return new TextLayer(page, CoordinateSpaceKind.PdfPagePoints, [OcrLine.FromWords(words)], source, "en-US", VisionTier.CpuFallback);
    }

    private static byte[] Pixel(ImageFrameBuffer frame, int x, int y) => frame.GetPixel(x, y).ToArray();

    private static byte[] Bgra(ColorRgba color) => [color.B, color.G, color.R, 255];

    private async Task<PreviewDocument> PdfAsync(string name, int pages)
    {
        var path = Path.Combine(_folder, name);
        await File.WriteAllTextAsync(path, $"FAKEPDF:{pages}");
        return TestDocs.Pdf(pages, path);
    }

    private ExportJobSpec Spec(PreviewDocument doc, string name) => new(doc, WellKnownFormatIds.Pdf, Path.Combine(_folder, name));

    private ExportService Service(ITextLayerProvider? textLayers) => new(_codecs, _engine, _editor, textLayers: textLayers);

    /// <summary>A text-layer provider serving fixed layers (a missing page is reported as native and empty).</summary>
    private sealed class FakeTextLayers : ITextLayerProvider
    {
        private readonly Dictionary<int, TextLayer> _layers = [];

        public event EventHandler<TextLayerUpdatedEventArgs>? TextLayerUpdated
        {
            add { }
            remove { }
        }

        public int Requests { get; private set; }

        public TextLayer this[int page]
        {
            set => _layers[page] = value;
        }

        public Task<TextLayer> GetTextLayerAsync(PreviewDocument document, int pageIndex, CancellationToken ct = default)
        {
            Requests++;
            return Task.FromResult(_layers.TryGetValue(pageIndex, out var layer) ? layer : TextLayer.Empty(pageIndex, CoordinateSpaceKind.PdfPagePoints));
        }

        public TextLayer? TryGetCached(PreviewDocument document, int pageIndex) => null;

        public void Invalidate(PreviewDocument document, int? pageIndex = null)
        {
        }
    }

    /// <summary>A metadata service that reports a stored alt text and records alt-text writes.</summary>
    private sealed class FakeMetadataService : IMetadataService
    {
        public string? StoredAltText { get; init; }

        public bool Refuse { get; init; }

        public List<string?> Writes { get; } = [];

        public Task<DocumentMetadata> ReadAsync(string path, CancellationToken ct)
            => Task.FromResult(new DocumentMetadata { AltText = StoredAltText });

        public Task RemoveLocationAsync(string path, CancellationToken ct) => throw new NotSupportedException();

        public Task WriteKeywordsAsync(string path, IReadOnlyList<string> keywords, CancellationToken ct) => throw new NotSupportedException();

        public Task WriteAltTextAsync(string path, string? altText, CancellationToken ct)
        {
            if (Refuse)
            {
                throw new NotSupportedException("Metadata can only be written losslessly into JPEG, TIFF and PNG images.");
            }

            Writes.Add(altText);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A CPU stand-in for the host's Win2D rasterizer: draws the same <see cref="OverlayGeometryBuilder"/> primitives,
    /// filling closed path figures (even-odd at pixel centres) and recording text runs.
    /// </summary>
    private sealed class GeometryBurnInRasterizer : IOverlayRasterizer
    {
        public List<string> Texts { get; } = [];

        public bool HasMarkup(PreviewDocument document, int frameIndex) => true;

        public Task<ImageFrameBuffer> RasterizeAsync(PreviewDocument document, int frameIndex, ImageFrameBuffer frame, CancellationToken ct)
        {
            var drawing = OverlayGeometryBuilder.Default.BuildPage((OverlaySceneGraph)document.Overlay, frameIndex, OverlayRenderContext.ForImage(frame.Width, frame.Height));
            var output = frame.Clone();
            foreach (var primitive in drawing.Primitives)
            {
                switch (primitive)
                {
                    case PathPrimitive { Fill: { } fill } path:
                        Fill(output, path.Path.Flatten(0.05).Where(f => f.Points.Count > 2).Select(f => f.Points).ToArray(), fill);
                        break;
                    case TextPrimitive text:
                        Texts.AddRange(text.Runs.Select(r => r.Text));
                        break;
                }
            }

            return Task.FromResult(output);
        }

        private static void Fill(ImageFrameBuffer frame, IReadOnlyList<IReadOnlyList<PointD>> figures, ColorRgba color)
        {
            for (var y = 0; y < frame.Height; y++)
            {
                for (var x = 0; x < frame.Width; x++)
                {
                    var inside = false;
                    foreach (var figure in figures)
                    {
                        inside ^= Contains(figure, x + 0.5, y + 0.5);
                    }

                    if (inside)
                    {
                        var pixel = frame.GetPixel(x, y);
                        pixel[0] = color.B;
                        pixel[1] = color.G;
                        pixel[2] = color.R;
                        pixel[3] = 255;
                    }
                }
            }
        }

        private static bool Contains(IReadOnlyList<PointD> polygon, double x, double y)
        {
            var inside = false;
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            {
                var a = polygon[i];
                var b = polygon[j];
                if ((a.Y > y) != (b.Y > y) && x < ((b.X - a.X) * (y - a.Y) / (b.Y - a.Y)) + a.X)
                {
                    inside = !inside;
                }
            }

            return inside;
        }
    }
}
