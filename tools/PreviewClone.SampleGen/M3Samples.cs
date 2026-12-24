using System.Globalization;
using System.IO.Compression;
using System.Text;
using PreviewClone.Core.Documents;

namespace PreviewClone.SampleGen;

/// <summary>
/// Milestone 3 sample generators (fictitious content only: example.com / example.org addresses, reserved 555-01xx phone
/// numbers, invented names). Text that must be recognised by OCR is typeset as real PDF text and rasterised by PDFium (see
/// <see cref="Program"/>), so the scanned page and the text photo contain genuine glyphs, not drawings of them.
/// </summary>
internal static class M3Samples
{
    /// <summary>The lines of the scanned meeting notes (page 1 of the scanned PDF), top to bottom.</summary>
    public static readonly (string Font, double Size, string Text)[] LetterLines =
    [
        ("F2", 22, "Northwind Community Library"),
        ("F1", 12, "42 Example Street, Sampletown"),
        ("F2", 15, "Meeting notes - 14 March 2026"),
        ("F1", 13, "Attendees: Alex Rivera, Sam Taylor, Jordan Lee"),
        ("F1", 13, "The reading group meets every second Thursday at 6:30 pm in room B."),
        ("F1", 13, "Please send agenda items to events@example.com before the meeting."),
        ("F1", 13, "Questions? Call 555-0142 or visit https://library.example.org/events"),
        ("F2", 15, "Next steps"),
        ("F1", 13, "1. Order twelve copies of the autumn book selection."),
        ("F1", 13, "2. Ask volunteers to update the noticeboard."),
        ("F1", 13, "3. Confirm the budget of 250 EUR with the treasurer."),
    ];

    /// <summary>The lines of the notice card in the text photo.</summary>
    public static readonly (string Font, double Size, string Text)[] NoticeLines =
    [
        ("F2", 34, "FARMERS MARKET"),
        ("F1", 20, "Saturday 9:00 - 13:00"),
        ("F1", 20, "Town Square, Sampletown"),
        ("F1", 20, "Fresh bread, honey and apples"),
        ("F1", 18, "info@market.example  555-0199"),
    ];

    /// <summary>The notice card page size in points (5.5 × 4.25 in).</summary>
    public const double NoticeWidth = 396, NoticeHeight = 306;

    /// <summary>Product photo size.</summary>
    public const int ProductWidth = 1600, ProductHeight = 1200;

    /// <summary>A one-page Letter PDF with the meeting notes as native text (rasterised into the scanned sample).</summary>
    public static byte[] LetterPdf()
    {
        var c = new Content();
        var y = 700.0;
        foreach (var (font, size, text) in LetterLines)
        {
            y -= size >= 15 ? size + 14 : size + 9;
            c.Text(font, size, 72, y, text);
        }

        return SinglePage(612, 792, c.ToString());
    }

    /// <summary>The notice card as native text (rasterised into the text photo).</summary>
    public static byte[] NoticePdf()
    {
        var c = new Content();
        c.Raw("0.15 0.35 0.2 rg 18 18 360 270 re f 1 1 1 rg 22 22 352 262 re f");
        var y = NoticeHeight - 30;
        foreach (var (font, size, text) in NoticeLines)
        {
            y -= size + 18;
            c.Text(font, size, 36, y, text, font == "F2" ? "0.1 0.3 0.15" : "0 0 0");
        }

        return SinglePage(NoticeWidth, NoticeHeight, c.ToString());
    }

    /// <summary>
    /// Turns a white-page rendering into a "scan": grayscale, paper tint, a 0.6° rotation, a soft vignette, sensor noise and a
    /// few dust specks. Returns an opaque BGRA8 frame of the same size.
    /// </summary>
    public static ImageFrameBuffer Scan(ImageFrameBuffer page)
    {
        var src = Gray.From(page);
        var w = page.Width;
        var h = page.Height;
        var angle = 0.6 * Math.PI / 180;
        var (cos, sin) = (Math.Cos(angle), Math.Sin(angle));
        var rng = new Random(314);
        var specks = Enumerable.Range(0, 14).Select(_ => (X: rng.NextDouble() * w, Y: rng.NextDouble() * h, R: 1 + (rng.NextDouble() * 2.5))).ToArray();
        return Opaque(w, h, (x, y) =>
        {
            var dx = x - (w / 2.0);
            var dy = y - (h / 2.0);
            var sx = (cos * dx) + (sin * dy) + (w / 2.0);
            var sy = (-sin * dx) + (cos * dy) + (h / 2.0) + 6;
            var ink = 1 - src.Sample(sx, sy, 1);
            var nx = dx / (w / 2.0);
            var ny = dy / (h / 2.0);
            var paper = 0.955 - (0.05 * ((nx * nx) + (ny * ny)) / 2);
            var v = (paper * (1 - (ink * 0.93))) + (Noise.Gaussian(x, y, 7) * 0.018);
            foreach (var s in specks)
            {
                if (((x - s.X) * (x - s.X)) + ((y - s.Y) * (y - s.Y)) < s.R * s.R)
                {
                    v = 0.25;
                }
            }

            return (v, v, v * 0.985);
        });
    }

