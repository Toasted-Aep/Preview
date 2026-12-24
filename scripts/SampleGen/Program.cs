using System.Text;
using PreviewClone.Core.Abstractions.Documents;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Overlay;
using PreviewClone.Pdf.Engine;

// Smoke-test sample generator: a multi-page PDF with text and an outline, plus JPEG, PNG and a 3-frame GIF.
// Every image is written by the project's ImageCodecRegistry; the PDF is written as plain PDF syntax and then
// re-opened with the project's PdfiumEngine to verify page count and outline.
var output = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine("artifacts", "samples"));
Directory.CreateDirectory(output);

var pdfPath = Path.Combine(output, "sample.pdf");
await File.WriteAllBytesAsync(pdfPath, SamplePdf.Create(pageCount: 5));
using (var worker = new PdfiumWorker())
{
    var engine = new PdfiumEngine(worker, new OverlaySceneGraphFactory());
    var doc = await engine.OpenAsync(new FileDocumentSource(pdfPath), new DocumentOpenOptions());
    var pdf = doc.GetPayload<PdfDocState>();
    Console.WriteLine($"sample.pdf: {pdf.PageCount} pages, {pdf.Outline.Count} top-level outline entries");
    await doc.DisposeAsync();
}

using var codecs = new ImageCodecRegistry();
await WriteImage(codecs, Path.Combine(output, "sample.jpg"), [Gradient(1200, 800, 0)], WellKnownFormatIds.Jpeg);
await WriteImage(codecs, Path.Combine(output, "sample.png"), [Gradient(900, 600, 1, withAlphaHole: true)], WellKnownFormatIds.Png);
await WriteImage(
    codecs,
    Path.Combine(output, "sample.gif"),
    [Gradient(320, 240, 0, TimeSpan.FromMilliseconds(400)), Gradient(320, 240, 1, TimeSpan.FromMilliseconds(400)), Gradient(320, 240, 2, TimeSpan.FromMilliseconds(400))],
    WellKnownFormatIds.Gif);
Console.WriteLine($"Samples written to {output}");
return 0;

static async Task WriteImage(ImageCodecRegistry codecs, string path, IReadOnlyList<ImageFrameBuffer> frames, string formatId)
{
    await using (var stream = File.Create(path))
    {
        await codecs.EncodeAsync(frames, stream, new ImageEncodeOptions(formatId, Quality: 0.9));
    }

    await using var check = File.OpenRead(path);
    var decoded = await codecs.DecodeAsync(check, Path.GetExtension(path), CancellationToken.None);
    Console.WriteLine($"{Path.GetFileName(path)}: {decoded.Format.Id} {decoded.Frames[0].Width}x{decoded.Frames[0].Height}, {decoded.Frames.Count} frame(s), alpha={decoded.HasAlpha}");
}

// A colourful diagonal gradient with a few bands so orientation and frames are easy to tell apart.
static ImageFrameBuffer Gradient(int width, int height, int variant, TimeSpan? delay = null, bool withAlphaHole = false)
{
    var stride = width * 4;
    var pixels = new byte[stride * height];
    for (var y = 0; y < height; y++)
    {
        for (var x = 0; x < width; x++)
        {
            var t = (double)x / width;
            var u = (double)y / height;
            var (r, g, b) = variant switch
            {
                0 => (255 * t, 120 + (100 * u), 255 * (1 - t)),
                1 => (60 + (150 * u), 200 * t, 240 - (120 * u)),
                _ => (250 - (100 * t), 180 * u, 90 + (160 * t)),
            };
            var band = ((x / 80) + (y / 80)) % 2 == 0 ? 1.0 : 0.85;
            var a = 255.0;
            if (withAlphaHole)
            {
                var dx = x - (width / 2.0);
                var dy = y - (height / 2.0);
                a = Math.Sqrt((dx * dx) + (dy * dy)) < height / 5.0 ? 0 : 255;
            }

            var i = (y * stride) + (x * 4);
            var k = a / 255.0;
            pixels[i] = (byte)Math.Clamp(b * band * k, 0, 255);
            pixels[i + 1] = (byte)Math.Clamp(g * band * k, 0, 255);
            pixels[i + 2] = (byte)Math.Clamp(r * band * k, 0, 255);
            pixels[i + 3] = (byte)a;
        }
    }

    return new ImageFrameBuffer(width, height, stride, PixelFormatKind.Bgra8Premultiplied, pixels, 72, 72, delay);
}

