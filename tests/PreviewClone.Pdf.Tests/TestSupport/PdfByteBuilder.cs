using System.Security.Cryptography;
using System.Text;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>
/// Writes a classic (non-stream xref) PDF by hand with computed byte offsets, for features PDFium cannot author:
/// outlines, /PageLabels, link annotations, an AcroForm field, document info and standard-handler encryption.
/// </summary>
internal sealed class PdfByteBuilder
{
    private static readonly byte[] s_passwordPadding =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    ];

    private readonly List<string?> _objects = [];

    public int Reserve()
    {
        _objects.Add(null);
        return _objects.Count;
    }

    public int Add(string body)
    {
        _objects.Add(body);
        return _objects.Count;
    }

    public void Set(int id, string body) => _objects[id - 1] = body;

    public static string Stream(string content) => $"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}\nendstream";

    public byte[] Build(int root, string extraTrailer = "")
    {
        using var output = new MemoryStream();
        void Write(string s) => output.Write(Encoding.Latin1.GetBytes(s));
        Write("%PDF-1.7\n%âãÏÓ\n");
        var offsets = new long[_objects.Count];
        for (var i = 0; i < _objects.Count; i++)
        {
            offsets[i] = output.Position;
            Write($"{i + 1} 0 obj\n{_objects[i] ?? throw new InvalidOperationException($"Object {i + 1} was reserved but never set.")}\nendobj\n");
        }

        var xref = output.Position;
        Write($"xref\n0 {_objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            Write($"{offset:D10} 00000 n \n");
        }

        Write($"trailer\n<< /Size {_objects.Count + 1} /Root {root} 0 R{extraTrailer} >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }

    /// <summary>
    /// Four Letter pages ("Navigation page N"): outline Chapter 1 (page 0, child Section 1.1 → page 1) and Chapter 2
    /// (GoTo action → page 2); labels i, ii, 1, 2; page 0 has an internal link to page 3 and a URI link; page 1 has an
    /// AcroForm text field "customer" = "Alice"; /Info has Title, Author and CreationDate.
    /// </summary>
    public static byte[] CreateNavigationPdf()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var font = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var pageIds = new[] { b.Reserve(), b.Reserve(), b.Reserve(), b.Reserve() };
        var outlines = b.Reserve();
        var chapter1 = b.Reserve();
        var section11 = b.Reserve();
        var chapter2 = b.Reserve();
        var field = b.Reserve();
        var internalLink = b.Add($"<< /Type /Annot /Subtype /Link /Rect [72 600 272 630] /Border [0 0 0] /Dest [{pageIds[3]} 0 R /Fit] >>");
        var uriLink = b.Add("<< /Type /Annot /Subtype /Link /Rect [72 500 272 530] /Border [0 0 0] /A << /S /URI /URI (https://example.com/docs) >> >>");
        for (var i = 0; i < pageIds.Length; i++)
        {
            var content = b.Add(Stream($"BT /F1 24 Tf 72 720 Td (Navigation page {i + 1}) Tj ET"));
            var annots = i switch
            {
                0 => $" /Annots [{internalLink} 0 R {uriLink} 0 R]",
                1 => $" /Annots [{field} 0 R]",
                _ => string.Empty,
            };
            b.Set(pageIds[i], $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Resources << /Font << /F1 {font} 0 R >> >>{annots} >>");
        }

        b.Set(pages, $"<< /Type /Pages /Kids [{string.Join(' ', pageIds.Select(p => $"{p} 0 R"))}] /Count {pageIds.Length} >>");
        b.Set(outlines, $"<< /Type /Outlines /First {chapter1} 0 R /Last {chapter2} 0 R /Count 3 >>");
        b.Set(chapter1, $"<< /Title (Chapter 1) /Parent {outlines} 0 R /Next {chapter2} 0 R /First {section11} 0 R /Last {section11} 0 R /Count 1 /Dest [{pageIds[0]} 0 R /XYZ 0 792 0] >>");
        b.Set(section11, $"<< /Title (Section 1.1) /Parent {chapter1} 0 R /Dest [{pageIds[1]} 0 R /Fit] >>");
        b.Set(chapter2, $"<< /Title (Chapter 2) /Parent {outlines} 0 R /Prev {chapter1} 0 R /A << /S /GoTo /D [{pageIds[2]} 0 R /Fit] >> >>");
        b.Set(field, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (customer) /V (Alice) /Rect [72 400 272 430] /F 4 /P {pageIds[1]} 0 R /DA (/Helv 12 Tf 0 g) >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /Outlines {outlines} 0 R /PageMode /UseOutlines /PageLabels << /Nums [0 << /S /r >> 2 << /S /D >>] >> /AcroForm << /Fields [{field} 0 R] /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {font} 0 R >> >> >> >>");
        var info = b.Add("<< /Title (Navigation Test) /Author (Preview Clone) /Subject (Fixtures) /CreationDate (D:20240102030405Z) >>");
        return b.Build(catalog, $" /Info {info} 0 R");
    }

    /// <summary>The colour operator inside the custom stamp appearance of <see cref="CreateForeignAnnotationsPdf"/>.</summary>
    public const string StampAppearanceMarker = "0.123 0.456 0.789 rg";

    /// <summary>
    /// One Letter page with annotations written by "another application": an image-less /Stamp with a custom /AP and a
    /// non-GUID /NM, a /Text note with a /Text reply (/IRT), and a /Square with its own /AP.
    /// </summary>
    public static byte[] CreateForeignAnnotationsPdf()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Reserve();
        var content = b.Add(Stream("BT /F1 24 Tf 72 720 Td (Annotated) Tj ET"));
        var font = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        var stampAp = b.Add($"<< /Type /XObject /Subtype /Form /BBox [0 0 100 50] /Length {Encoding.ASCII.GetByteCount(StampAppearanceMarker + " 0 0 100 50 re f")} >>\nstream\n{StampAppearanceMarker} 0 0 100 50 re f\nendstream");
        var stamp = b.Add($"<< /Type /Annot /Subtype /Stamp /Rect [300 600 400 650] /Name /Approved /NM (acrobat-stamp-1) /F 4 /AP << /N {stampAp} 0 R >> >>");
        var note = b.Add("<< /Type /Annot /Subtype /Text /Rect [72 500 92 520] /Contents (Parent note) /T (Alice) /F 4 >>");
        var reply = b.Add($"<< /Type /Annot /Subtype /Text /Rect [72 500 92 520] /Contents (Reply) /T (Bob) /IRT {note} 0 R /RT /R /F 4 >>");
        var squareAp = b.Reserve();
        b.Set(squareAp, $"<< /Type /XObject /Subtype /Form /BBox [0 0 100 50] /Length {Encoding.ASCII.GetByteCount("1 0 0 RG 2 w 1 1 98 48 re S")} >>\nstream\n1 0 0 RG 2 w 1 1 98 48 re S\nendstream");
        var square = b.Add($"<< /Type /Annot /Subtype /Square /Rect [100 300 200 350] /C [1 0 0] /F 4 /AP << /N {squareAp} 0 R >> >>");
        b.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Resources << /Font << /F1 {font} 0 R >> >> /Annots [{stamp} 0 R {note} 0 R {reply} 0 R {square} 0 R] >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }

    /// <summary>
    /// Twenty Letter pages; page 0 carries one link per other page whose destination is <c>/XYZ null 700 null</c>
    /// (resolving it needs the target page's geometry, which loads more pages than the engine's page cache holds).
    /// </summary>
    public static byte[] CreateManyLinksPdf()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var pageIds = Enumerable.Range(0, 20).Select(_ => b.Reserve()).ToArray();
        var links = new List<int>();
        for (var i = 1; i < pageIds.Length; i++)
        {
            var y = 760 - (i * 36);
            links.Add(b.Add($"<< /Type /Annot /Subtype /Link /Rect [72 {y} 272 {y + 30}] /Border [0 0 0] /Dest [{pageIds[i]} 0 R /XYZ null 700 null] >>"));
        }

        for (var i = 0; i < pageIds.Length; i++)
        {
            var annots = i == 0 ? $" /Annots [{string.Join(' ', links.Select(l => $"{l} 0 R"))}]" : string.Empty;
            b.Set(pageIds[i], $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792]{annots} >>");
        }

        b.Set(pages, $"<< /Type /Pages /Kids [{string.Join(' ', pageIds.Select(p => $"{p} 0 R"))}] /Count {pageIds.Length} >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }

    /// <summary>
    /// A one-page PDF encrypted with the standard security handler (RC4 40-bit, revision 2), so password handling can
    /// be tested without QPDF. The document contains no strings or streams, so only the /Encrypt dictionary is needed.
    /// </summary>
    public static byte[] CreateEncryptedPdf(string userPassword, string ownerPassword)
    {
        const int permissions = -4;
        var id = MD5.HashData("preview-clone-encrypted-fixture"u8);
        var owner = Rc4(MD5.HashData(Pad(ownerPassword))[..5], Pad(userPassword));
        var keyInput = new List<byte>(Pad(userPassword));
        keyInput.AddRange(owner);
        keyInput.AddRange(BitConverter.GetBytes(permissions));
        keyInput.AddRange(id);
        var key = MD5.HashData([.. keyInput])[..5];
        var user = Rc4(key, s_passwordPadding);

        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 300 400] >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        var encrypt = b.Add($"<< /Filter /Standard /V 1 /R 2 /Length 40 /O <{Convert.ToHexString(owner)}> /U <{Convert.ToHexString(user)}> /P {permissions} >>");
        var hexId = Convert.ToHexString(id);
        return b.Build(catalog, $" /Encrypt {encrypt} 0 R /ID [<{hexId}> <{hexId}>]");
    }

    private static byte[] Pad(string password)
    {
        var bytes = Encoding.Latin1.GetBytes(password);
        return [.. bytes.Take(32), .. s_passwordPadding.Take(32 - Math.Min(32, bytes.Length))];
    }

    private static byte[] Rc4(byte[] key, byte[] data)
    {
        var s = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }

        var result = new byte[data.Length];
        for (int n = 0, i = 0, j = 0; n < data.Length; n++)
        {
            i = (i + 1) & 0xFF;
            j = (j + s[i]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
            result[n] = (byte)(data[n] ^ s[(s[i] + s[j]) & 0xFF]);
        }

        return result;
    }
}