    /// <summary>
    /// Places the rendered notice card on a wooden desk seen at an angle (perspective), with a soft drop shadow, uneven
    /// lighting and noise. 1600 × 1200, opaque.
    /// </summary>
    public static ImageFrameBuffer TextPhoto(ImageFrameBuffer card)
    {
        const int W = 1600, H = 1200;
        var src = Rgb.From(card);
        PointD[] quad = [new(250, 190), new(1380, 265), new(1320, 1040), new(205, 945)];
        var toCard = Homography.FromQuad(quad, src.W, src.H);
        var toShadow = Homography.FromQuad([.. quad.Select(p => new PointD(p.X + 22, p.Y + 30))], src.W, src.H);
        return Opaque(W, H, (x, y) =>
        {
            var light = 1.06 - (0.32 * ((x / (double)W * 0.6) + (y / (double)H * 0.4)));
            var (u, v) = toCard.Map(x, y);
            if (u >= 0 && v >= 0 && u <= src.W - 1 && v <= src.H - 1)
            {
                var (r, g, b) = src.Sample(u, v);
                var n = Noise.Gaussian(x, y, 11) * 0.02;
                return ((r * light) + n, (g * light) + n, (b * light * 0.98) + n);
            }

            var wood = Wood(x, y);
            var (su, sv) = toShadow.Map(x, y);
            var outside = Math.Max(Math.Max(-su, su - src.W), Math.Max(-sv, sv - src.H)) / src.W;
            var shadow = outside <= 0 ? 0.42 : 0.42 * Math.Max(0, 1 - (outside / 0.035));
            var k = light * (1 - shadow);
            var m = Noise.Gaussian(x, y, 13) * 0.02;
            return ((wood.R * k) + m, (wood.G * k) + m, (wood.B * k) + m);
        });
    }

    /// <summary>
    /// A product-style photo: a teal ceramic mug with a handle on a plain light seamless backdrop with a soft contact shadow
    /// (opaque, 1600 × 1200). <see cref="ProductMask"/> is the analytic subject mask.
    /// </summary>
    public static ImageFrameBuffer ProductPhoto()
    {
        return Opaque(ProductWidth, ProductHeight, (x, y) =>
        {
            double r = 0, g = 0, b = 0;
            for (var sy = 0; sy < 2; sy++)
            {
                for (var sx = 0; sx < 2; sx++)
                {
                    var (pr, pg, pb) = ProductPixel(x + 0.25 + (sx * 0.5), y + 0.25 + (sy * 0.5));
                    r += pr;
                    g += pg;
                    b += pb;
                }
            }

            var n = Noise.Gaussian(x, y, 17) * 0.008;
            return ((r / 4) + n, (g / 4) + n, (b / 4) + n);
        });
    }

    /// <summary>Returns whether a pixel centre of the product photo belongs to the subject (mug body, rim or handle).</summary>
    /// <param name="x">The x pixel centre.</param>
    /// <param name="y">The y pixel centre.</param>
    /// <returns><see langword="true"/> for the subject.</returns>
    public static bool ProductMask(double x, double y) => MugPart(x, y) != 0;

    /// <summary>The flat (non-AcroForm) form: Name / Email / Phone underlines, an Address box, a 5-cell Postal code comb, two
    /// check boxes, a Signature line and a Date line.</summary>
    public static byte[] FlatFormPdf()
    {
        var c = new Content();
        c.Text("F2", 22, 72, 720, "Volunteer Sign-up Form");
        c.Text("F1", 10, 72, 698, "Please print clearly. All information is fictitious sample content.");
        c.Raw("0 0 0 RG 0.9 w");
        foreach (var (label, y) in new[] { ("Name", 650), ("Email", 610), ("Phone", 570) })
        {
            c.Text("F1", 12, 72, y + 3, label);
            c.Raw($"150 {y} m 500 {y} l S");
        }

        c.Text("F1", 12, 72, 510, "Address");
        c.Raw("150 503 350 26 re S");
        c.Text("F1", 12, 72, 462, "Postal code");
        c.Raw("150 455 125 24 re S");
        for (var i = 1; i < 5; i++)
        {
            c.Raw($"{150 + (25 * i)} 455 m {150 + (25 * i)} 479 l S");
        }

        c.Raw("72 408 12 12 re S");
        c.Text("F1", 12, 92, 410, "I can help on weekends");
        c.Raw("72 383 12 12 re S");
        c.Text("F1", 12, 92, 385, "Send me updates by e-mail");
        c.Text("F1", 12, 72, 303, "Signature");
        c.Raw("150 300 m 400 300 l S");
        c.Text("F1", 12, 420, 303, "Date");
        c.Raw("455 300 m 540 300 l S");
        return SinglePage(612, 792, c.ToString());
    }

