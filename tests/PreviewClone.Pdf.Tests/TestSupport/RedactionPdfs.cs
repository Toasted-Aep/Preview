using System.IO.Compression;
using System.Text;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>Hand-written fixture PDFs for Milestone 2 (redaction, sanitizing, image regions); all generated in memory.</summary>
internal static class RedactionPdfs
{
    public const string HelveticaFont = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>";

    /// <summary>
    /// One Letter page with four text lines in two content streams: a header that stays, a line with a secret in the middle
    /// (partial redaction), a line that is entirely secret (alone in the second stream), and a TJ line with kerning plus
    /// character and word spacing (PDFium's content writer drops Tc/Tw, so survivors must be realigned).
    /// </summary>
    public static byte[] TextPage()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var font = b.Add(HelveticaFont);
        var first = b.Add(PdfByteBuilder.Stream(
            "BT /F1 18 Tf 72 720 Td (Public header stays) Tj ET\n" +
            "BT /F1 18 Tf 72 680 Td (Account SECRET1234 balance) Tj ET\n" +
            "BT /F1 16 Tf 1.2 Tc 0.8 Tw 72 600 Td [(Kerned ) -250 (QWERTY) 120 ( end of line)] TJ ET"));
        var second = b.Add(PdfByteBuilder.Stream("BT /F1 18 Tf 72 640 Td (TOPSECRET) Tj ET"));
        var page = b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents [{first} 0 R {second} 0 R] /Resources << /Font << /F1 {font} 0 R >> >> >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }

    /// <summary>A page with a filled rectangle and a stroked line crossing redactions, a small square, a link and a form.</summary>
    public static byte[] GraphicsPage()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var font = b.Add(HelveticaFont);
        var formContent = "BT /F1 14 Tf 0 0 Td (FORMSECRET) Tj ET BT /F1 14 Tf 0 30 Td (FormKeep) Tj ET 0 0.5 0 rg 0 60 40 10 re f";
        var form = b.Add($"<< /Type /XObject /Subtype /Form /BBox [0 0 300 100] /Resources << /Font << /F1 {font} 0 R >> >> /Length {formContent.Length} >>\nstream\n{formContent}\nendstream");
        var content = b.Add(PdfByteBuilder.Stream(
            "0.2 0.6 0.9 rg 50 100 300 100 re f\n" +
            "1 0 0 rg 400 300 20 20 re f\n" +
            "0 0 0 RG 4 w 50 400 m 350 400 l S\n" +
            "q 1 0 0 1 100 500 cm /Fm1 Do Q"));
        var link = b.Add("<< /Type /Annot /Subtype /Link /Rect [395 295 425 325] /Border [0 0 0] /A << /S /URI /URI (https://example.invalid/secret) >> >>");
        var page = b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Annots [{link} 0 R] /Resources << /Font << /F1 {font} 0 R >> /XObject << /Fm1 {form} 0 R >> >> >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }

    /// <summary>
    /// A page with an axis-aligned photo, a bilevel scan inside a form XObject, the photo again rotated by 30°, and a
    /// shading that crosses <see cref="ShadingRedaction"/>.
    /// </summary>
    public static byte[] ImagesPage()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var photo = b.Add(ImageXObject(32, 32, "DeviceRGB", PhotoPixels(32, 32)));
        var scan = b.Add(ImageXObject(32, 32, "DeviceGray", ScanPixels(32, 32)));
        var formContent = "q 120 0 0 160 10 20 cm /ImScan Do Q";
        var form = b.Add($"<< /Type /XObject /Subtype /Form /BBox [0 0 200 200] /Resources << /XObject << /ImScan {scan} 0 R >> >> /Length {formContent.Length} >>\nstream\n{formContent}\nendstream");
        var shading = b.Add("<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 100 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >> >>");
        var content = b.Add(PdfByteBuilder.Stream(
            "q 200 0 0 150 50 500 cm /ImPhoto Do Q\n" +
            "q 1 0 0 1 300 100 cm /FmScan Do Q\n" +
            "q 86.6025 50 -30 51.9615 400 400 cm /ImPhoto Do Q\n" +
            "q 10 10 100 50 re W n /Sh1 sh Q"));
        var page = b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Resources << /XObject << /ImPhoto {photo} 0 R /FmScan {form} 0 R >> /Shading << /Sh1 {shading} 0 R >> >> >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }

    /// <summary>A redaction that crosses the shading of <see cref="ImagesPage"/> only.</summary>
    public static readonly PreviewClone.Core.Geometry.RectD ShadingRedaction = new(20, 20, 30, 30);

    /// <summary>Photo-like RGB pixels: smooth colourful gradients with deterministic noise.</summary>
    public static byte[] PhotoPixels(int width, int height)
    {
        var pixels = new byte[width * height * 3];
        var seed = 12345u;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                seed = (seed * 1103515245) + 12345;
                var noise = (int)((seed >> 16) % 24) - 12;
                var o = ((y * width) + x) * 3;
                pixels[o] = (byte)Math.Clamp((x * 255 / width) + noise, 0, 255);
                pixels[o + 1] = (byte)Math.Clamp((y * 255 / height) + noise, 0, 255);
                pixels[o + 2] = (byte)Math.Clamp(128 + (int)(100 * Math.Sin((x + y) * 0.3)) + noise, 0, 255);
            }
        }

        return pixels;
    }

    /// <summary>Bilevel "scanned text" pixels: black strokes on white paper.</summary>
    public static byte[] ScanPixels(int width, int height)
    {
        var pixels = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var ink = (y % 6 is 1 or 2) && ((x / 3) % 4 != 3);
                pixels[(y * width) + x] = ink ? (byte)0 : (byte)255;
            }
        }

        return pixels;
    }

    /// <summary>An image XObject with ASCIIHex-encoded samples (keeps the hand-written file pure ASCII).</summary>
    public static string ImageXObject(int width, int height, string colorSpace, byte[] samples)
    {
        var hex = Convert.ToHexString(samples) + ">";
        return $"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /{colorSpace} /BitsPerComponent 8 /Filter /ASCIIHexDecode /Length {hex.Length} >>\nstream\n{hex}\nendstream";
    }

    /// <summary>
    /// A file with an unreferenced object (an orphaned content stream) and an incremental update that supersedes the page
    /// content, so the old text survives twice in the raw bytes.
    /// </summary>
    public static byte[] OrphanAndIncrementalUpdate()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var font = b.Add(HelveticaFont);
        var content = b.Add(PdfByteBuilder.Stream("BT /F1 18 Tf 72 700 Td (OLDSECRET text) Tj ET"));
        b.Add(PdfByteBuilder.Stream("BT /F1 18 Tf 72 650 Td (ORPHANSECRET) Tj ET"));
        var page = b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Resources << /Font << /F1 {font} 0 R >> >> >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        var original = b.Build(catalog);

        // Incremental update: a new version of the content stream object.
        var text = Encoding.Latin1.GetString(original);
        var startxref = int.Parse(text[(text.LastIndexOf("startxref", StringComparison.Ordinal) + 9)..].Trim().Split('\n')[0].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        var update = new StringBuilder();
        var offset = original.Length;
        var body = $"{content} 0 obj\n{PdfByteBuilder.Stream("BT /F1 18 Tf 72 700 Td (Replacement text) Tj ET")}\nendobj\n";
        update.Append(body);
        var xref = offset + Encoding.Latin1.GetByteCount(body);
        update.Append($"xref\n{content} 1\n{offset:D10} 00000 n \ntrailer\n<< /Size 7 /Root {catalog} 0 R /Prev {startxref} >>\nstartxref\n{xref}\n%%EOF\n");
        return [.. original, .. Encoding.Latin1.GetBytes(update.ToString())];
    }

    /// <summary>
    /// A PDF 1.5 file whose objects live in a compressed object stream with a compressed cross-reference stream; one
    /// unreferenced object in the object stream holds <c>OBJSTMSECRET</c>.
    /// </summary>
    public static byte[] ObjectStreamFile()
    {
        var output = new MemoryStream();
        void Write(string s) => output.Write(Encoding.Latin1.GetBytes(s));
        Write("%PDF-1.5\n%âãÏÓ\n");
        var contentText = "BT /F1 18 Tf 72 700 Td (Object stream text) Tj ET";
        var contentOffset = output.Position;
        Write($"5 0 obj\n<< /Length {contentText.Length} >>\nstream\n{contentText}\nendstream\nendobj\n");

        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 5 0 R /Resources << /Font << /F1 4 0 R >> >> >>",
            HelveticaFont,
            "<< /Note (OBJSTMSECRET) >>",
        ];
        int[] numbers = [1, 2, 3, 4, 7];
        var header = new StringBuilder();
        var bodies = new StringBuilder();
        for (var i = 0; i < objects.Length; i++)
        {
            header.Append($"{numbers[i]} {bodies.Length} ");
            bodies.Append(objects[i]).Append('\n');
        }

        var objStmData = Deflate(Encoding.Latin1.GetBytes(header.ToString() + bodies));
        var objStmOffset = output.Position;
        Write($"6 0 obj\n<< /Type /ObjStm /N {objects.Length} /First {header.Length} /Filter /FlateDecode /Length {objStmData.Length} >>\nstream\n");
        output.Write(objStmData);
        Write("\nendstream\nendobj\n");

        // Cross-reference stream (object 8): W [1 4 2].
        var xrefOffset = output.Position;
        var rows = new MemoryStream();
        void Row(int type, long f2, int f3)
        {
            rows.WriteByte((byte)type);
            rows.Write([(byte)(f2 >> 24), (byte)(f2 >> 16), (byte)(f2 >> 8), (byte)f2]);
            rows.Write([(byte)(f3 >> 8), (byte)f3]);
        }

        Row(0, 0, 65535);
        Row(2, 6, 0);
        Row(2, 6, 1);
        Row(2, 6, 2);
        Row(2, 6, 3);
        Row(1, contentOffset, 0);
        Row(1, objStmOffset, 0);
        Row(2, 6, 4);
        Row(1, xrefOffset, 0);
        var xrefData = Deflate(rows.ToArray());
        Write($"8 0 obj\n<< /Type /XRef /Size 9 /W [1 4 2] /Root 1 0 R /Filter /FlateDecode /Length {xrefData.Length} >>\nstream\n");
        output.Write(xrefData);
        Write($"\nendstream\nendobj\nstartxref\n{xrefOffset}\n%%EOF\n");
        return output.ToArray();
    }

    /// <summary>zlib-compresses data.</summary>
    public static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(data);
        }

        return output.ToArray();
    }
}
