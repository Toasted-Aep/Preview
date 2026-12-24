using System.IO.Compression;
using System.Text;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>Hand-written Milestone 3 fixtures: an AcroForm with every field kind, a tagged PDF with figures, an image page.</summary>
internal static class M3Pdfs
{
    /// <summary>Widget rectangles of <see cref="CreateFormPdf"/> (PDF user space, y up): left, bottom, right, top.</summary>
    public static readonly (string Name, double L, double B, double R, double T)[] FormWidgets =
    [
        ("name", 72, 700, 300, 724),
        ("notes", 72, 600, 300, 680),
        ("zip", 72, 560, 172, 584),
        ("agree", 72, 520, 90, 538),
        ("color.red", 72, 480, 90, 498),
        ("color.blue", 120, 480, 138, 498),
        ("country", 72, 440, 250, 464),
        ("lang", 72, 360, 250, 420),
        ("sig", 300, 360, 500, 420),
    ];

    /// <summary>
    /// One page with a text field (<c>name</c>, tooltip "Full name"), a multiline text field (<c>notes</c>), a comb field
    /// (<c>zip</c>, MaxLen 5), a check box (<c>agree</c>, export <c>Yes</c>), a radio group (<c>color</c>: <c>Red</c>,
    /// <c>Blue</c>; the widgets are kids of one field), a combo box (<c>country</c>), a list box (<c>lang</c>) and an
    /// unsigned signature field (<c>sig</c>). All values start empty / off.
    /// </summary>
    public static byte[] CreateFormPdf()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Reserve();
        var helv = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var zadb = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /ZapfDingbats >>");
        var content = b.Add(PdfByteBuilder.Stream("BT /F1 10 Tf 72 740 Td (Fake application form) Tj ET"));
        string Box(string fill) => PdfByteBuilder.Stream(fill).Replace("<< /Length", "<< /Type /XObject /Subtype /Form /BBox [0 0 18 18] /Length", StringComparison.Ordinal);
        var on = b.Add(Box("0 0 0.8 rg 3 3 12 12 re f"));
        var off = b.Add(Box("0 0 0 RG 0.5 0.5 17 17 re S"));
        var p = $"/P {page} 0 R /F 4";
        var name = b.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /TU (Full name) /Rect [72 700 300 724] {p} /DA (/Helv 12 Tf 0 g) >>");
        var notes = b.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /Ff 4096 /T (notes) /Rect [72 600 300 680] {p} /DA (/Helv 10 Tf 0 g) >>");
        var zip = b.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /Ff 16777216 /MaxLen 5 /T (zip) /Rect [72 560 172 584] {p} /DA (/Helv 14 Tf 0 g) >>");
        var agree = b.Add($"<< /Type /Annot /Subtype /Widget /FT /Btn /T (agree) /V /Off /AS /Off /Rect [72 520 90 538] {p} /MK << /CA (4) >> /DA (/ZaDb 0 Tf 0 g) /AP << /N << /Yes {on} 0 R /Off {off} 0 R >> >> >>");
        var color = b.Reserve();
        var red = b.Add($"<< /Type /Annot /Subtype /Widget /Parent {color} 0 R /AS /Off /Rect [72 480 90 498] {p} /MK << /CA (l) >> /DA (/ZaDb 0 Tf 0 g) /AP << /N << /Red {on} 0 R /Off {off} 0 R >> >> >>");
        var blue = b.Add($"<< /Type /Annot /Subtype /Widget /Parent {color} 0 R /AS /Off /Rect [120 480 138 498] {p} /MK << /CA (l) >> /DA (/ZaDb 0 Tf 0 g) /AP << /N << /Blue {on} 0 R /Off {off} 0 R >> >> >>");
        b.Set(color, $"<< /FT /Btn /Ff 49152 /T (color) /V /Off /Kids [{red} 0 R {blue} 0 R] >>");
        var country = b.Add($"<< /Type /Annot /Subtype /Widget /FT /Ch /Ff 131072 /T (country) /Opt [(Germany) (France) (Spain)] /Rect [72 440 250 464] {p} /DA (/Helv 12 Tf 0 g) >>");
        var lang = b.Add($"<< /Type /Annot /Subtype /Widget /FT /Ch /T (lang) /Opt [(English) (German) (Turkish)] /Rect [72 360 250 420] {p} /DA (/Helv 12 Tf 0 g) >>");
        var sig = b.Add($"<< /Type /Annot /Subtype /Widget /FT /Sig /T (sig) /Rect [300 360 500 420] {p} >>");
        int[] widgets = [name, notes, zip, agree, red, blue, country, lang, sig];
        int[] fields = [name, notes, zip, agree, color, country, lang, sig];
        b.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Resources << /Font << /F1 {helv} 0 R >> >> /Annots [{Refs(widgets)}] >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /AcroForm << /Fields [{Refs(fields)}] /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {helv} 0 R /ZaDb {zadb} 0 R >> >> >> >>");
        return b.Build(catalog);
    }

    /// <summary>
    /// A crafted form (fake labels only): a visible text field <c>name</c>, then fields a user cannot see or should not get
    /// personal data in — <c>dob</c> (annotation flag Hidden), <c>phone</c> (NoView), <c>street</c> (zero-size rect),
    /// <c>pin</c> (password text) and <c>email</c> (rectangle outside the 612 x 792 page).
    /// </summary>
    public static byte[] CreateCraftedAutoFillPdf()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Reserve();
        var helv = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var p = $"/P {page} 0 R";
        int[] widgets =
        [
            b.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /TU (Full name) /Rect [72 700 300 724] {p} /F 4 /DA (/Helv 12 Tf 0 g) >>"),
            b.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (dob) /TU (Date of birth) /Rect [72 650 300 674] {p} /F 6 /DA (/Helv 12 Tf 0 g) >>"),
            b.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (phone) /TU (Phone) /Rect [72 600 300 624] {p} /F 36 /DA (/Helv 12 Tf 0 g) >>"),
            b.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (street) /TU (Street) /Rect [72 550 72 550] {p} /F 4 /DA (/Helv 12 Tf 0 g) >>"),
            b.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /Ff 8192 /T (pin) /TU (Postal code) /Rect [72 500 300 524] {p} /F 4 /DA (/Helv 12 Tf 0 g) >>"),
            b.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (email) /TU (Email) /Rect [700 700 900 724] {p} /F 4 /DA (/Helv 12 Tf 0 g) >>"),
        ];
        b.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << >> /Annots [{Refs(widgets)}] >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /AcroForm << /Fields [{Refs(widgets)}] /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {helv} 0 R >> >> >> >>");
        return b.Build(catalog);
    }

    /// <summary>The placement of the image in <see cref="CreateImagePdf"/>: 200 x 100 pt at (100, 500).</summary>
    public static readonly (double X, double Y, double W, double H) ImagePlacement = (100, 500, 200, 100);

    /// <summary>
    /// One page with a 40 x 20 RGB image (left half red, right half blue) drawn at <see cref="ImagePlacement"/> and the
    /// text "Caption text" (with character spacing). With <paramref name="tagged"/> the page is a tagged PDF: the image is
    /// marked content <c>/Figure &lt;&lt;/MCID 0&gt;&gt;</c> owned by a structure element of type <paramref name="ownerType"/>
    /// (without <c>/Alt</c>) under a <c>Document</c> element, and a <c>P</c> element owns MCID 1 (the text). With
    /// <paramref name="greenBackground"/> a green rectangle is painted under the image.
    /// </summary>
    public static byte[] CreateImagePdf(bool tagged, bool greenBackground = false, string ownerType = "Figure")
    {
        const int width = 40, height = 20;
        var raw = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = ((y * width) + x) * 3;
                (raw[o], raw[o + 1], raw[o + 2]) = x < width / 2 ? ((byte)220, (byte)0, (byte)0) : ((byte)0, (byte)0, (byte)220);
            }
        }

        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Reserve();
        var helv = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var image = b.Add(BinaryStream($"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8", raw));
        var (ix, iy, iw, ih) = ImagePlacement;
        var draw = $"q {iw} 0 0 {ih} {ix} {iy} cm /Im1 Do Q";
        var text = "BT /F1 12 Tf 1.5 Tc 72 700 Td (Caption text) Tj ET";
        var background = greenBackground ? $"0 0.8 0 rg {ix - 10} {iy - 10} {iw + 20} {ih + 20} re f " : string.Empty;
        var content = b.Add(PdfByteBuilder.Stream(tagged
            ? $"{background}/Figure << /MCID 0 >> BDC {draw} EMC /P << /MCID 1 >> BDC {text} EMC"
            : $"{background}{draw} {text}"));
        var structParents = tagged ? " /StructParents 0" : string.Empty;
        b.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Resources << /Font << /F1 {helv} 0 R >> /XObject << /Im1 {image} 0 R >> >>{structParents} >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        if (!tagged)
        {
            b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
            return b.Build(catalog);
        }

        var root = b.Reserve();
        var document = b.Reserve();
        var figure = b.Add($"<< /Type /StructElem /S /{ownerType} /P {document} 0 R /Pg {page} 0 R /K 0 >>");
        var paragraph = b.Add($"<< /Type /StructElem /S /P /P {document} 0 R /K << /Type /MCR /Pg {page} 0 R /MCID 1 >> >>");
        b.Set(document, $"<< /Type /StructElem /S /Document /P {root} 0 R /K [{figure} 0 R {paragraph} 0 R] >>");
        var parentTree = b.Add($"<< /Nums [0 [{figure} 0 R {paragraph} 0 R]] >>");
        b.Set(root, $"<< /Type /StructTreeRoot /K {document} 0 R /ParentTree {parentTree} 0 R /ParentTreeNextKey 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /MarkInfo << /Marked true >> /StructTreeRoot {root} 0 R >>");
        return b.Build(catalog);
    }

    /// <summary>One page with an inline image (<c>BI … ID … EI</c>) and no image XObject.</summary>
    public static byte[] CreateInlineImagePdf()
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var content = b.Add(PdfByteBuilder.Stream("q 200 0 0 100 100 500 cm BI /W 2 /H 1 /CS /RGB /BPC 8 ID AAAzzz EI Q"));
        var page = b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }

    private static string Refs(IEnumerable<int> ids) => string.Join(' ', ids.Select(i => $"{i} 0 R"));

    private static string BinaryStream(string dictionary, byte[] data)
    {
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(data);
        }

        // Latin-1 maps every byte to one char, so the builder writes the compressed bytes back unchanged.
        var bytes = compressed.ToArray();
        return $"<< {dictionary} /Filter /FlateDecode /Length {bytes.Length} >>\nstream\n{Encoding.Latin1.GetString(bytes)}\nendstream";
    }
}