    /// <summary>The names of the AcroForm fields of <see cref="AcroFormPdf"/> and their kinds.</summary>
    public static readonly (string Name, string Kind)[] AcroFields =
    [
        ("FullName", "Text"), ("Email", "Text"), ("Phone", "Text"), ("MemberId", "Text (comb)"), ("Pin", "Text (password)"),
        ("Country", "ComboBox"), ("City", "ComboBox (editable)"), ("Interests", "ListBox (multi-select)"), ("Subscribe", "CheckBox"),
        ("Contact", "RadioButton"), ("Comments", "Text (multiline)"), ("Reset", "PushButton"), ("Signature", "Signature"),
    ];

    /// <summary>A native AcroForm with every field kind (text, comb, password, multiline, combo, editable combo, multi-select
    /// list, check box, radio group, push button, signature), check box / radio / button appearance streams included.</summary>
    public static byte[] AcroFormPdf()
    {
        var pdf = new PdfWriter();
        var catalog = pdf.Reserve();
        var pages = pdf.Reserve();
        var page = pdf.Reserve();
        var helv = pdf.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var zadb = pdf.Add("<< /Type /Font /Subtype /Type1 /BaseFont /ZapfDingbats >>");
        var fields = new List<int>();
        var annots = new List<int>();
        var labels = new List<(string Text, double Y)>();
        const string Border = "/MK << /BC [0.55 0.55 0.6] >>";

        int Widget(string body)
        {
            var id = pdf.Add($"<< /Type /Annot /Subtype /Widget /F 4 /P {page} 0 R {body} >>");
            annots.Add(id);
            return id;
        }

        void Field(string body, string label, double labelY)
        {
            fields.Add(Widget(body));
            labels.Add((label, labelY));
        }

        string OnOff(double w, double h, string on, string mark)
        {
            var bbox = $"/Type /XObject /Subtype /Form /BBox [0 0 {N(w)} {N(h)}]";
            var onId = pdf.AddStream(bbox, Encoding.Latin1.GetBytes(mark));
            var offId = pdf.AddStream(bbox, []);
            return $"/AP << /N << /{on} {onId} 0 R /Off {offId} 0 R >> >>";
        }

        string Text(string name, string tip, double l, double b, double r, double t, int flags = 0, string extra = "", int size = 11)
            => $"/FT /Tx /T ({name}) /TU ({tip}) /Rect [{N(l)} {N(b)} {N(r)} {N(t)}] /Ff {flags} /DA (/Helv {size} Tf 0 g) {Border} {extra}";

        Field(Text("FullName", "Full name", 170, 652, 470, 674), "Full name", 660);
        Field(Text("Email", "E-mail address", 170, 620, 470, 642), "E-mail", 628);
        Field(Text("Phone", "Phone number", 170, 588, 330, 610), "Phone", 596);
        Field(Text("MemberId", "Member ID", 170, 552, 350, 576, 1 << 24, "/MaxLen 6", 13), "Member ID", 561);
        Field(Text("Pin", "PIN", 170, 520, 270, 542, 1 << 13), "PIN", 528);
        Field($"/FT /Ch /T (Country) /TU (Country) /Rect [170 486 330 508] /Ff {1 << 17} /Opt [(Exampleland) (Sampleland) (Testonia)] /DA (/Helv 11 Tf 0 g) {Border}", "Country", 494);
        Field($"/FT /Ch /T (City) /TU (City) /Rect [370 486 530 508] /Ff {(1 << 17) | (1 << 18)} /Opt [(Sampletown) (Testville)] /DA (/Helv 11 Tf 0 g) {Border}", string.Empty, 494);
        Field($"/FT /Ch /T (Interests) /TU (Interests) /Rect [170 410 330 470] /Ff {1 << 21} /Opt [(Gardening) (Reading) (Cycling) (Music)] /DA (/Helv 11 Tf 0 g) {Border}", "Interests", 456);
        Field($"/FT /Btn /T (Subscribe) /TU (Send me the newsletter) /Rect [170 380 184 394] /V /Off /AS /Off /MK << /BC [0.3 0.3 0.3] /CA (4) >> /DA (/ZaDb 0 Tf 0 g) {OnOff(14, 14, "Yes", CheckMark(14, 14))}", "Newsletter", 383);

        var radio = pdf.Reserve();
        var kids = new List<int>();
        foreach (var (option, x) in new[] { ("Email", 170.0), ("Phone", 250.0) })
        {
            kids.Add(Widget($"/Parent {radio} 0 R /Rect [{N(x)} 350 {N(x + 14)} 364] /AS /Off /MK << /BC [0.3 0.3 0.3] /CA (l) >> {OnOff(14, 14, option, Dot(14, 14))}"));
        }

        pdf.Set(radio, $"<< /FT /Btn /T (Contact) /TU (Preferred contact) /Ff {(1 << 15) | (1 << 14)} /V /Off /Kids [{string.Join(' ', kids.Select(k => $"{k} 0 R"))}] >>");
        fields.Add(radio);
        labels.Add(("Contact by", 353));
        Field(Text("Comments", "Comments", 170, 250, 520, 330, 1 << 12, string.Empty, 10), "Comments", 318);

        var buttonAp = pdf.AddStream("/Type /XObject /Subtype /Form /BBox [0 0 90 22] /Resources << /Font << /Helv " + helv + " 0 R >> >>",
            Encoding.Latin1.GetBytes("0.9 0.9 0.92 rg 0 0 90 22 re f 0.55 0.55 0.6 RG 0.8 w 0.4 0.4 89.2 21.2 re S BT /Helv 11 Tf 0 g 30 7 Td (Reset) Tj ET"));
        fields.Add(Widget($"/FT /Btn /T (Reset) /TU (Reset the form) /Rect [170 210 260 232] /Ff {1 << 16} /MK << /BG [0.9 0.9 0.92] /CA (Reset) >> /AP << /N {buttonAp} 0 R >> /A << /S /ResetForm >>"));
        fields.Add(Widget("/FT /Sig /T (Signature) /TU (Signature) /Rect [170 130 420 180] /MK << /BC [0.55 0.55 0.6] >>"));
        labels.Add(("Signature", 150));

        var c = new Content();
        c.Text("F2", 22, 72, 720, "Membership Application");
        c.Text("F1", 10, 72, 698, "A native AcroForm with every field kind (fictitious sample).");
        foreach (var (label, y) in labels.Where(l => l.Text.Length > 0))
        {
            c.Text("F1", 11, 72, y, label);
        }

        c.Text("F1", 11, 340, 494, "City");
        c.Text("F1", 11, 188, 383, "Send me the newsletter");
        c.Text("F1", 11, 188, 353, "E-mail");
        c.Text("F1", 11, 268, 353, "Phone");
        c.Text("F1", 9, 430, 150, "(visual signature place)");
        var content = pdf.AddStream(string.Empty, Encoding.Latin1.GetBytes(c.ToString()));
        pdf.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /Font {Fonts} >> /Contents {content} 0 R /Annots [{string.Join(' ', annots.Select(a => $"{a} 0 R"))}] >>");
        pdf.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /AcroForm << /Fields [{string.Join(' ', fields.Select(f => $"{f} 0 R"))}] /DA (/Helv 11 Tf 0 g) /DR << /Font << /Helv {helv} 0 R /ZaDb {zadb} 0 R >> >> >> >>");
        return pdf.Finish(catalog, "Membership Application (fictitious)");
    }

