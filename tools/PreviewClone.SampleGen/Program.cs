using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.SampleGen;

/// <summary>
/// Generates the smoke-test samples (a 3-page PDF with text and an outline, a JPEG, a PNG with alpha and a 3-frame GIF)
/// plus the Milestone 2 samples (see <see cref="M2Samples"/>)
/// and verifies each one by reopening it through the same engines the App uses.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--verify-redaction")
        {
            return await RedactionVerifier.RunAsync(args[1..]);
        }

        if (args.Length > 0 && args[0] == "--verify-m3")
        {
            return await M3Verifier.RunAsync(args[1..]);
        }

        if (args.Length > 0 && args[0] == "--verify-export")
        {
            return await ExportVerifier.RunAsync(args[1..]);
        }

        if (args.Length > 0 && args[0] == "--verify-m4-exports")
        {
            return await M4ExportVerifier.RunAsync(args[1..]);
        }

        if (args.Length > 0 && args[0] == "--finish-frames")
        {
            // Finish step "per-frame image markup": dotnet run --project tools/PreviewClone.SampleGen -- --finish-frames [outputDir]
            await using var frameCodecs = new ServiceCollection().AddPreviewCloneImaging().BuildServiceProvider();
            return await FinishFrameSamples.RunAsync(Path.GetFullPath(args.Length > 1 ? args[1] : Path.Combine("artifacts", "finish", "multiframe-markup")), frameCodecs.GetRequiredService<IImageCodecRegistry>());
        }

        if (args.Length > 0 && args[0] == "--m4")
        {
            // M4-DESIGN §10: dotnet run --project tools/PreviewClone.SampleGen -- --m4 [outputDir] [nativeDir]
            var m4Output = Path.GetFullPath(args.Length > 1 ? args[1] : Path.Combine("artifacts", "samples", "m4"));
            var nativeDirectory = Path.GetFullPath(args.Length > 2 ? args[2] : Path.Combine("native", "Preview3DEngine", "bin", "win-x64"));
            await using var imaging = new ServiceCollection().AddPreviewCloneImaging().BuildServiceProvider();
            return await M4Samples.RunAsync(m4Output, imaging.GetRequiredService<IImageCodecRegistry>(), nativeDirectory);
        }

        var output = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine("artifacts", "samples"));
        Directory.CreateDirectory(output);

        var services = new ServiceCollection()
            .AddPreviewCloneOverlay()
            .AddPreviewClonePdf()
            .AddPreviewCloneImaging()
            .BuildServiceProvider();
        try
        {
            var codecs = services.GetRequiredService<IImageCodecRegistry>();
            var pdfPath = Path.Combine(output, "sample.pdf");
            await File.WriteAllBytesAsync(pdfPath, SamplePdf.Create(pageCount: 3));
            await VerifyPdfAsync(services.GetRequiredService<IPdfEngine>(), pdfPath);

            await WriteImageAsync(codecs, Path.Combine(output, "sample.jpg"), "jpeg", [SampleImages.Gradient(800, 600)]);
            await WriteImageAsync(codecs, Path.Combine(output, "sample.png"), "png", [SampleImages.Disc(640, 480)]);
            await WriteImageAsync(
                codecs,
                Path.Combine(output, "sample.gif"),
                "gif",
                [
                    SampleImages.Solid(320, 240, 0xFF, 0x45, 0x3A),
                    SampleImages.Solid(320, 240, 0x30, 0xD1, 0x58),
                    SampleImages.Solid(320, 240, 0x0A, 0x84, 0xFF),
                ]);
            await WriteM2SamplesAsync(services.GetRequiredService<IPdfEngine>(), codecs, output);
            await WriteM3SamplesAsync(services.GetRequiredService<IPdfEngine>(), codecs, services.GetRequiredService<PreviewClone.Core.Abstractions.Forms.IFormFieldService>(), output);
            Console.WriteLine($"Samples written to {output}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            await services.DisposeAsync();
        }
    }

    /// <summary>
    /// Writes and verifies the Milestone 2 samples: m2-photo.jpg, m2-ultrahdr.jpg (Ultra HDR gain map, 8x peak),
    /// m2-dark-reference.pdf (photo kept / scan inverted in Dark Appearance) and m2-glass-long.pdf.
    /// </summary>
    private static async Task WriteM2SamplesAsync(IPdfEngine engine, IImageCodecRegistry codecs, string output)
    {
        var ct = CancellationToken.None;
        await WriteImageAsync(codecs, Path.Combine(output, "m2-photo.jpg"), WellKnownFormatIds.Jpeg, [M2Samples.Landscape(1800, 1200)]);

        var hdrBase = M2Samples.Landscape(1600, 1000);
        var gainMap = new GainMapImage(M2Samples.GainMapFor(hdrBase), M2Samples.UltraHdrMetadata);
        var hdrPath = Path.Combine(output, "m2-ultrahdr.jpg");
        await using (var stream = File.Create(hdrPath))
        {
            await codecs.EncodeAsync([hdrBase], stream, new ImageEncodeOptions(WellKnownFormatIds.Jpeg, Quality: 0.92, IncludeAlpha: false) { GainMap = gainMap }, ct);
        }

        await using (var read = File.OpenRead(hdrPath))
        {
            var decoded = await codecs.DecodeAsync(read, ".jpg", ct);
            if (decoded.GainMap is null || !decoded.IsHdr || Math.Abs(decoded.PeakHeadroom - 8.0) > 0.01)
            {
                throw new InvalidDataException($"m2-ultrahdr.jpg verification failed: gain map {(decoded.GainMap is null ? "missing" : "present")}, IsHdr={decoded.IsHdr}, peak={decoded.PeakHeadroom}.");
            }

            Console.WriteLine($"m2-ultrahdr.jpg: {decoded.Frames[0].Width}x{decoded.Frames[0].Height}, gain map {decoded.GainMap.Map.Width}x{decoded.GainMap.Map.Height}, peak headroom {decoded.PeakHeadroom:0.##}");
        }

        byte[] photoJpeg;
        using (var ms = new MemoryStream())
        {
            await codecs.EncodeAsync([M2Samples.Landscape(640, 427)], ms, new ImageEncodeOptions(WellKnownFormatIds.Jpeg, Quality: 0.88, IncludeAlpha: false), ct);
            photoJpeg = ms.ToArray();
        }

        const int ScanWidth = 800, ScanHeight = 560;
        var darkPath = Path.Combine(output, "m2-dark-reference.pdf");
        await File.WriteAllBytesAsync(darkPath, M2Samples.DarkReferencePdf(photoJpeg, 640, 427, M2Samples.BilevelScan(ScanWidth, ScanHeight), ScanWidth, ScanHeight), ct);
        var doc = await engine.OpenAsync(new FileDocumentSource(darkPath), DocumentOpenOptions.Default, ct);
        try
        {
            var handle = engine.GetHandle(doc);
            var outline = await handle.GetOutlineAsync();
            var regions = await handle.GetImageRegionsAsync(1, ct);
            var classes = string.Join(", ", regions.Select(r => r.Class));

            // Bucket 3: the light-blue/orange diagram boxes of page 1 and the round disc of page 4 are chromatic fills.
            var page1Fills = (await handle.GetImageRegionsAsync(0, ct)).Count(r => r.Class == ImageContentClass.ChromaticFill);
            var disc = (await handle.GetImageRegionsAsync(3, ct)).Any(r => r.Class == ImageContentClass.ChromaticFill && r.Outline is [{ Count: > 8 }]);
            if (handle.PageCount != 4 || outline.Count == 0
                || !regions.Any(r => r.Class == ImageContentClass.ContinuousTone) || !regions.Any(r => r.Class == ImageContentClass.Bilevel)
                || page1Fills < 10 || !disc)
            {
                throw new InvalidDataException($"m2-dark-reference.pdf verification failed: {handle.PageCount} pages, {outline.Count} outline roots, page 2 images [{classes}], page 1 chromatic fills {page1Fills}, page 4 disc {disc}.");
            }

            Console.WriteLine($"m2-dark-reference.pdf: {handle.PageCount} pages, {outline.Count} outline roots, page 2 images [{classes}], page 1 chromatic fills {page1Fills}, page 4 disc {disc}");
        }
        finally
        {
            await doc.DisposeAsync();
        }

        var glassPath = Path.Combine(output, "m2-glass-long.pdf");
        await File.WriteAllBytesAsync(glassPath, M2Samples.GlassLongPdf(), ct);
        var glass = await engine.OpenAsync(new FileDocumentSource(glassPath), DocumentOpenOptions.Default, ct);
        try
        {
            Console.WriteLine($"m2-glass-long.pdf: {engine.GetHandle(glass).PageCount} pages");
        }
        finally
        {
            await glass.DisposeAsync();
        }
    }

    /// <summary>
    /// Writes and verifies the Milestone 3 samples (fictitious content): an image-only scanned page and a text photo whose text
    /// is real Helvetica rasterised by PDFium, a product photo (JPEG + PNG), a flat form, an AcroForm with every field kind, a
    /// tagged PDF with a Figure and a synthetic signature photo.
    /// </summary>
    private static async Task WriteM3SamplesAsync(IPdfEngine engine, IImageCodecRegistry codecs, PreviewClone.Core.Abstractions.Forms.IFormFieldService forms, string output)
    {
        var ct = CancellationToken.None;
        var temp = Path.Combine(Path.GetTempPath(), "PreviewClone.SampleGen." + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);
        try
        {
            async Task<ImageFrameBuffer> RenderAsync(byte[] pdfBytes, double dpi)
            {
                var path = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".pdf");
                await File.WriteAllBytesAsync(path, pdfBytes, ct);
                var doc = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, ct);
                try
                {
                    return await engine.GetHandle(doc).RenderAsync(new PdfRenderRequest(0, dpi / 72.0, null, PdfRenderFlags.None, PdfRenderPurpose.Export), ct);
                }
                finally
                {
                    await doc.DisposeAsync();
                }
            }

            async Task<byte[]> JpegAsync(ImageFrameBuffer frame, double quality)
            {
                using var ms = new MemoryStream();
                await codecs.EncodeAsync([frame], ms, new ImageEncodeOptions(WellKnownFormatIds.Jpeg, Quality: quality, IncludeAlpha: false), ct);
                return ms.ToArray();
            }

            // Scanned page: the meeting notes typeset as text, rasterised at 200 DPI, "scanned" and embedded as the only content.
            var scan = M3Samples.Scan(await RenderAsync(M3Samples.LetterPdf(), 200));
            var scannedPath = Path.Combine(output, "m3-scanned.pdf");
            await File.WriteAllBytesAsync(scannedPath, M3Samples.ScannedPdf(await JpegAsync(scan, 0.85), scan.Width, scan.Height), ct);
            var scanned = await engine.OpenAsync(new FileDocumentSource(scannedPath), DocumentOpenOptions.Default, ct);
            try
            {
                var handle = engine.GetHandle(scanned);
                var regions = await handle.GetImageRegionsAsync(0, ct);
                var chars = await handle.GetPageTextAsync(0, ct);
                if (handle.PageCount != 1 || regions.Count != 1 || chars.Trim().Length != 0)
                {
                    throw new InvalidDataException($"m3-scanned.pdf verification failed: {handle.PageCount} pages, {regions.Count} images, {chars.Length} native characters.");
                }

                Console.WriteLine($"m3-scanned.pdf: 1 image-only page ({scan.Width}x{scan.Height} scan at 200 DPI), 0 native characters");
            }
            finally
            {
                await scanned.DisposeAsync();
            }

            // Text photo: the notice card rasterised at 288 DPI and photographed in perspective on a desk.
            await WriteImageAsync(codecs, Path.Combine(output, "m3-text-photo.png"), WellKnownFormatIds.Png, [M3Samples.TextPhoto(await RenderAsync(M3Samples.NoticePdf(), 288))]);

            var product = M3Samples.ProductPhoto();
            await File.WriteAllBytesAsync(Path.Combine(output, "m3-product.jpg"), await JpegAsync(product, 0.92), ct);
            Console.WriteLine($"m3-product.jpg: {product.Width}x{product.Height}");
            await WriteImageAsync(codecs, Path.Combine(output, "m3-product.png"), WellKnownFormatIds.Png, [product]);

            var flatPath = Path.Combine(output, "m3-flat-form.pdf");
            await File.WriteAllBytesAsync(flatPath, M3Samples.FlatFormPdf(), ct);
            var acroPath = Path.Combine(output, "m3-acroform.pdf");
            await File.WriteAllBytesAsync(acroPath, M3Samples.AcroFormPdf(), ct);
            foreach (var (path, expected) in new[] { (flatPath, 0), (acroPath, M3Samples.AcroFields.Length + 1) })
            {
                var doc = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, ct);
                try
                {
                    var fields = await forms.GetFieldsAsync(engine.GetHandle(doc), null, ct);
                    var kinds = string.Join(", ", fields.GroupBy(f => f.Kind).Select(g => $"{g.Key} {g.Count()}"));
                    if (fields.Count != expected)
                    {
                        throw new InvalidDataException($"{Path.GetFileName(path)}: expected {expected} widgets, found {fields.Count} [{kinds}].");
                    }

                    Console.WriteLine($"{Path.GetFileName(path)}: {fields.Count} widgets [{kinds}]");
                }
                finally
                {
                    await doc.DisposeAsync();
                }
            }

            var thumb = M3Samples.ProductPhoto();
            var small = await JpegAsync(thumb, 0.9);
            await File.WriteAllBytesAsync(Path.Combine(output, "m3-tagged.pdf"), M3Samples.TaggedPdf(small, thumb.Width, thumb.Height), ct);
            Console.WriteLine("m3-tagged.pdf: H1 + P + Figure (MCID 2) without alt text");

            var signature = new PreviewClone.Vault.Tests.TestSupport.PhotoRenderer().Render(PreviewClone.Vault.Tests.TestSupport.SyntheticSignature.Create());
            await WriteImageAsync(codecs, Path.Combine(output, "m3-signature-photo.png"), WellKnownFormatIds.Png, [signature]);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static async Task VerifyPdfAsync(IPdfEngine engine, string path)
    {
        var doc = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, CancellationToken.None);
        try
        {
            var handle = engine.GetHandle(doc);
            var outline = await handle.GetOutlineAsync();
            if (handle.PageCount != 3 || outline.Count == 0)
            {
                throw new InvalidDataException($"sample.pdf verification failed: {handle.PageCount} pages, {outline.Count} outline roots.");
            }

            Console.WriteLine($"sample.pdf: {handle.PageCount} pages, {outline.Count} outline roots");
        }
        finally
        {
            await doc.DisposeAsync();
        }
    }

    private static async Task WriteImageAsync(IImageCodecRegistry codecs, string path, string formatId, IReadOnlyList<ImageFrameBuffer> frames)
    {
        await using (var stream = File.Create(path))
        {
            await codecs.EncodeAsync(frames, stream, new ImageEncodeOptions(formatId, Quality: 0.9), CancellationToken.None);
        }

        await using var read = File.OpenRead(path);
        var decoded = await codecs.DecodeAsync(read, Path.GetExtension(path), CancellationToken.None);
        if (decoded.Frames.Count != frames.Count)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)}: wrote {frames.Count} frames, read back {decoded.Frames.Count}.");
        }

        Console.WriteLine($"{Path.GetFileName(path)}: {decoded.Frames.Count} frame(s) {decoded.Frames[0].Width}x{decoded.Frames[0].Height}");
    }
}

