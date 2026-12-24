using System.Text;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>Plain PDFs with one secret planted in every place a redaction has to reach.</summary>
internal static class SecretPdfs
{
    /// <summary>The planted secret (an invented name and number).</summary>
    public const string Secret = "Quillfeather 4711-9923";

    /// <summary>A text next to the secret that must survive.</summary>
    public const string Survivor = "This line stays readable";

    /// <summary>The object number of the page content stream.</summary>
    public const int ContentNumber = 5;

    /// <summary>The object number of the second page's content stream.</summary>
    public const int SecondContentNumber = 7;

    /// <summary>
    /// Two pages. The secret is in the first page's (compressed) content, an outline title (literal and UTF-16), the document
    /// information, the XMP packet, a form field value away from the page text, a note's contents and author, a structure
    /// element's replacement text, a catalog entry that ends up in an object stream, and an object nothing refers to.
    /// </summary>
    /// <param name="signature">Whether to add a (dummy) signature field with a binary <c>/Contents</c>.</param>
    public static byte[] Create(bool signature = false)
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page1 = b.Reserve();
        var font = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var content1 = b.Add(Compressed($"/P << /MCID 0 >> BDC BT /F1 14 Tf 72 700 Td ({Secret}) Tj ET EMC BT /F1 14 Tf 72 600 Td ({Survivor}) Tj ET"));
        var page2 = b.Reserve();
        var content2 = b.Add(Compressed("BT /F1 14 Tf 72 700 Td (Second page) Tj ET"));
        Assert.Equal(ContentNumber, content1);
        Assert.Equal(SecondContentNumber, content2);
        var outlines = b.Reserve();
        var title1 = b.Reserve();
        var title2 = b.Reserve();
        var info = b.Add($"<< /Title (Report about {Secret}) /Author ({Secret}) /Producer (fixture) >>");
        var xmp = $"<?xpacket begin='' id='W5M0MpCehiHzreSzNTczkc9d'?><x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'><rdf:Description xmlns:dc='http://purl.org/dc/elements/1.1/'><dc:title>{Secret}</dc:title></rdf:Description></rdf:RDF></x:xmpmeta><?xpacket end='w'?>";
        var metadata = b.Add($"<< /Type /Metadata /Subtype /XML /Length {xmp.Length} >>\nstream\n{xmp}\nendstream");
        var field = b.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (holder) /V ({Secret}) /DV ({Secret}) /Rect [72 300 300 320] /F 4 /P {page1} 0 R >>");
        var note = b.Add($"<< /Type /Annot /Subtype /Text /Contents (Ask {Secret} again) /T (Reviewer) /Rect [500 500 520 520] /F 4 /P {page1} 0 R /NM (note-1) >>");
        var structRoot = b.Reserve();
        var element = b.Add($"<< /Type /StructElem /S /P /P {structRoot} 0 R /Pg {page1} 0 R /K 0 /ActualText ({Secret}) >>");
        b.Set(structRoot, $"<< /Type /StructTreeRoot /K [{element} 0 R] >>");
        var piece = b.Add($"<< /Private ({Secret}) >>");
        b.Add($"<< /Orphan ({Secret}) >>");
        var fields = $"{field} 0 R";
        if (signature)
        {
            var value = b.Add($"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 10 20 30] /Contents <{new string('3', 2)}{new string('0', 62)}> /Name (Signer) >>");
            fields += $" {b.Add($"<< /FT /Sig /T (sig) /V {value} 0 R >>")} 0 R";
        }

        b.Set(title1, $"<< /Title (About {Secret}) /Parent {outlines} 0 R /Next {title2} 0 R /Dest [{page1} 0 R /Fit] >>");
        b.Set(title2, $"<< /Title <{Convert.ToHexString([0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes($"Grüße {Secret} — Ende")])}> /Parent {outlines} 0 R /Prev {title1} 0 R /Dest [{page2} 0 R /Fit] >>");
        b.Set(outlines, $"<< /Type /Outlines /First {title1} 0 R /Last {title2} 0 R /Count 2 >>");
        b.Set(page1, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {content1} 0 R /Annots [{field} 0 R {note} 0 R] /StructParents 0 >>");
        b.Set(page2, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {content2} 0 R >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page1} 0 R {page2} 0 R] /Count 2 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /Outlines {outlines} 0 R /Metadata {metadata} 0 R /StructTreeRoot {structRoot} 0 R /MarkInfo << /Marked true >> /AcroForm << /Fields [{fields}] /DA (/F1 10 Tf 0 g) /DR << /Font << /F1 {font} 0 R >> >> >> /PieceInfo << /Test {piece} 0 R >> >>");
        return b.Build(catalog, $" /Info {info} 0 R");
    }

    /// <summary>A FlateDecode stream object body.</summary>
    /// <param name="content">The content.</param>
    /// <returns>The object body (Latin-1).</returns>
    public static string Compressed(string content)
    {
        var data = RedactionPdfs.Deflate(Encoding.Latin1.GetBytes(content));
        return $"<< /Filter /FlateDecode /Length {data.Length} >>\nstream\n{Encoding.Latin1.GetString(data)}\nendstream";
    }

    /// <summary>Returns the words of the secret that are readable in the bytes of a file as it is stored.</summary>
    /// <param name="file">The file bytes.</param>
    /// <returns>The readable words.</returns>
    public static IReadOnlyList<string> FindLeaksInRawBytes(byte[] file)
        => Secret.Split(' ').Where(w => Encoding.Latin1.GetString(file).Contains(w, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// Returns where the secret still occurs in a decrypted file, looking at every string of every object (as text) and at
    /// every decodable stream, independently of <c>PdfRawInspector</c>.
    /// </summary>
    /// <param name="plain">The decrypted file.</param>
    /// <param name="text">The text to look for (each of its words is looked for).</param>
    /// <returns>The places, empty when the text is gone.</returns>
    public static IReadOnlyList<string> FindLeaks(byte[] plain, string text = Secret)
    {
        var words = text.Split(' ');
        var leaks = new List<string>();
        var raw = Encoding.Latin1.GetString(plain);
        if (words.Any(w => raw.Contains(w, StringComparison.OrdinalIgnoreCase)))
        {
            leaks.Add("raw bytes");
        }

        var reader = PdfFileReader.Open(plain);
        foreach (var number in reader.ObjectNumbers)
        {
            Visit(reader.GetObject(number), $"object {number}");
        }

        return leaks;

        void Visit(PdfObject? value, string where)
        {
            switch (value)
            {
                case PdfString s when words.Any(w => s.ToText().Contains(w, StringComparison.OrdinalIgnoreCase)):
                    leaks.Add(where + " string");
                    break;
                case PdfArray a:
                    a.Items.ForEach(i => Visit(i, where));
                    break;
                case PdfDictionary d:
                    foreach (var (key, entry) in d.Entries)
                    {
                        Visit(entry, where + "/" + key);
                    }

                    break;
                case PdfStream s:
                    Visit(s.Dictionary, where);
                    if (PdfFilters.Decode(s, reader.Resolve) is { } data
                        && words.Any(w => Encoding.Latin1.GetString(data).Contains(w, StringComparison.OrdinalIgnoreCase)))
                    {
                        leaks.Add(where + " stream");
                    }

                    break;
            }
        }
    }
}