    /// <summary>A tagged PDF (Document → H1 + P + Figure) whose Figure owns a photo through MCID 2; no alt text yet.</summary>
    /// <param name="jpeg">The photo (baseline JPEG, RGB).</param>
    /// <param name="width">Photo width.</param>
    /// <param name="height">Photo height.</param>
    public static byte[] TaggedPdf(byte[] jpeg, int width, int height)
    {
        var pdf = new PdfWriter();
        var catalog = pdf.Reserve();
        var pages = pdf.Reserve();
        var page = pdf.Reserve();
        var image = pdf.AddStream($"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode", jpeg);
        var content = "/H1 << /MCID 0 >> BDC BT /F2 22 Tf 72 700 Td (Product sheet) Tj ET EMC\n"
            + "/P << /MCID 1 >> BDC BT /F1 12 Tf 72 670 Td (Our teal mug, photographed on a plain backdrop.) Tj ET EMC\n"
            + "/Figure << /MCID 2 >> BDC q 360 0 0 270 72 360 cm /Im1 Do Q EMC\n";
        var contentId = pdf.AddStream(string.Empty, Encoding.Latin1.GetBytes(content));
        var root = pdf.Reserve();
        var doc = pdf.Reserve();
        var h1 = pdf.Add($"<< /Type /StructElem /S /H1 /P {doc} 0 R /Pg {page} 0 R /K 0 >>");
        var p = pdf.Add($"<< /Type /StructElem /S /P /P {doc} 0 R /Pg {page} 0 R /K 1 >>");
        var figure = pdf.Add($"<< /Type /StructElem /S /Figure /P {doc} 0 R /Pg {page} 0 R /K 2 >>");
        pdf.Set(doc, $"<< /Type /StructElem /S /Document /P {root} 0 R /K [{h1} 0 R {p} 0 R {figure} 0 R] >>");
        pdf.Set(root, $"<< /Type /StructTreeRoot /K {doc} 0 R /ParentTree << /Nums [0 [{h1} 0 R {p} 0 R {figure} 0 R]] >> /ParentTreeNextKey 1 >>");
        pdf.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /StructParents 0 /Resources << /Font {Fonts} /XObject << /Im1 {image} 0 R >> >> /Contents {contentId} 0 R >>");
        pdf.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /StructTreeRoot {root} 0 R /MarkInfo << /Marked true >> /Lang (en-GB) >>");
        return pdf.Finish(catalog, "Product sheet (tagged)");
    }

