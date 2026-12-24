using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Forms;

namespace PreviewClone.SampleGen;

/// <summary>
/// Milestone 3 end-to-end checks through the same composition the App uses (<c>AddPreviewClone*</c>), printed as
/// <c>CHECK name: PASS|FAIL detail</c> lines. Usage: <c>--verify-m3 &lt;mode&gt; args…</c> with modes <c>ocr</c> (scanned PDF +
/// text photo through Windows.Media.Ocr), <c>removebg</c> (CPU fallback IoU on the product photo), <c>alt</c> (image XMP and
/// tagged-PDF alt text written, saved and re-read), <c>autofill</c> (flat-form detection + AutoFill with a fake profile) and
/// <c>pdf</c> (dumps AcroForm values and annotations of files the App saved).
/// </summary>
internal static class M3Verifier
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: --verify-m3 ocr|removebg|alt|autofill|pdf <files…>");
            return 2;
        }

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddPreviewCloneOverlay()
            .AddPreviewClonePdf()
            .AddPreviewCloneImaging()
            .AddPreviewCloneMetadata()
            .AddPreviewCloneExport()
            .AddPreviewCloneVision()
            .BuildServiceProvider();
        var failures = 0;
        void Check(string name, bool pass, string detail)
        {
            failures += pass ? 0 : 1;
            Console.WriteLine($"CHECK {name}: {(pass ? "PASS" : "FAIL")} {detail}");
        }

        var ct = CancellationToken.None;
        var engine = services.GetRequiredService<IPdfEngine>();
        var codecs = services.GetRequiredService<IImageCodecRegistry>();
        var vision = services.GetRequiredService<IVisionService>();
        switch (args[0])
        {
            case "ocr":
                {
                    var layers = services.GetRequiredService<ITextLayerProvider>();
                    var doc = await engine.OpenAsync(new FileDocumentSource(args[1]), DocumentOpenOptions.Default, ct);
                    try
                    {
                        var sw = Stopwatch.StartNew();
                        var layer = await layers.GetTextLayerAsync(doc, 0, ct);
                        var recall = Recall(layer.Text, M3Samples.LetterLines.Select(l => l.Text));
                        Console.WriteLine($"--- scanned page text ({layer.Source}, {layer.Tier}, {layer.LanguageTag}, {sw.ElapsedMilliseconds} ms) ---\n{layer.Text}\n---");
                        Check("ocr-scanned-pdf", layer.Source == TextLayerSource.Ocr && recall >= 0.9, $"source={layer.Source} tier={layer.Tier} lang={layer.LanguageTag} lines={layer.Lines.Count} word recall={recall:P1}");
                    }
                    finally
                    {
                        await doc.DisposeAsync();
                    }

                    if (args.Length > 2)
                    {
                        await using var stream = File.OpenRead(args[2]);
                        var photo = (await codecs.DecodeAsync(stream, ".png", ct)).Frames[0];
                        var result = await vision.RecognizeTextAsync(photo, OcrOptions.Default, ct);
                        var text = string.Join('\n', result.Lines.Select(l => l.Text));
                        var recall = Recall(text, M3Samples.NoticeLines.Select(l => l.Text));
                        Console.WriteLine($"--- text photo ---\n{text}\n---");
                        Check("ocr-text-photo", recall >= 0.85, $"tier={result.Tier} lang={result.LanguageTag} lines={result.Lines.Count} word recall={recall:P1}");
                    }

                    break;
                }

            case "removebg":
                {
                    await using var stream = File.OpenRead(args[1]);
                    var frame = (await codecs.DecodeAsync(stream, Path.GetExtension(args[1]), ct)).Frames[0];
                    var readiness = await vision.GetReadinessAsync(VisionCapability.ForegroundExtraction, ct);
                    var sw = Stopwatch.StartNew();
                    var mask = await vision.ExtractForegroundAsync(frame, ForegroundOptions.Default, ct);
                    var first = sw.ElapsedMilliseconds;
                    sw.Restart();
                    mask = await vision.ExtractForegroundAsync(frame, ForegroundOptions.Default, ct); // warm (JIT done)
                    sw.Stop();
                    Console.WriteLine($"cold {first} ms, warm {sw.ElapsedMilliseconds} ms");
                    long inter = 0, union = 0;
                    for (var y = 0; y < mask.Height; y++)
                    {
                        for (var x = 0; x < mask.Width; x++)
                        {
                            var truth = M3Samples.ProductMask(x + 0.5, y + 0.5);
                            var got = mask.Alpha[(y * mask.Width) + x] >= 128;
                            inter += truth && got ? 1 : 0;
                            union += truth || got ? 1 : 0;
                        }
                    }

                    var iou = inter / (double)Math.Max(1, union);
                    if (args.Length > 2)
                    {
                        // Diagnostic: green = subject found, red = missed subject, blue = background taken as subject.
                        var diag = new byte[mask.Width * mask.Height * 4];
                        for (var i = 0; i < mask.Width * mask.Height; i++)
                        {
                            var truth = M3Samples.ProductMask((i % mask.Width) + 0.5, (i / mask.Width) + 0.5);
                            var got = mask.Alpha[i] >= 128;
                            (diag[(i * 4) + 2], diag[(i * 4) + 1], diag[i * 4]) = (truth, got) switch
                            {
                                (true, true) => ((byte)0, (byte)160, (byte)0),
                                (true, false) => ((byte)255, (byte)0, (byte)0),
                                (false, true) => ((byte)0, (byte)0, (byte)255),
                                _ => (mask.Alpha[i], mask.Alpha[i], mask.Alpha[i]),
                            };
                            diag[(i * 4) + 3] = 255;
                        }

                        await using var output = File.Create(args[2]);
                        await codecs.EncodeAsync([new ImageFrameBuffer(mask.Width, mask.Height, mask.Width * 4, PixelFormatKind.Bgra8Premultiplied, diag)], output, new ImageEncodeOptions(WellKnownFormatIds.Png), ct);
                    }

                    // Subject recall and the mug handle's opening (enclosed backdrop) must be right; the CPU fallback keeps the soft
                    // contact shadow (documented limitation: a shadow is backdrop-coloured only after brightening), which is what
                    // lowers the IoU.
                    long truthCount = 0, opening = 0, openingKept = 0;
                    for (var y = 0; y < mask.Height; y++)
                    {
                        for (var x = 0; x < mask.Width; x++)
                        {
                            truthCount += M3Samples.ProductMask(x + 0.5, y + 0.5) ? 1 : 0;
                            if (x is >= 965 and <= 1000 && y is >= 570 and <= 650)
                            {
                                opening++;
                                openingKept += mask.Alpha[(y * mask.Width) + x] >= 128 ? 1 : 0;
                            }
                        }
                    }

                    var recall = inter / (double)Math.Max(1, truthCount);
                    Check("removebg-cpu", mask.Tier == VisionTier.CpuFallback && recall >= 0.98 && openingKept == 0,
                        $"readiness={readiness.Tier} ({readiness.Reason}) tier={mask.Tier} subject recall={recall:P1} handle opening transparent={openingKept == 0} ({openingKept}/{opening}) IoU={iou:0.000} (contact shadow kept) warm time={sw.ElapsedMilliseconds} ms");
                    break;
                }

            case "alt":
                {
                    // Image: XMP Iptc4xmpCore:AltTextAccessibility through the Metadata writer, re-read from disk.
                    var metadata = services.GetRequiredService<IMetadataService>();
                    var image = Path.GetFullPath(args[1]);
                    const string Alt = "A teal ceramic mug with a handle on a plain light grey background.";
                    await metadata.WriteAltTextAsync(image, Alt, ct);
                    var read = await metadata.ReadAsync(image, ct);
                    Check("alt-text-image-xmp", read.AltText == Alt, $"re-read \"{read.AltText}\" from {Path.GetFileName(image)}");

                    // Tagged PDF: /Alt on the Figure owning the image, saved through the App's persistence service, re-read.
                    var altService = services.GetRequiredService<IPdfAltTextService>();
                    var objects = services.GetRequiredService<IPdfImageObjectEditor>();
                    var persistence = services.GetRequiredService<IDocumentPersistenceService>();
                    var source = Path.GetFullPath(args[2]);
                    var target = Path.GetFullPath(args[3]);
                    var doc = await engine.OpenAsync(new FileDocumentSource(source), DocumentOpenOptions.Default, ct);
                    try
                    {
                        var handle = engine.GetHandle(doc);
                        var figure = (await objects.GetImageObjectsAsync(handle, 0, ct))[0];
                        var result = await altService.SetFigureAltTextAsync(handle, figure.Ref, "Photo of the teal mug", ct);
                        doc.UndoStack.MarkDirty(); // the App runs this write as an undoable command, which marks the document dirty
                        await persistence.SaveAsAsync(doc, target, ct);
                        Console.WriteLine($"set /Alt: {result}, tagged={await altService.IsTaggedAsync(handle, ct)}, MCID={figure.Mcid}");
                    }
                    finally
                    {
                        await doc.DisposeAsync();
                    }

                    var reopened = await engine.OpenAsync(new FileDocumentSource(target), DocumentOpenOptions.Default, ct);
                    try
                    {
                        var handle = engine.GetHandle(reopened);
                        var figure = (await objects.GetImageObjectsAsync(handle, 0, ct))[0];
                        var alt = await altService.GetFigureAltTextAsync(handle, figure.Ref, ct);
                        Check("alt-text-tagged-pdf", alt == "Photo of the teal mug", $"re-read \"{alt}\" from {Path.GetFileName(target)}");
                    }
                    finally
                    {
                        await reopened.DisposeAsync();
                    }

                    break;
                }

            case "autofill":
                {
                    var layers = services.GetRequiredService<ITextLayerProvider>();
                    var doc = await engine.OpenAsync(new FileDocumentSource(args[1]), DocumentOpenOptions.Default, ct);
                    try
                    {
                        var handle = engine.GetHandle(doc);
                        const double Dpi = FormDetectOptions.RecommendedDpi;
                        var geometry = await handle.GetPageGeometryAsync(0, ct);
                        var raster = await handle.RenderAsync(new PdfRenderRequest(0, Dpi / 72.0, null, PdfRenderFlags.None, PdfRenderPurpose.Export), ct);
                        var layer = await layers.GetTextLayerAsync(doc, 0, ct);
                        var lines = PreviewClone.Core.Vision.OcrGeometry.TransformLines(layer.Lines, PreviewClone.Core.Vision.OcrGeometry.PagePointsToPixels(geometry, raster.Width, raster.Height));
                        var fields = await vision.DetectFormFieldsAsync(raster, new FormDetectOptions(Dpi, Dpi) { TextLines = lines }, ct);
                        foreach (var f in fields)
                        {
                            Console.WriteLine($"  field {f.Kind,-9} label=\"{f.NearbyLabel}\" cells={f.CombCells} bounds={f.Bounds}");
                        }

                        var kinds = fields.GroupBy(f => f.Kind).ToDictionary(g => g.Key, g => g.Count());
                        Check("flat-form-detection", kinds.GetValueOrDefault(DetectedFormFieldKind.Text) >= 4 && kinds.GetValueOrDefault(DetectedFormFieldKind.Checkbox) == 2
                            && kinds.GetValueOrDefault(DetectedFormFieldKind.Comb) == 1 && fields.Any(f => f.Kind == DetectedFormFieldKind.Signature),
                            string.Join(", ", kinds.Select(k => $"{k.Key} {k.Value}")));

                        var profile = new PersonalInfoProfile
                        {
                            GivenName = "Jordan",
                            FamilyName = "Sample",
                            Email = "jordan.sample@example.com",
                            Phone = "+1 555 0100",
                            AddressLine1 = "1 Example Road",
                            City = "Sampletown",
                            PostalCode = "12345",
                        };
                        var autofill = fields.Select((f, i) => new AutoFillField(i.ToString(CultureInfo.InvariantCulture), f.NearbyLabel)).ToList();
                        var suggestions = AutoFillMatcher.SuggestAll(autofill, profile, CultureInfo.GetCultureInfo("en-US"));
                        foreach (var s in suggestions)
                        {
                            Console.WriteLine($"  autofill \"{fields[int.Parse(s.FieldId, CultureInfo.InvariantCulture)].NearbyLabel}\" <- {s.ProfileKey} = {s.Value} ({s.Score:0.00})");
                        }

                        var keys = suggestions.Select(s => s.ProfileKey).ToHashSet();
                        Check("flat-form-autofill", keys.Contains(PersonalInfoKeys.Email) && keys.Contains(PersonalInfoKeys.Phone) && suggestions.Any(s => s.Value.Contains("Jordan", StringComparison.Ordinal)),
                            $"{suggestions.Count} suggestions: {string.Join(", ", suggestions.Select(s => s.ProfileKey))}");
                    }
                    finally
                    {
                        await doc.DisposeAsync();
                    }

                    break;
                }

            case "pdf":
                {
                    var forms = services.GetRequiredService<IFormFieldService>();
                    foreach (var path in args[1..])
                    {
                        var doc = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, ct);
                        try
                        {
                            var handle = engine.GetHandle(doc);
                            Console.WriteLine($"--- {Path.GetFileName(path)} ---");
                            foreach (var f in await forms.GetFieldsAsync(handle, null, ct))
                            {
                                Console.WriteLine($"  field {f.Name,-12} {f.Kind,-11} value=\"{f.Value}\" checked={f.IsChecked}");
                            }

                            for (var p = 0; p < handle.PageCount; p++)
                            {
                                foreach (var a in await handle.GetAnnotationsAsync(p, ct))
                                {
                                    Console.WriteLine($"  annot p{p + 1} {a.Kind,-10} marker={a.PrivateMarker ?? "-"} signatureStamp={a.IsSignatureStamp} signatureId={a.SignatureId?.ToString() ?? "-"} border={a.HasBorder} contours={a.VectorAppearance?.Paths.Count ?? 0} text=\"{a.Contents}\"");
                                }
                            }
                        }
                        finally
                        {
                            await doc.DisposeAsync();
                        }
                    }

                    break;
                }

            default:
                Console.Error.WriteLine($"unknown mode {args[0]}");
                return 2;
        }

        return failures == 0 ? 0 : 1;
    }

    /// <summary>Fraction of the expected words (case-insensitive, punctuation trimmed) found in the recognised text.</summary>
    private static double Recall(string recognised, IEnumerable<string> expectedLines)
    {
        static IEnumerable<string> Words(string s) => s.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim('.', ',', ':', ';', '?', '!', '(', ')').ToUpperInvariant()).Where(w => w.Length > 0);
        var found = Words(recognised).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        var expected = expectedLines.SelectMany(Words).ToList();
        var hits = 0;
        foreach (var w in expected)
        {
            if (found.TryGetValue(w, out var n) && n > 0)
            {
                hits++;
                found[w] = n - 1;
            }
        }

        return hits / (double)Math.Max(1, expected.Count);
    }
}
