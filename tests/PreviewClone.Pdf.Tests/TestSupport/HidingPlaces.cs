using System.Text;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>
/// Builds two-page PDFs that show a name on the first page and repeat it in one other place of the file, in a chosen spelling.
/// Everything is made up.
/// </summary>
internal sealed class HidingPlaces
{
    /// <summary>The name as the first page shows it: accents, a sharp s and letters that fonts draw as a ligature.</summary>
    public const string Name = "J\u00FCrgen Wei\u00DFflu\u00DF";

    /// <summary>What stands in front of the name on the page and stays.</summary>
    public const string Kept = "Akte";

    private readonly PdfByteBuilder _builder = new();
    private readonly int _catalog;
    private readonly int _pages;
    private readonly int _first;
    private readonly int _second;
    private readonly int _font;

    public HidingPlaces()
    {
        _catalog = _builder.Reserve();
        _pages = _builder.Reserve();
        _first = _builder.Reserve();
        _second = _builder.Reserve();
        _font = _builder.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
    }

    /// <summary>Gets or sets the content of the first page.</summary>
    public string FirstContent { get; set; } = $"BT /F1 12 Tf 100 700 Td ({Kept} ) Tj ({Name}) Tj ET";

    /// <summary>Gets or sets the content of the second page.</summary>
    public string SecondContent { get; set; } = "BT /F1 12 Tf 100 700 Td (Nothing to see) Tj ET";

    /// <summary>Gets entries of the catalog.</summary>
    public StringBuilder Catalog { get; } = new();

    /// <summary>Gets entries of the first page.</summary>
    public StringBuilder FirstPage { get; } = new();

    /// <summary>Gets entries of the second page.</summary>
    public StringBuilder SecondPage { get; } = new();

    /// <summary>Gets more fonts and other resources of both pages.</summary>
    public StringBuilder Resources { get; } = new();

    /// <summary>Gets more fonts of both pages.</summary>
    public StringBuilder Fonts { get; } = new();

    /// <summary>Gets the entries of the document information.</summary>
    public StringBuilder Information { get; } = new("/Producer (fixture)");

    public int FirstPageNumber => _first;

    public int SecondPageNumber => _second;

    public int Add(string body) => _builder.Add(body);

    public int AddStream(byte[] data, string entries = "")
        => _builder.Add($"<< {entries} /Length {data.Length} >>\nstream\n{Encoding.Latin1.GetString(data)}\nendstream");

    /// <summary>Attaches a file.</summary>
    public void Attach(string name, byte[] data)
    {
        var file = AddStream(data, "/Type /EmbeddedFile");
        var specification = Add($"<< /Type /Filespec /F ({name}) /UF ({name}) /EF << /F {file} 0 R >> >>");
        Catalog.Append($" /Names << /EmbeddedFiles << /Names [({name}) {specification} 0 R] >> >>");
    }

    public byte[] Build()
    {
        var information = Add($"<< {Information} >>");
        var resources = $"/Resources << /Font << /F1 {_font} 0 R {Fonts} >> {Resources} >>";
        _builder.Set(_first, $"<< /Type /Page /Parent {_pages} 0 R /MediaBox [0 0 612 792] {resources} /Contents {Content(FirstContent)} 0 R {FirstPage} >>");
        _builder.Set(_second, $"<< /Type /Page /Parent {_pages} 0 R /MediaBox [0 0 612 792] {resources} /Contents {Content(SecondContent)} 0 R {SecondPage} >>");
        _builder.Set(_pages, $"<< /Type /Pages /Kids [{_first} 0 R {_second} 0 R] /Count 2 >>");
        _builder.Set(_catalog, $"<< /Type /Catalog /Pages {_pages} 0 R {Catalog} >>");
        return _builder.Build(_catalog, $" /Info {information} 0 R");

        int Content(string text) => AddStream(Encoding.Latin1.GetBytes(text));
    }

    /// <summary>Writes bytes as a hexadecimal PDF string.</summary>
    public static string Hex(byte[] bytes) => $"<{Convert.ToHexString(bytes)}>";

    /// <summary>Encodes text as UTF-16 with a byte order mark.</summary>
    public static byte[] Utf16(string text, bool bigEndian = true)
    {
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: true);
        return [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
    }

    /// <summary>Returns an XMP packet with some properties.</summary>
    public static string Packet(string properties)
        => "<?xpacket begin=\"\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + "<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:pdfx=\"http://ns.adobe.com/pdfx/1.3/\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmlns:xmpGImg=\"http://ns.adobe.com/xap/1.0/g/img/\""
            + (properties.StartsWith('<') ? ">" + properties : " " + properties + ">")
            + "</rdf:Description></rdf:RDF></x:xmpmeta>\n<?xpacket end=\"w\"?>";
}