    /// <summary>One page whose only content is a full-page image (an image-only "scanned" page).</summary>
    /// <param name="jpeg">The scan (baseline JPEG, RGB).</param>
    /// <param name="width">Scan width in pixels.</param>
    /// <param name="height">Scan height in pixels.</param>
    public static byte[] ScannedPdf(byte[] jpeg, int width, int height)
    {
        var pdf = new PdfWriter();
        var catalog = pdf.Reserve();
        var pages = pdf.Reserve();
        var page = pdf.Reserve();
        var image = pdf.AddStream($"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode", jpeg);
        var content = pdf.AddStream(string.Empty, "q 612 0 0 792 0 0 cm /Scan Do Q"u8.ToArray());
        pdf.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /XObject << /Scan {image} 0 R >> >> /Contents {content} 0 R >>");
        pdf.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return pdf.Finish(catalog, "Scanned meeting notes (fictitious)");
    }

    // ------------------------------------------------------------------ helpers

    private const string Fonts = "<< /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >> /F2 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >> >>";

    private static byte[] SinglePage(double width, double height, string content)
    {
        var pdf = new PdfWriter();
        var catalog = pdf.Reserve();
        var pages = pdf.Reserve();
        var page = pdf.Reserve();
        var stream = pdf.AddStream(string.Empty, Encoding.Latin1.GetBytes(content));
        pdf.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 {N(width)} {N(height)}] /Resources << /Font {Fonts} >> /Contents {stream} 0 R >>");
        pdf.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return pdf.Finish(catalog, "Preview Clone M3 sample");
    }

    private static string CheckMark(double w, double h)
        => $"0 0 0 RG 1.6 w 1 J 1 j {N(w * 0.2)} {N(h * 0.5)} m {N(w * 0.42)} {N(h * 0.25)} l {N(w * 0.82)} {N(h * 0.8)} l S";

    private static string Dot(double w, double h)
    {
        var r = Math.Min(w, h) * 0.28;
        var (cx, cy, k) = (w / 2, h / 2, 0.5523 * r);
        return $"0 g {N(cx + r)} {N(cy)} m {N(cx + r)} {N(cy + k)} {N(cx + k)} {N(cy + r)} {N(cx)} {N(cy + r)} c "
            + $"{N(cx - k)} {N(cy + r)} {N(cx - r)} {N(cy + k)} {N(cx - r)} {N(cy)} c {N(cx - r)} {N(cy - k)} {N(cx - k)} {N(cy - r)} {N(cx)} {N(cy - r)} c "
            + $"{N(cx + k)} {N(cy - r)} {N(cx + r)} {N(cy - k)} {N(cx + r)} {N(cy)} c f";
    }

    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>0 = background, 1 = body, 2 = opening (inside of the rim), 3 = handle.</summary>
    private static int MugPart(double x, double y)
    {
        const double Cx = 760, Top = 360, Bottom = 900, Rx = 190, Ry = 42;
        var nx = (x - Cx) / Rx;
        if (Math.Abs(nx) <= 1)
        {
            var e = Ry * Math.Sqrt(Math.Max(0, 1 - (nx * nx)));
            var inner = (x - Cx) / (Rx - 14);
            if (Math.Abs(inner) < 1 && Math.Abs(y - Top) < (Ry - 9) * Math.Sqrt(1 - (inner * inner)))
            {
                return 2;
            }

            if (y >= Top - e && y <= Bottom + e)
            {
                return 1;
            }
        }

        // Handle: an elliptical ring on the right side of the body.
        const double Hx = 955, Hy = 610, Ho = 135, Hi = 78, Hw = 0.75;
        var dx = (x - Hx) / Hw;
        var dy = y - Hy;
        var d = Math.Sqrt((dx * dx) + (dy * dy));
        return x > Cx + Rx - 25 && d <= Ho && d >= Hi ? 3 : 0;
    }

    private static (double R, double G, double B) ProductPixel(double x, double y)
    {
        var part = MugPart(x, y);
        (double R, double G, double B) teal = (0.11, 0.52, 0.56);
        switch (part)
        {
            case 1:
                {
                    var nx = Math.Clamp((x - 760) / 190, -1, 1);
                    var lambert = 0.35 + (0.65 * Math.Max(0, (Math.Sqrt(1 - (nx * nx)) * 0.8) - (nx * 0.45)));
                    var spec = Math.Exp(-Math.Pow((nx + 0.42) / 0.07, 2)) * 0.55;
                    return ((teal.R * lambert) + spec, (teal.G * lambert) + spec, (teal.B * lambert) + spec);
                }

            case 2:
                {
                    var depth = 0.35 + (0.25 * ((x - 570) / 380));
                    return (teal.R * depth * 0.7, teal.G * depth * 0.7, teal.B * depth * 0.7);
                }

            case 3:
                {
                    var shade = 0.45 + (0.35 * Math.Clamp((610 - y) / 135, -1, 1));
                    return (teal.R * (0.6 + shade), teal.G * (0.6 + shade), teal.B * (0.6 + shade));
                }
        }

        // Seamless backdrop: light grey, slightly darker towards the bottom, with a soft contact shadow under the mug.
        var t = y / ProductHeight;
        var bg = 0.925 - (0.07 * t);
        var sx = (x - 790) / 300;
        var sy = (y - 915) / 46;
        var shadow = 0.28 * Math.Exp(-((sx * sx) + (sy * sy)) * 1.6);
        var v = bg * (1 - shadow);
        return (v, v, v * 1.01);
    }

    private static (double R, double G, double B) Wood(int x, int y)
    {
        var grain = Math.Sin((x * 0.018) + (6 * Noise.Fbm(x * 0.0025, y * 0.035, 4, 5)));
        var fine = Noise.Fbm(x * 0.05, y * 0.6, 2, 9) - 0.5;
        var k = 0.88 + (0.1 * grain) + (0.08 * fine);
        return (0.58 * k, 0.40 * k, 0.26 * k);
    }

    private static ImageFrameBuffer Opaque(int width, int height, Func<int, int, (double R, double G, double B)> pixel)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var (r, g, b) = pixel(x, y);
                var i = (y * stride) + (x * 4);
                pixels[i] = Byte(b);
                pixels[i + 1] = Byte(g);
                pixels[i + 2] = Byte(r);
                pixels[i + 3] = 255;
            }
        });
        return new ImageFrameBuffer(width, height, stride, PixelFormatKind.Bgra8Premultiplied, pixels);
    }

    private static byte Byte(double v) => (byte)Math.Clamp(Math.Round(v * 255), 0, 255);

    /// <summary>A minimal hand content stream builder (Helvetica text, raw operators).</summary>
    private sealed class Content
    {
        private readonly StringBuilder _s = new();

        public void Text(string font, double size, double x, double y, string text, string rgb = "0 0 0")
            => _s.Append(CultureInfo.InvariantCulture, $"BT {rgb} rg /{font} {N(size)} Tf {N(x)} {N(y)} Td ({text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("(", "\\(", StringComparison.Ordinal).Replace(")", "\\)", StringComparison.Ordinal)}) Tj ET\n");

        public void Raw(string op) => _s.Append(op).Append('\n');

        public override string ToString() => _s.ToString();
    }

    /// <summary>A classic-xref PDF writer with reservable object numbers.</summary>
    private sealed class PdfWriter
    {
        private readonly List<byte[]?> _objects = [];

        public int Reserve()
        {
            _objects.Add(null);
            return _objects.Count;
        }

        public int Add(string body)
        {
            _objects.Add(Encoding.Latin1.GetBytes(body));
            return _objects.Count;
        }

        public void Set(int id, string body) => _objects[id - 1] = Encoding.Latin1.GetBytes(body);

        public int AddStream(string dict, byte[] data)
        {
            byte[] body = data;
            var filter = string.Empty;
            if (!dict.Contains("/Filter", StringComparison.Ordinal) && data.Length > 256)
            {
                using var ms = new MemoryStream();
                using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    z.Write(data);
                }

                body = ms.ToArray();
                filter = " /Filter /FlateDecode";
            }

            using var output = new MemoryStream();
            output.Write(Encoding.ASCII.GetBytes($"<< {dict}{filter} /Length {body.Length} >>\nstream\n"));
            output.Write(body);
            output.Write("\nendstream"u8);
            _objects.Add(output.ToArray());
            return _objects.Count;
        }

        public byte[] Finish(int catalog, string title)
        {
            var info = Add($"<< /Title ({title}) /Author (Preview Clone SampleGen) /CreationDate (D:20261213120000Z) >>");
            using var output = new MemoryStream();
            output.Write(Encoding.Latin1.GetBytes("%PDF-1.7\n%âãÏÓ\n"));
            var offsets = new long[_objects.Count];
            for (var i = 0; i < _objects.Count; i++)
            {
                offsets[i] = output.Position;
                output.Write(Encoding.ASCII.GetBytes($"{i + 1} 0 obj\n"));
                output.Write(_objects[i] ?? throw new InvalidOperationException($"Object {i + 1} was never set."));
                output.Write("\nendobj\n"u8);
            }

            var xref = output.Position;
            output.Write(Encoding.ASCII.GetBytes($"xref\n0 {_objects.Count + 1}\n0000000000 65535 f \n"));
            foreach (var offset in offsets)
            {
                output.Write(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n")));
            }

            output.Write(Encoding.ASCII.GetBytes($"trailer\n<< /Size {_objects.Count + 1} /Root {catalog} 0 R /Info {info} 0 R >>\nstartxref\n{xref}\n%%EOF\n"));
            return output.ToArray();
        }
    }

    private readonly record struct PointD(double X, double Y);

    /// <summary>A grayscale image (0 = black, 1 = white) with bilinear sampling.</summary>
    private sealed class Gray(int w, int h, float[] p)
    {
        public static Gray From(ImageFrameBuffer f)
        {
            var p = new float[f.Width * f.Height];
            for (var y = 0; y < f.Height; y++)
            {
                var row = f.GetRowReadOnly(y);
                for (var x = 0; x < f.Width; x++)
                {
                    var a = row[(x * 4) + 3] / 255f;
                    var l = ((0.114f * row[x * 4]) + (0.587f * row[(x * 4) + 1]) + (0.299f * row[(x * 4) + 2])) / 255f;
                    p[(y * f.Width) + x] = l + (1 - a); // premultiplied over white
                }
            }

            return new Gray(f.Width, f.Height, p);
        }

        public double Sample(double x, double y, double outside)
        {
            if (x < 0 || y < 0 || x > w - 1 || y > h - 1)
            {
                return outside;
            }

            var x0 = (int)x;
            var y0 = (int)y;
            var x1 = Math.Min(x0 + 1, w - 1);
            var y1 = Math.Min(y0 + 1, h - 1);
            var fx = x - x0;
            var fy = y - y0;
            var top = (p[(y0 * w) + x0] * (1 - fx)) + (p[(y0 * w) + x1] * fx);
            var bottom = (p[(y1 * w) + x0] * (1 - fx)) + (p[(y1 * w) + x1] * fx);
            return (top * (1 - fy)) + (bottom * fy);
        }
    }

    /// <summary>An RGB image (0..1, composited over white) with bilinear sampling.</summary>
    private sealed class Rgb(int w, int h, float[] p)
    {
        public int W => w;

        public int H => h;

        public static Rgb From(ImageFrameBuffer f)
        {
            var p = new float[f.Width * f.Height * 3];
            for (var y = 0; y < f.Height; y++)
            {
                var row = f.GetRowReadOnly(y);
                for (var x = 0; x < f.Width; x++)
                {
                    var o = ((y * f.Width) + x) * 3;
                    var white = 1 - (row[(x * 4) + 3] / 255f);
                    p[o] = (row[(x * 4) + 2] / 255f) + white;
                    p[o + 1] = (row[(x * 4) + 1] / 255f) + white;
                    p[o + 2] = (row[x * 4] / 255f) + white;
                }
            }

            return new Rgb(f.Width, f.Height, p);
        }

        public (double R, double G, double B) Sample(double x, double y)
        {
            var x0 = Math.Clamp((int)x, 0, w - 1);
            var y0 = Math.Clamp((int)y, 0, h - 1);
            var x1 = Math.Min(x0 + 1, w - 1);
            var y1 = Math.Min(y0 + 1, h - 1);
            var fx = x - x0;
            var fy = y - y0;
            double C(int xx, int yy, int c) => p[(((yy * w) + xx) * 3) + c];
            double L(int c) => (((C(x0, y0, c) * (1 - fx)) + (C(x1, y0, c) * fx)) * (1 - fy)) + (((C(x0, y1, c) * (1 - fx)) + (C(x1, y1, c) * fx)) * fy);
            return (L(0), L(1), L(2));
        }
    }

    /// <summary>A projective map from photo pixels to the source image (solved from four corner correspondences).</summary>
    private sealed class Homography(double[] h)
    {
        /// <summary>Maps photo pixel quad corners (TL, TR, BR, BL) to the source image corners.</summary>
        public static Homography FromQuad(PointD[] quad, int srcWidth, int srcHeight)
        {
            PointD[] src = [new(0, 0), new(srcWidth - 1, 0), new(srcWidth - 1, srcHeight - 1), new(0, srcHeight - 1)];
            var a = new double[8, 9];
            for (var i = 0; i < 4; i++)
            {
                var (x, y) = (quad[i].X, quad[i].Y);
                var (u, v) = (src[i].X, src[i].Y);
                double[] r1 = [x, y, 1, 0, 0, 0, -u * x, -u * y, u];
                double[] r2 = [0, 0, 0, x, y, 1, -v * x, -v * y, v];
                for (var k = 0; k < 9; k++)
                {
                    a[2 * i, k] = r1[k];
                    a[(2 * i) + 1, k] = r2[k];
                }
            }

            for (var col = 0; col < 8; col++)
            {
                var pivot = Enumerable.Range(col, 8 - col).MaxBy(r => Math.Abs(a[r, col]));
                for (var k = 0; k < 9; k++)
                {
                    (a[col, k], a[pivot, k]) = (a[pivot, k], a[col, k]);
                }

                for (var r = 0; r < 8; r++)
                {
                    if (r == col)
                    {
                        continue;
                    }

                    var f = a[r, col] / a[col, col];
                    for (var k = col; k < 9; k++)
                    {
                        a[r, k] -= f * a[col, k];
                    }
                }
            }

            var h = new double[9];
            for (var i = 0; i < 8; i++)
            {
                h[i] = a[i, 8] / a[i, i];
            }

            h[8] = 1;
            return new Homography(h);
        }

        public (double U, double V) Map(double x, double y)
        {
            var w = (h[6] * x) + (h[7] * y) + h[8];
            return (((h[0] * x) + (h[1] * y) + h[2]) / w, ((h[3] * x) + (h[4] * y) + h[5]) / w);
        }
    }

    /// <summary>Deterministic hash noise.</summary>
    private static class Noise
    {
        public static double Hash(int x, int y, int seed)
        {
            unchecked
            {
                var h = (uint)((x * 374761393) + (y * 668265263) + (seed * 974711));
                h = (h ^ (h >> 13)) * 1274126177;
                return (h ^ (h >> 16)) / (double)uint.MaxValue;
            }
        }

        public static double Gaussian(int x, int y, int seed)
            => (Hash(x, y, seed) + Hash(x, y, seed + 1) + Hash(x, y, seed + 2) - 1.5) * 2;

        public static double Fbm(double x, double y, int octaves, int seed)
        {
            double sum = 0, amp = 0.5;
            for (var o = 0; o < octaves; o++)
            {
                sum += amp * Value(x, y, seed + o);
                x *= 2;
                y *= 2;
                amp /= 2;
            }

            return sum;
        }

        private static double Value(double x, double y, int seed)
        {
            var x0 = (int)Math.Floor(x);
            var y0 = (int)Math.Floor(y);
            var fx = x - x0;
            var fy = y - y0;
            fx = fx * fx * (3 - (2 * fx));
            fy = fy * fy * (3 - (2 * fy));
            var a = Hash(x0, y0, seed);
            var b = Hash(x0 + 1, y0, seed);
            var c = Hash(x0, y0 + 1, seed);
            var d = Hash(x0 + 1, y0 + 1, seed);
            return (((a * (1 - fx)) + (b * fx)) * (1 - fy)) + (((c * (1 - fx)) + (d * fx)) * fy);
        }
    }
}