/// <summary>Synthesises BGRA8 premultiplied frames.</summary>
internal static class SampleImages
{
    public static ImageFrameBuffer Gradient(int width, int height) => Create(width, height, (x, y) =>
    {
        var r = (byte)(255 * x / (width - 1));
        var g = (byte)(255 * y / (height - 1));
        return (r, g, (byte)(255 - r), 255);
    });

    public static ImageFrameBuffer Disc(int width, int height) => Create(width, height, (x, y) =>
    {
        var dx = x - (width / 2.0);
        var dy = y - (height / 2.0);
        var inside = Math.Sqrt((dx * dx) + (dy * dy)) < Math.Min(width, height) * 0.4;
        return inside ? ((byte)0xFF, (byte)0x9F, (byte)0x0A, (byte)255) : ((byte)0, (byte)0, (byte)0, (byte)0);
    });

    public static ImageFrameBuffer Solid(int width, int height, byte r, byte g, byte b) =>
        Create(width, height, (_, _) => (r, g, b, 255), TimeSpan.FromMilliseconds(500));

    private static ImageFrameBuffer Create(int width, int height, Func<int, int, (byte R, byte G, byte B, byte A)> pixel, TimeSpan? delay = null)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (r, g, b, a) = pixel(x, y);
                var i = (y * stride) + (x * 4);
                pixels[i] = (byte)(b * a / 255);
                pixels[i + 1] = (byte)(g * a / 255);
                pixels[i + 2] = (byte)(r * a / 255);
                pixels[i + 3] = a;
            }
        }

        return new ImageFrameBuffer(width, height, stride, PixelFormatKind.Bgra8Premultiplied, pixels, frameDelay: delay);
    }
}

