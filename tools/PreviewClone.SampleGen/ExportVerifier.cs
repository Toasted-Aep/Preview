using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.SampleGen;

/// <summary>
/// End-to-end check of M2-DESIGN §4 "Export scrubs too" on a real file with the App's engines:
/// <c>--verify-export &lt;pdf&gt; &lt;outputDir&gt; --text &lt;secret&gt; [--kept &lt;text&gt;]...</c>. The secret is found by text search,
/// staged as one overlay redaction (as the Redaction tool does), and the document is exported PDF → PDF and (the secret's
/// page) PDF → PNG through <see cref="IExportService"/>. Verified: the secret is absent from the exported PDF's raw bytes,
/// every decoded stream (<see cref="PdfRawInspector"/>) and its extracted text, the kept texts survive, the PNG pixels under
/// the box are uniformly black while the live rendering there shows ink on paper, and the open document still holds the
/// secret and its staged box (overlay item, undo history and dirty state unchanged). Exit code 0 = verified.
/// </summary>
internal static class ExportVerifier
{
    private const double Dpi = 150;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: --verify-export <pdf> <outputDir> --text <secret> [--kept <text>]...");
            return 2;
        }

        var source = Path.GetFullPath(args[0]);
        var output = Path.GetFullPath(args[1]);
        string? secret = null;
        var kept = new List<string>();
        for (var i = 2; i < args.Length - 1; i += 2)
        {
            switch (args[i])
            {
                case "--text":
                    secret = args[i + 1];
                    break;
                case "--kept":
                    kept.Add(args[i + 1]);
                    break;
                default:
                    throw new ArgumentException($"Unknown option {args[i]}.");
            }
        }

        ArgumentException.ThrowIfNullOrEmpty(secret);
        Directory.CreateDirectory(output);
        var ct = CancellationToken.None;
        await using var services = new ServiceCollection()
            .AddPreviewCloneOverlay()
            .AddPreviewClonePdf()
            .AddPreviewCloneImaging()
            .AddPreviewCloneExport()
            .BuildServiceProvider();
        var engine = services.GetRequiredService<IPdfEngine>();
        var export = services.GetRequiredService<IExportService>();
        var codecs = services.GetRequiredService<IImageCodecRegistry>();
        var ok = true;

        var original = await File.ReadAllBytesAsync(source, ct);
        var inSource = PdfRawInspector.ContainsText(original, secret);
        Console.WriteLine($"SOURCE {Path.GetFileName(source)}: secret in raw/streams={(inSource ? "present (positive control)" : "MISSING")}");
        ok &= inSource;

        var doc = await engine.OpenAsync(new FileDocumentSource(source), DocumentOpenOptions.Default, ct);
        try
        {
            var handle = engine.GetHandle(doc);
            var hit = (await handle.SearchAsync(secret, new PdfSearchOptions(MatchCase: true), ct)).First();
            var box = RectD.BoundingBox(hit.Quads.SelectMany(q => new[] { q.TopLeft, q.BottomRight }));
            box = new RectD(box.X - 2, box.Y - 2, box.Width + 4, box.Height + 4);
            doc.Overlay.LoadFrom([.. doc.Overlay.ToAnnotationRecords(), new AnnotationRecord(Guid.NewGuid(), AnnotationKind.Redact, hit.PageIndex, box, ColorRgba.Black, ColorRgba.Black, 0, null, null, null, null, null, null, false)]);
            var undoDepth = doc.UndoStack.UndoCount;
            var dirty = doc.IsDirty;
            Console.WriteLine($"STAGED 1 redaction on page {hit.PageIndex + 1} at {box} (overlay item, as the Redaction tool stages it)");

            // PDF -> PDF.
            var pdfOut = Path.Combine(output, "export-redacted.pdf");
            var pdfResult = await export.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Pdf, pdfOut), null, ct);
            Console.WriteLine($"EXPORT PDF: {pdfResult.Status}, {pdfResult.BytesWritten} bytes, report {pdfResult.RedactionReport}");
            ok &= pdfResult.Succeeded && pdfResult.RedactionReport is { Verified: true };
            if (pdfResult.Succeeded)
            {
                var written = await File.ReadAllBytesAsync(pdfOut, ct);
                var streams = PdfRawInspector.ScanStreams(written);
                var text = await ExtractTextAsync(engine, pdfOut, ct);
                foreach (var probe in new[] { secret, secret[..4], secret[^9..] })
                {
                    var raw = PdfRawInspector.ContainsText(written, probe);
                    var extracted = text.Contains(probe, StringComparison.Ordinal);
                    Console.WriteLine($"  GONE \"{probe}\": raw/streams ({streams.Count} streams, {streams.Count(s => s.Decoded is null)} undecodable)={(raw ? "FOUND" : "absent")}, extracted text={(extracted ? "FOUND" : "absent")}");
                    ok &= !raw && !extracted;
                }

                foreach (var k in kept)
                {
                    var present = text.Contains(k, StringComparison.Ordinal);
                    Console.WriteLine($"  KEPT \"{k}\": extracted text={(present ? "present" : "MISSING")}");
                    ok &= present;
                }
            }

            // PDF -> PNG (the secret's page).
            var pngOut = Path.Combine(output, "export-redacted-page.png");
            var pngResult = await export.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Png, pngOut, PageIndices: [hit.PageIndex], Dpi: Dpi), null, ct);
            Console.WriteLine($"EXPORT PNG: {pngResult.Status}, {pngResult.BytesWritten} bytes");
            ok &= pngResult.Succeeded && pngResult.RedactionReport is not null;
            if (pngResult.Succeeded)
            {
                await using var stream = File.OpenRead(pngOut);
                var decoded = await codecs.DecodeAsync(stream, WellKnownFormatIds.Png, ct);
                var geometry = ((PdfDocState)doc.Payload).GetEffectiveGeometry(((PdfDocState)doc.Payload).PageOrder[hit.PageIndex]);
                var toPixels = geometry.PageToDisplay * Matrix2D.CreateScale(Dpi / 72, Dpi / 72);
                var (min, max) = LumaRange(decoded.Frames[0], toPixels.TransformBounds(box), inset: 3);
                var live = await handle.RenderAsync(new PdfRenderRequest(hit.PageIndex, Dpi / 72, null, PdfRenderFlags.Annotations | PdfRenderFlags.FormFields, PdfRenderPurpose.Export), ct);
                var (liveMin, liveMax) = LumaRange(live, toPixels.TransformBounds(box), inset: 3);
                Console.WriteLine($"  PIXELS under the box: exported luma {min}..{max} (black box expected), live luma {liveMin}..{liveMax} (ink on paper expected)");
                ok &= max < 16 && liveMin < 100 && liveMax > 200;
            }

            // The open document is untouched.
            var liveText = await handle.GetPageTextAsync(hit.PageIndex, ct);
            var stagedLeft = doc.Overlay.ToAnnotationRecords().Count(r => r.Kind == AnnotationKind.Redact);
            var handleSame = ReferenceEquals(handle, engine.GetHandle(doc));
            Console.WriteLine($"OPEN DOCUMENT: secret still in its text={liveText.Contains(secret, StringComparison.Ordinal)}, staged boxes={stagedLeft}, same handle={handleSame}, undo depth {undoDepth}->{doc.UndoStack.UndoCount}, dirty {dirty}->{doc.IsDirty}");
            ok &= liveText.Contains(secret, StringComparison.Ordinal) && stagedLeft == 1 && handleSame && doc.UndoStack.UndoCount == undoDepth && doc.IsDirty == dirty;
        }
        finally
        {
            await doc.DisposeAsync();
        }

        Console.WriteLine(ok ? "EXPORT SCRUB VERIFIED" : "EXPORT SCRUB VERIFICATION FAILED");
        return ok ? 0 : 1;
    }

    private static async Task<string> ExtractTextAsync(IPdfEngine engine, string path, CancellationToken ct)
    {
        var doc = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, ct);
        try
        {
            var handle = engine.GetHandle(doc);
            var pages = new List<string>();
            for (var p = 0; p < handle.PageCount; p++)
            {
                pages.Add(await handle.GetPageTextAsync(p, ct));
            }

            return string.Join("\n", pages);
        }
        finally
        {
            await doc.DisposeAsync();
        }
    }

    private static (int Min, int Max) LumaRange(ImageFrameBuffer frame, RectD pixelBox, int inset)
    {
        var x0 = Math.Max(0, (int)Math.Ceiling(pixelBox.Left) + inset);
        var x1 = Math.Min(frame.Width, (int)Math.Floor(pixelBox.Right) - inset);
        var y0 = Math.Max(0, (int)Math.Ceiling(pixelBox.Top) + inset);
        var y1 = Math.Min(frame.Height, (int)Math.Floor(pixelBox.Bottom) - inset);
        if (x1 <= x0 || y1 <= y0)
        {
            throw new InvalidOperationException($"The box {pixelBox} maps to no pixels of the {frame.Width}x{frame.Height} frame.");
        }

        int min = 255, max = 0;
        for (var y = y0; y < y1; y++)
        {
            var row = frame.GetRow(y);
            for (var x = x0; x < x1; x++)
            {
                var luma = frame.Format switch
                {
                    PixelFormatKind.Gray8 => row[x],
                    PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight
                        => ((row[(x * 4) + 2] * 299) + (row[(x * 4) + 1] * 587) + (row[x * 4] * 114)) / 1000,
                    _ => throw new NotSupportedException($"Pixel format {frame.Format} is not checked."),
                };
                min = Math.Min(min, luma);
                max = Math.Max(max, luma);
            }
        }

        return (min, max);
    }
}