/// <summary>Writes a classic-xref PDF with Helvetica text on every page and a two-level outline.</summary>
internal static class SamplePdf
{
    public static byte[] Create(int pageCount)
    {
        var objects = new List<string?>();
        int Reserve() { objects.Add(null); return objects.Count; }
        int Add(string body) { objects.Add(body); return objects.Count; }
        void Set(int id, string body) => objects[id - 1] = body;
        static string Stream(string content) => $"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}\nendstream";

        var catalog = Reserve();
        var pages = Reserve();
        var font = Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var bold = Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");
        var pageIds = Enumerable.Range(0, pageCount).Select(_ => Reserve()).ToArray();
        for (var i = 0; i < pageCount; i++)
        {
            var body = new StringBuilder();
            body.Append($"BT /F2 28 Tf 72 700 Td (Chapter {i + 1}) Tj ET\n");
            body.Append("0.2 0.4 0.8 rg 72 680 468 3 re f 0 g\n");
            var y = 640;
            for (var line = 0; line < 22; line++)
            {
                body.Append($"BT /F1 12 Tf 72 {y} Td (Line {line + 1} of page {i + 1}: The quick brown fox jumps over the lazy dog.) Tj ET\n");
                y -= 22;
            }

            body.Append("0.95 0.6 0.1 rg 400 80 140 60 re f 0 g\n");
            body.Append($"BT /F1 10 Tf 280 40 Td (Page {i + 1} of {pageCount}) Tj ET");
            var content = Add(Stream(body.ToString()));
            Set(pageIds[i], $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Resources << /Font << /F1 {font} 0 R /F2 {bold} 0 R >> >> >>");
        }

        Set(pages, $"<< /Type /Pages /Kids [{string.Join(' ', pageIds.Select(p => $"{p} 0 R"))}] /Count {pageCount} >>");
        var outlines = Reserve();
        var entries = pageIds.Select(_ => Reserve()).ToArray();
        var section = Reserve();
        for (var i = 0; i < pageCount; i++)
        {
            var links = (i > 0 ? $" /Prev {entries[i - 1]} 0 R" : string.Empty) + (i < pageCount - 1 ? $" /Next {entries[i + 1]} 0 R" : string.Empty);
            var children = i == 0 ? $" /First {section} 0 R /Last {section} 0 R /Count 1" : string.Empty;
            Set(entries[i], $"<< /Title (Chapter {i + 1}) /Parent {outlines} 0 R{links}{children} /Dest [{pageIds[i]} 0 R /XYZ 0 792 0] >>");
        }

        Set(section, $"<< /Title (Section 1.1) /Parent {entries[0]} 0 R /Dest [{pageIds[Math.Min(1, pageCount - 1)]} 0 R /Fit] >>");
        Set(outlines, $"<< /Type /Outlines /First {entries[0]} 0 R /Last {entries[^1]} 0 R /Count {pageCount + 1} >>");
        Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /Outlines {outlines} 0 R >>");
        var info = Add("<< /Title (Preview Clone Sample) /Author (Preview Clone) >>");

        using var stream = new MemoryStream();
        void Write(string s) => stream.Write(Encoding.Latin1.GetBytes(s));
        Write("%PDF-1.7\n%âãÏÓ\n");
        var offsets = new long[objects.Count];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i] = stream.Position;
            Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = stream.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            Write($"{offset:D10} 00000 n \n");
        }

        Write($"trailer\n<< /Size {objects.Count + 1} /Root {catalog} 0 R /Info {info} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return stream.ToArray();
    }
}