/// <summary>
/// Writes a classic-xref PDF by hand (PDFium cannot author outlines): Letter pages with a title and body text in
/// Helvetica, an outline with one chapter per page (chapter 1 has a nested section) and /Info metadata.
/// </summary>
internal static class SamplePdf
{
    public static byte[] Create(int pageCount)
    {
        var objects = new List<string?>();
        int Reserve()
        {
            objects.Add(null);
            return objects.Count;
        }

        int Add(string body)
        {
            objects.Add(body);
            return objects.Count;
        }

        var catalog = Reserve();
        var pages = Reserve();
        var font = Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var bold = Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");
        var pageIds = Enumerable.Range(0, pageCount).Select(_ => Reserve()).ToArray();
        var outlines = Reserve();
        var chapters = Enumerable.Range(0, pageCount).Select(_ => Reserve()).ToArray();
        var section = Reserve();

        for (var i = 0; i < pageCount; i++)
        {
            var text = new StringBuilder();
            text.Append(CultureInfo.InvariantCulture, $"BT /F2 28 Tf 72 700 Td (Chapter {i + 1}) Tj ET\n");
            var y = 660;
            foreach (var line in BodyLines(i))
            {
                text.Append(CultureInfo.InvariantCulture, $"BT /F1 12 Tf 72 {y} Td ({line}) Tj ET\n");
                y -= 18;
            }

            text.Append(CultureInfo.InvariantCulture, $"0.04 0.52 1 rg 72 {y - 40} 468 24 re f\n");
            text.Append(CultureInfo.InvariantCulture, $"BT /F1 10 Tf 290 40 Td (Page {i + 1} of {pageCount}) Tj ET");
            var content = Add($"<< /Length {Encoding.ASCII.GetByteCount(text.ToString())} >>\nstream\n{text}\nendstream");
            objects[pageIds[i] - 1] = $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Resources << /Font << /F1 {font} 0 R /F2 {bold} 0 R >> >> >>";
        }

        objects[pages - 1] = $"<< /Type /Pages /Kids [{string.Join(' ', pageIds.Select(p => $"{p} 0 R"))}] /Count {pageCount} >>";
        objects[outlines - 1] = $"<< /Type /Outlines /First {chapters[0]} 0 R /Last {chapters[^1]} 0 R /Count {pageCount + 1} >>";
        for (var i = 0; i < pageCount; i++)
        {
            var links = (i > 0 ? $" /Prev {chapters[i - 1]} 0 R" : string.Empty) + (i < pageCount - 1 ? $" /Next {chapters[i + 1]} 0 R" : string.Empty);
            var kids = i == 0 ? $" /First {section} 0 R /Last {section} 0 R /Count 1" : string.Empty;
            objects[chapters[i] - 1] = $"<< /Title (Chapter {i + 1}) /Parent {outlines} 0 R{links}{kids} /Dest [{pageIds[i]} 0 R /XYZ 0 792 0] >>";
        }

        objects[section - 1] = $"<< /Title (Section 1.1 Getting started) /Parent {chapters[0]} 0 R /Dest [{pageIds[0]} 0 R /XYZ 72 600 0] >>";
        objects[catalog - 1] = $"<< /Type /Catalog /Pages {pages} 0 R /Outlines {outlines} 0 R /PageMode /UseOutlines >>";
        var info = Add("<< /Title (Preview Clone sample) /Author (Preview Clone) /Subject (Smoke test) /CreationDate (D:20261203120000Z) >>");

        using var output = new MemoryStream();
        void Write(string s) => output.Write(Encoding.Latin1.GetBytes(s));
        Write("%PDF-1.7\n%âãÏÓ\n");
        var offsets = new long[objects.Count];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i] = output.Position;
            Write($"{i + 1} 0 obj\n{objects[i] ?? throw new InvalidOperationException($"Object {i + 1} was never set.")}\nendobj\n");
        }

        var xref = output.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            Write(string.Create(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n"));
        }

        Write($"trailer\n<< /Size {objects.Count + 1} /Root {catalog} 0 R /Info {info} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }

    private static IEnumerable<string> BodyLines(int page)
    {
        yield return "Preview Clone renders this page through PDFium into the Direct3D 12 canvas.";
        yield return "Use the sidebar to switch between thumbnails and the table of contents.";
        yield return "The Markup toolbar draws shapes, text and notes over the page.";
        yield return string.Create(CultureInfo.InvariantCulture, $"Searchable sample text: alpha bravo charlie {page + 1}.");
        for (var i = 0; i < 20; i++)
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"Line {i + 1}: The quick brown fox jumps over the lazy dog.");
        }
    }
}
