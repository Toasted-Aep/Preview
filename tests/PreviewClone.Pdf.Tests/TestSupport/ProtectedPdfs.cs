using System.Text;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>
/// A plain PDF with one of every part that a saved encrypted file can get wrong, and a reader that lists what each part holds.
/// </summary>
internal static class ProtectedPdfs
{
    /// <summary>A word in every metadata packet; nobody may read it without the password.</summary>
    public const string Marker = "Wolkenbruch";

    public const int FirstContentNumber = 5;
    public const int SecondContentNumber = 7;
    public const int DocumentPacketNumber = 8;
    public const int PagePacketNumber = 9;
    public const int ImagePacketNumber = 11;
    public const int AttachmentNumber = 12;

    /// <summary>The (dummy) token of the document time stamp, as hexadecimal digits.</summary>
    public const string TimeStampToken = "30820A0B0C0D0E0F112233445566778899AABBCCDDEEFF00";

    /// <summary>
    /// Two pages: XMP packets of the document (uncompressed), the first page (compressed) and an image, an attached text
    /// file, and a document time stamp whose <c>/Contents</c> is never encrypted.
    /// </summary>
    public static byte[] Create()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page1 = b.Reserve();
        var font = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        Assert.Equal(FirstContentNumber, b.Add(PdfByteBuilder.Stream("BT /F1 14 Tf 72 700 Td (First page) Tj ET q 40 0 0 40 72 600 cm /Im1 Do Q")));
        var page2 = b.Reserve();
        Assert.Equal(SecondContentNumber, b.Add(SecretPdfs.Compressed("BT /F1 14 Tf 72 700 Td (Second page) Tj ET")));
        Assert.Equal(DocumentPacketNumber, b.Add(PacketStream("the document")));
        var pagePacket = RedactionPdfs.Deflate(Encoding.Latin1.GetBytes(Packet("the first page")));
        Assert.Equal(PagePacketNumber, b.Add($"<< /Type /Metadata /Subtype /XML /Filter /FlateDecode /Length {pagePacket.Length} >>\nstream\n{Encoding.Latin1.GetString(pagePacket)}\nendstream"));
        var image = b.Reserve();
        Assert.Equal(ImagePacketNumber, b.Add(PacketStream("the image")));
        const string attached = "A line of the attached file.";
        Assert.Equal(AttachmentNumber, b.Add($"<< /Type /EmbeddedFile /Subtype /text#2Fplain /Params << /Size {attached.Length} >> /Length {attached.Length} >>\nstream\n{attached}\nendstream"));
        var file = b.Add($"<< /Type /Filespec /F (notes.txt) /UF (notes.txt) /EF << /F {AttachmentNumber} 0 R >> >>");
        var info = b.Add("<< /Title (A title) /Producer (fixture) >>");
        var stamp = b.Add($"<< /Type /DocTimeStamp /Filter /Adobe.PPKLite /SubFilter /ETSI.RFC3161 /ByteRange [0 10 20 30] /Contents <{TimeStampToken}> >>");
        var field = b.Add($"<< /FT /Sig /T (stamp) /V {stamp} 0 R /Type /Annot /Subtype /Widget /Rect [0 0 0 0] /P {page1} 0 R >>");
        b.Set(image, $"<< /Type /XObject /Subtype /Image /Width 2 /Height 2 /BitsPerComponent 8 /ColorSpace /DeviceGray /Metadata {ImagePacketNumber} 0 R /Length 4 >>\nstream\n0Zz~\nendstream");
        b.Set(page1, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {font} 0 R >> /XObject << /Im1 {image} 0 R >> >> /Contents {FirstContentNumber} 0 R /Metadata {PagePacketNumber} 0 R /Annots [{field} 0 R] >>");
        b.Set(page2, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {SecondContentNumber} 0 R >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page1} 0 R {page2} 0 R] /Count 2 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /Metadata {DocumentPacketNumber} 0 R /AcroForm << /Fields [{field} 0 R] /SigFlags 3 >> /Names << /EmbeddedFiles << /Names [(notes.txt) {file} 0 R] >> >> >>");
        return b.Build(catalog, $" /Info {info} 0 R");
    }

    /// <summary>Returns the XMP packet that describes one part.</summary>
    /// <param name="subject">The part.</param>
    public static string Packet(string subject)
        => $"<?xpacket begin=\"\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">{Marker}: {subject}</rdf:li></rdf:Alt></dc:title></rdf:Description></rdf:RDF></x:xmpmeta>\n<?xpacket end=\"w\"?>";

    /// <summary>Lists what each part of a decrypted file holds; parts that are missing are not listed.</summary>
    /// <param name="plain">The decrypted file.</param>
    public static IReadOnlyDictionary<string, string> ReadParts(byte[] plain)
    {
        var reader = PdfFileReader.Open(plain);
        var parts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var catalog = reader.GetCatalog()!;
        Add("document metadata", catalog["Metadata"]);
        foreach (var page in reader.GetPages())
        {
            var text = Encoding.Latin1.GetString(reader.GetPageContent(page) ?? "unreadable"u8.ToArray());
            var name = text.Contains("First", StringComparison.Ordinal) ? "first page" : text.Contains("Second", StringComparison.Ordinal) ? "second page" : "page with garbled content";
            parts[name] = text.Trim();
            Add(name + " metadata", page["Metadata"]);
            if (reader.ResolveDictionary(reader.ResolveDictionary(reader.ResolveDictionary(page["Resources"])?["XObject"])?["Im1"]) is { } image)
            {
                Add("image metadata", image["Metadata"]);
            }
        }

        if (reader.ResolveDictionary(catalog["Names"]) is { } names
            && reader.Resolve(reader.ResolveDictionary(names["EmbeddedFiles"])?["Names"]) is PdfArray files
            && reader.ResolveDictionary(files[1]) is { } file)
        {
            Add("attachment", reader.ResolveDictionary(file["EF"])?["F"]);
        }

        return parts;

        void Add(string name, PdfObject? value)
        {
            if (reader.Resolve(value) is PdfStream stream)
            {
                parts[name] = PdfFilters.Decode(stream, reader.Resolve) is { } data ? Encoding.Latin1.GetString(data) : "unreadable";
            }
        }
    }

    /// <summary>
    /// Returns the token of the document time stamp as it is stored in a file that is not unlocked. QPDF decrypts it, but
    /// ISO 32000-2 (7.6.2) says that the <c>/Contents</c> of a signature dictionary is never encrypted.
    /// </summary>
    /// <param name="file">The file bytes.</param>
    /// <returns>The hexadecimal digits, or <see langword="null"/> when the time stamp is inside an encrypted object stream.</returns>
    public static string? ReadStoredTimeStamp(byte[] file)
    {
        var reader = PdfFileReader.Open(file);
        var stamp = reader.ObjectNumbers.Select(reader.GetObject).OfType<PdfDictionary>().SingleOrDefault(d => d.GetName("Type") == "DocTimeStamp");
        return stamp is null ? null : Convert.ToHexString(((PdfString)stamp["Contents"]!).Bytes);
    }

    private static string PacketStream(string subject)
    {
        var packet = Packet(subject);
        return $"<< /Type /Metadata /Subtype /XML /Length {packet.Length} >>\nstream\n{packet}\nendstream";
    }
}
