using System.Globalization;
using System.IO.Compression;
using System.Text;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.SampleGen;

/// <summary>
/// Milestone 2 verification samples: a photo-like landscape, a bilevel "scan", an Ultra HDR gain map, a PDF that resembles
/// <c>docs/design/reference/macos-dark-toc-view-menu.png</c> (headings, body text, light-blue and orange diagram boxes, an
/// embedded colour photo, a bilevel scanned image, four pages and an outline) and a long colourful PDF for glass-over-content.
/// Everything is synthesised deterministically (fixed seeds), so the files are reproducible.
/// </summary>
internal static class M2Samples
{
    /// <summary>Renders a deterministic photo-like landscape (sky, sun, clouds, mountains, lake, film grain) as BGRA8.</summary>
    public static ImageFrameBuffer Landscape(int width, int height)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        var horizon = 0.58;
        var lake = 0.72;
        var sunX = 0.68 * width;
        var sunY = 0.40 * height;
        var sunR = 0.035 * width;
        for (var y = 0; y < height; y++)
        {
            var v = y / (double)height;
            for (var x = 0; x < width; x++)
            {
                var u = x / (double)width;
                var (r, g, b) = Sky(u, v, horizon);

                // Sun disc and glow.
                var d = Math.Sqrt(((x - sunX) * (x - sunX)) + ((y - sunY) * (y - sunY)));
                var glow = Math.Exp(-d / (sunR * 3.0));
                r += 120 * glow;
                g += 95 * glow;
                b += 50 * glow;
                if (d < sunR)
                {
                    (r, g, b) = (255, 248, 225);
                }

                // Clouds.
                var cloud = Fbm(u * 6, v * 14, 5, 11) - 0.52;
                if (cloud > 0 && v < horizon)
                {
                    var c = Math.Min(1, cloud * 4) * (1 - (v / horizon * 0.5));
                    r = Lerp(r, 245, c);
                    g = Lerp(g, 238, c);
                    b = Lerp(b, 235, c);
                }

                // Three mountain layers, far to near.
                var layers = new (double Base, double Amp, double Freq, int Seed, double R, double G, double B)[]
                {
                    (0.50, 0.12, 3.0, 21, 118, 120, 165),
                    (0.56, 0.10, 5.0, 37, 72, 92, 118),
                    (0.64, 0.08, 9.0, 53, 38, 74, 52),
                };
                foreach (var layer in layers)
                {
                    var ridge = layer.Base - (layer.Amp * Fbm(u * layer.Freq, layer.Seed, 4, layer.Seed));
                    if (v > ridge && v < lake)
                    {
                        var shade = 0.75 + (0.4 * Fbm(u * 40, v * 40, 3, layer.Seed + 1));
                        r = layer.R * shade;
                        g = layer.G * shade;
                        b = layer.B * shade;
                    }
                }

                // Lake: mirrored sky with ripples.
                if (v >= lake)
                {
                    var mirror = horizon - ((v - lake) * 1.6);
                    var ripple = 0.015 * Math.Sin((v * 900) + (6 * Fbm(u * 8, v * 30, 2, 71)));
                    var (sr, sg, sb) = Sky(Math.Clamp(u + ripple, 0, 1), Math.Max(0, mirror), horizon);
                    var sunGlint = Math.Exp(-Math.Abs(x - sunX) / (sunR * 1.5)) * Math.Max(0, Math.Sin(v * 700)) * 0.9;
                    r = (sr * 0.55) + (200 * sunGlint);
                    g = (sg * 0.60) + (170 * sunGlint);
                    b = (sb * 0.70) + (110 * sunGlint);
                }

                var grain = (Hash(x, y, 97) - 0.5) * 12;
                var i = (y * stride) + (x * 4);
                pixels[i] = ClampByte(b + grain);
                pixels[i + 1] = ClampByte(g + grain);
                pixels[i + 2] = ClampByte(r + grain);
                pixels[i + 3] = 255;
            }
        }

        return new ImageFrameBuffer(width, height, stride, PixelFormatKind.Bgra8Premultiplied, pixels);
    }

    /// <summary>
    /// Builds the Gray8 gain map for an SDR base: bright areas (sun, sky glow, glints) get up to the full boost, so the HDR
    /// rendition is visibly brighter in the highlights. The map is a quarter of the base resolution, as Ultra HDR files use.
    /// </summary>
    public static ImageFrameBuffer GainMapFor(ImageFrameBuffer sdr, int factor = 4)
    {
        var width = Math.Max(1, sdr.Width / factor);
        var height = Math.Max(1, sdr.Height / factor);
        var map = new byte[width * height];
        var src = sdr.Pixels.AsSpan();
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (Math.Min(sdr.Height - 1, (y * factor) + (factor / 2)) * sdr.Stride) + (Math.Min(sdr.Width - 1, (x * factor) + (factor / 2)) * 4);
                var lum = ((0.0722 * src[i]) + (0.7152 * src[i + 1]) + (0.2126 * src[i + 2])) / 255.0;
                var t = Math.Clamp((lum - 0.55) / 0.45, 0, 1);
                map[(y * width) + x] = (byte)Math.Round(255 * t * t * (3 - (2 * t)));
            }
        }

        return new ImageFrameBuffer(width, height, width, PixelFormatKind.Gray8, map);
    }

    /// <summary>Gets the Ultra HDR metadata used for the sample: up to 3 stops (8×) of boost, full weight at 8× headroom.</summary>
    public static GainMapMetadata UltraHdrMetadata { get; } = new(new GainMapChannel(0.0, 3.0), hdrCapacityMin: 0.0, hdrCapacityMax: 3.0);

    /// <summary>
    /// Synthesises a 1-bit "scanned page" (text-like glyph rows, a heading, a rule and scanner specks). Rows are packed MSB
    /// first and padded to whole bytes; 1 = white, 0 = ink (PDF DeviceGray with the default Decode array).
    /// </summary>
    public static byte[] BilevelScan(int width, int height)
    {
        var ink = new bool[width * height];
        void Dot(int x, int y)
        {
            if (x >= 0 && y >= 0 && x < width && y < height)
            {
                ink[(y * width) + x] = true;
            }
        }

        void Box(int x0, int y0, int w, int h)
        {
            for (var y = y0; y < y0 + h; y++)
            {
                for (var x = x0; x < x0 + w; x++)
                {
                    Dot(x, y);
                }
            }
        }

        void Glyph(int x0, int baseline, int size, int seed)
        {
            var w = (int)(size * 0.6);
            var shape = (int)(Hash(seed, size, 5) * 6);
            var stem = Math.Max(2, size / 7);
            switch (shape)
            {
                case 0: // l / i
                    Box(x0, baseline - size, stem, size);
                    break;
                case 1: // o
                    for (var a = 0; a < 360; a += 3)
                    {
                        var rx = (w / 2.0) - 1;
                        var ry = size * 0.33;
                        for (var t = 0; t < stem; t++)
                        {
                            Dot(x0 + (int)((w / 2.0) + ((rx - t) * Math.Cos(a * Math.PI / 180))), baseline - (int)(ry + ((ry - t) * Math.Sin(a * Math.PI / 180))));
                        }
                    }

                    break;
                case 2: // n
                    Box(x0, baseline - (int)(size * 0.66), stem, (int)(size * 0.66));
                    Box(x0 + w - stem, baseline - (int)(size * 0.6), stem, (int)(size * 0.6));
                    Box(x0, baseline - (int)(size * 0.66), w, stem);
                    break;
                case 3: // e-like
                    Box(x0, baseline - (int)(size * 0.66), stem, (int)(size * 0.66));
                    Box(x0, baseline - (int)(size * 0.66), w, stem);
                    Box(x0, baseline - (int)(size * 0.36), w, stem);
                    Box(x0, baseline - stem, w, stem);
                    break;
                case 4: // t
                    Box(x0 + (w / 2) - (stem / 2), baseline - size, stem, size);
                    Box(x0, baseline - (int)(size * 0.66), w, stem);
                    break;
                default: // h
                    Box(x0, baseline - size, stem, size);
                    Box(x0 + w - stem, baseline - (int)(size * 0.6), stem, (int)(size * 0.6));
                    Box(x0, baseline - (int)(size * 0.66), w, stem);
                    break;
            }
        }

        var margin = width / 12;
        var seedCounter = 0;
        void Line(int baseline, int size, int right, int line)
        {
            var x = margin;
            while (x < right - (size * 3))
            {
                var letters = 2 + (int)(Hash(line, x, 3) * 7);
                for (var k = 0; k < letters && x < right - size; k++)
                {
                    Glyph(x, baseline, size, ++seedCounter);
                    x += (int)(size * 0.75);
                }

                x += size;
            }
        }

        Line(margin + 34, 30, width - margin, 0);
        Box(margin, margin + 52, width - (2 * margin), 3);
        var lineNo = 1;
        for (var baseline = margin + 100; baseline < height - margin; baseline += 26)
        {
            var right = lineNo % 5 == 0 ? width / 2 : width - margin;
            Line(baseline, 14, right, lineNo++);
        }

        for (var k = 0; k < width * height / 900; k++)
        {
            Dot((int)(Hash(k, 1, 13) * width), (int)(Hash(k, 2, 17) * height));
        }

        var rowBytes = (width + 7) / 8;
        var packed = new byte[rowBytes * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (!ink[(y * width) + x])
                {
                    packed[(y * rowBytes) + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                }
            }
        }

        return packed;
    }

    /// <summary>
    /// Writes the dark-appearance reference PDF: four Letter pages with an outline. Page 1 has the "Chapter 1 / Introduction"
    /// headings, two paragraphs and a light-blue/orange architecture diagram; page 2 embeds the colour photo (DCTDecode) and the
    /// bilevel scan (1 bpc); pages 3–4 have a coloured table, link-blue text, a bar chart and a labelled colour disc (a round
    /// chromatic fill: under Dark Appearance it keeps its colour while the corners around it follow the dark page).
    /// </summary>
    public static byte[] DarkReferencePdf(byte[] photoJpeg, int photoWidth, int photoHeight, byte[] scanBits, int scanWidth, int scanHeight)
    {
        var pdf = new HandPdf();
        var photo = pdf.AddStream($"/Type /XObject /Subtype /Image /Width {photoWidth} /Height {photoHeight} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode", photoJpeg);
        var scan = pdf.AddStream($"/Type /XObject /Subtype /Image /Width {scanWidth} /Height {scanHeight} /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /FlateDecode", Deflate(scanBits));

        var lightBlue = (0.56, 0.78, 0.86);
        var orange = (0.80, 0.53, 0.20);
        var lightOrange = (0.88, 0.64, 0.36);
        var ink = (0.0, 0.0, 0.0);

        // Page 1: headings, paragraphs and the architecture diagram.
        var p1 = new PageBuilder();
        p1.Text("F2", 26, 72, 708, "Chapter 1", ink);
        p1.Text("F2", 26, 72, 652, "Introduction", ink);
        var y = p1.Paragraph(72, 606, 468, 11, 15,
            "Preview Clone is a viewer and editor for PDF documents and images. It is based on a modern rendering stack, and its canvas is "
            + "drawn by Direct3D 12. For maximum fidelity we implemented two rendering paths: a tiled GPU canvas for the live view and a "
            + "precise CPU path for printing and export.");
        y = p1.Paragraph(72, y - 8, 468, 11, 15,
            "One main design goal was to make reading as comfortable as possible. You can use Dark Appearance on a single document, or "
            + "keep the paper white for printing. All conversions run in linear light, and photographs keep their original colours "
            + "while text and diagrams follow the dark theme.");

        // "User Tools" panel with two rows of orange boxes.
        p1.Box(90, 330, 432, 112, lightBlue);
        p1.Centered("F1", 18, 90, 432, 420, "User Tools", ink);
        string[][] tools = [["viewer", "markup", "export", "slideshow"], ["search", "redact", "inspect", "print-queue"]];
        for (var row = 0; row < 2; row++)
        {
            var bx = 98.0;
            foreach (var label in tools[row])
            {
                var w = label.Length > 7 ? 120.0 : 92.0;
                p1.Box(bx, 380 - (row * 40), w, 30, orange);
                p1.Centered("F1", 14, bx, w, 390 - (row * 40), label, ink);
                bx += w + 8;
            }
        }

        // "Services" panel.
        p1.Box(90, 244, 432, 76, lightBlue);
        p1.Centered("F1", 18, 90, 432, 298, "Services", ink);
        var sx = 98.0;
        foreach (var label in new[] { "render", "decode", "layout", "colour", "cache-ctl" })
        {
            p1.Box(sx, 252, 77, 30, lightOrange);
            p1.Centered("F1", 13, sx, 77, 262, label, ink);
            sx += 84;
        }

        // Two VM stacks and two containers.
        for (var k = 0; k < 2; k++)
        {
            var vx = 94 + (k * 106);
            p1.Box(vx, 120, 100, 112, (0.36, 0.38, 0.38));
            p1.Centered("F1", 16, vx, 100, 212, "VM", ink);
            p1.Box(vx + 6, 176, 42, 24, (0.05, 0.05, 0.05));
            p1.Centered("F1", 12, vx + 6, 42, 184, "App", (1.0, 1.0, 1.0));
            p1.Box(vx + 52, 176, 42, 24, (0.05, 0.05, 0.05));
            p1.Centered("F1", 12, vx + 52, 42, 184, "App", (1.0, 1.0, 1.0));
            p1.Box(vx + 6, 130, 88, 40, lightBlue);
            p1.Centered("F1", 16, vx + 6, 88, 144, "Guest OS", ink);
        }

        p1.Box(90, 92, 212, 24, orange);
        p1.Centered("F1", 16, 90, 212, 99, "Hypervisor", ink);
        for (var k = 0; k < 2; k++)
        {
            var cx = 314 + (k * 106);
            p1.Box(cx, 112, 100, 84, (0.30, 0.32, 0.32));
            p1.Centered("F1", 15, cx, 100, 172, "Container", ink);
            p1.Box(cx + 6, 120, 42, 24, (0.05, 0.05, 0.05));
            p1.Centered("F1", 12, cx + 6, 42, 128, "App", (1.0, 1.0, 1.0));
            p1.Box(cx + 52, 120, 42, 24, (0.05, 0.05, 0.05));
            p1.Centered("F1", 12, cx + 52, 42, 128, "App", (1.0, 1.0, 1.0));
        }

        p1.Box(90, 48, 432, 36, lightBlue);
        p1.Centered("F1", 18, 90, 432, 60, "Windows Kernel", ink);
        p1.Box(98, 54, 52, 24, orange);
        p1.Centered("F1", 12, 98, 52, 62, "WDDM", ink);
        p1.Box(398, 54, 56, 24, orange);
        p1.Centered("F1", 12, 398, 56, 62, "DXGI", ink);
        p1.Box(460, 54, 56, 24, orange);
        p1.Centered("F1", 12, 460, 56, 62, "WIC", ink);
        p1.Text("F1", 9, 290, 24, "Page 1 of 4", (0.35, 0.35, 0.35));

        // Page 2: photo and scan.
        var p2 = new PageBuilder();
        p2.Text("F2", 26, 72, 708, "Chapter 2", ink);
        p2.Text("F2", 22, 72, 670, "Images and Scans", ink);
        y = p2.Paragraph(72, 636, 468, 11, 15,
            "Photographs are recognised by their continuous tones and are shown in their original colours, even in Dark Appearance. "
            + "Bilevel scans are pure black and white, so they are inverted together with the text around them.");
        var photoH = 468.0 * photoHeight / photoWidth * 0.62;
        var photoW = 468.0 * 0.62;
        p2.Image("Im1", 72, y - 14 - photoH, photoW, photoH);
        var captionY = y - 30 - photoH;
        p2.Text("F1", 10, 72, captionY, "Figure 1. A continuous-tone photograph (kept in its original colours).", (0.25, 0.25, 0.25));
        p2.Text("F1", 11, 72 + photoW + 16, y - 30, "Read more at", ink);
        p2.Text("F1", 11, 72 + photoW + 16, y - 46, "preview.example/dark", (0.0, 0.40, 0.85));
        var scanW = 300.0;
        var scanH = scanW * scanHeight / scanWidth;
        p2.Image("Im2", 72, captionY - 20 - scanH, scanW, scanH);
        p2.Rect(72, captionY - 20 - scanH, scanW, scanH, (0.6, 0.6, 0.6));
        p2.Text("F1", 10, 72, captionY - 36 - scanH, "Figure 2. A bilevel scanned page (inverted with the text).", (0.25, 0.25, 0.25));
        p2.Text("F1", 9, 290, 24, "Page 2 of 4", (0.35, 0.35, 0.35));

        // Page 3: coloured table and link-blue text.
        var p3 = new PageBuilder();
        p3.Text("F2", 26, 72, 708, "Chapter 3", ink);
        p3.Text("F2", 22, 72, 670, "Markup and Redaction", ink);
        y = p3.Paragraph(72, 636, 468, 11, 15,
            "Redaction removes the text, vector graphics and image pixels under each box when the document is saved. The confidential "
            + "account number 4111-2222-3333-4444 below is a test value for the redaction check.");
        string[] header = ["Feature", "Shortcut", "Status"];
        string[][] rows = [["Dark Appearance", "View menu", "On"], ["Redaction Selection", "Markup", "Staged"], ["Adjust Color", "Ctrl+Alt+C", "Live"], ["HDR Display", "View menu", "Gated"]];
        var ty = y - 30;
        p3.Box(72, ty, 468, 24, (0.16, 0.42, 0.78));
        for (var c = 0; c < 3; c++)
        {
            p3.Text("F2", 12, 80 + (c * 156), ty + 8, header[c], (1.0, 1.0, 1.0));
        }

        for (var r = 0; r < rows.Length; r++)
        {
            ty -= 24;
            p3.Box(72, ty, 468, 24, r % 2 == 0 ? (0.93, 0.95, 0.98) : (1.0, 1.0, 1.0));
            for (var c = 0; c < 3; c++)
            {
                p3.Text("F1", 11, 80 + (c * 156), ty + 8, rows[r][c], c == 2 ? (0.10, 0.55, 0.25) : ink);
            }
        }

        p3.Box(72, ty - 40, 260, 18, (1.0, 0.93, 0.35));
        p3.Text("F1", 11, 76, ty - 35, "Highlighted sentence in the source document.", ink);
        p3.Text("F1", 11, 72, ty - 70, "Links stay blue in Dark Appearance:", ink);
        p3.Text("F1", 11, 262, ty - 70, "preview.example/redaction", (0.0, 0.40, 0.85));
        p3.Text("F1", 9, 290, 24, "Page 3 of 4", (0.35, 0.35, 0.35));

        // Page 4: bar chart.
        var p4 = new PageBuilder();
        p4.Text("F2", 26, 72, 708, "Chapter 4", ink);
        p4.Text("F2", 22, 72, 670, "Summary", ink);
        y = p4.Paragraph(72, 636, 468, 11, 15,
            "The chart compares the time spent per frame in each stage of the canvas pipeline. Hue and chroma are preserved when the page "
            + "is shown in Dark Appearance, so every series stays recognisable.");
        (string Label, double Value, (double, double, double) Colour)[] bars =
        [
            ("Decode", 0.55, (0.20, 0.45, 0.85)), ("Tiles", 0.80, (0.95, 0.55, 0.15)), ("Glass", 0.35, (0.55, 0.30, 0.75)),
            ("Dark", 0.25, (0.20, 0.65, 0.35)), ("Present", 0.45, (0.85, 0.25, 0.25)),
        ];
        var baseY = y - 260;
        p4.Box(90, baseY, 430, 1.2, ink);
        for (var k = 0; k < bars.Length; k++)
        {
            var bx = 110 + (k * 82);
            p4.Box(bx, baseY + 1.2, 52, 200 * bars[k].Value, bars[k].Colour);
            p4.Centered("F1", 11, bx, 52, baseY - 16, bars[k].Label, ink);
        }

        // A round chromatic fill with a dark label (M2-DESIGN §3 bucket 3: the disc keeps its colour, its corners invert).
        p4.Disc(306, 230, 44, (0.60, 0.82, 0.78));
        p4.Centered("F1", 14, 262, 88, 225, "60 fps", ink);
        p4.Text("F1", 10, 362, 226, "Round fills keep their colour", (0.25, 0.25, 0.25));
        p4.Text("F1", 9, 290, 24, "Page 4 of 4", (0.35, 0.35, 0.35));

        var pages = new[] { p1, p2, p3, p4 };
        var resources = $"/Font << /F1 {HandPdf.FontRegular} 0 R /F2 {HandPdf.FontBold} 0 R >> /XObject << /Im1 {photo} 0 R /Im2 {scan} 0 R >>";
        var outline = new (string Title, int Page, double Top, int Parent)[]
        {
            ("Introduction", 0, 792, -1), ("Architecture diagram", 0, 450, 0), ("Images and Scans", 1, 792, -1),
            ("Scanned pages", 1, 300, 2), ("Markup and Redaction", 2, 792, -1), ("Summary", 3, 792, -1),
        };
        return pdf.Finish(pages, resources, outline, "Preview Clone dark appearance sample");
    }

    /// <summary>Writes a long, saturated PDF (eight pages of rainbow bands, discs and text panels) for glass-over-content shots.</summary>
    public static byte[] GlassLongPdf(int pageCount = 8)
    {
        var pdf = new HandPdf();
        var pages = new List<PageBuilder>();
        for (var p = 0; p < pageCount; p++)
        {
            var page = new PageBuilder();
            for (var band = 0; band < 33; band++)
            {
                var hue = ((band * 11) + (p * 45)) % 360;
                page.Box(0, band * 24, 612, 24.5, Hsv(hue, 0.85, 0.95));
            }

            for (var k = 0; k < 5; k++)
            {
                var hue = ((k * 72) + (p * 30) + 180) % 360;
                page.Disc(80 + (k * 113), 600 - ((k % 2) * 90), 46 + (k * 4), Hsv(hue, 0.9, 0.85));
            }

            page.Box(60, 140, 492, 300, (1.0, 1.0, 1.0));
            page.Text("F2", 30, 80, 400, string.Create(CultureInfo.InvariantCulture, $"Liquid Glass page {p + 1}"), (0.05, 0.05, 0.05));
            page.Paragraph(80, 366, 452, 12, 17,
                "Scroll this document under the toolbar: the capsules refract and blur the colourful bands behind them, the scroll-edge "
                + "band separates the toolbar from the content, and the icons switch between dark and light as the brightness under "
                + "each capsule changes. Black text on white panels and saturated colours exercise both extremes of the adaptive tint.");
            page.Box(80, 160, 140, 60, (0.0, 0.0, 0.0));
            page.Text("F2", 16, 96, 184, "Black", (1.0, 1.0, 1.0));
            page.Box(236, 160, 140, 60, (0.98, 0.98, 0.98));
            page.Rect(236, 160, 140, 60, (0.7, 0.7, 0.7));
            page.Text("F2", 16, 252, 184, "White", (0.0, 0.0, 0.0));
            page.Box(392, 160, 140, 60, (0.0, 0.47, 0.83));
            page.Text("F2", 16, 408, 184, "Accent", (1.0, 1.0, 1.0));
            page.Text("F2", 14, 270, 40, string.Create(CultureInfo.InvariantCulture, $"{p + 1} / {pageCount}"), (1.0, 1.0, 1.0));
            pages.Add(page);
        }

        var resources = $"/Font << /F1 {HandPdf.FontRegular} 0 R /F2 {HandPdf.FontBold} 0 R >>";
        var outline = Enumerable.Range(0, pageCount).Select(i => (string.Create(CultureInfo.InvariantCulture, $"Page {i + 1}"), i, 792.0, -1)).ToArray();
        return pdf.Finish(pages, resources, outline, "Preview Clone glass sample");
    }

    private static (double R, double G, double B) Sky(double u, double v, double horizon)
    {
        var t = Math.Clamp(v / horizon, 0, 1);
        return (Lerp(38, 252, t * t), Lerp(92, 186, t * t), Lerp(172, 140, t));
    }

    private static (double, double, double) Hsv(double h, double s, double v)
    {
        var c = v * s;
        var x = c * (1 - Math.Abs((h / 60 % 2) - 1));
        var m = v - c;
        var (r, g, b) = (h / 60) switch
        {
            < 1 => (c, x, 0.0),
            < 2 => (x, c, 0.0),
            < 3 => (0.0, c, x),
            < 4 => (0.0, x, c),
            < 5 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return (r + m, g + m, b + m);
    }

    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);

    private static byte ClampByte(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);

    private static double Hash(int x, int y, int seed)
    {
        unchecked
        {
            var h = (uint)((x * 374761393) + (y * 668265263) + (seed * 1442695041));
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0xFFFFFF) / (double)0x1000000;
        }
    }

    private static double ValueNoise(double x, double y, int seed)
    {
        var xi = (int)Math.Floor(x);
        var yi = (int)Math.Floor(y);
        var fx = x - xi;
        var fy = y - yi;
        fx = fx * fx * (3 - (2 * fx));
        fy = fy * fy * (3 - (2 * fy));
        var a = Lerp(Hash(xi, yi, seed), Hash(xi + 1, yi, seed), fx);
        var b = Lerp(Hash(xi, yi + 1, seed), Hash(xi + 1, yi + 1, seed), fx);
        return Lerp(a, b, fy);
    }

    private static double Fbm(double x, double y, int octaves, int seed)
    {
        double sum = 0, amp = 0.5, norm = 0;
        for (var o = 0; o < octaves; o++)
        {
            sum += amp * ValueNoise(x, y, seed + o);
            norm += amp;
            x *= 2;
            y *= 2;
            amp *= 0.5;
        }

        return sum / norm;
    }

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>Accumulates one page's content stream (Helvetica text, filled boxes, outlines, discs, images).</summary>
    private sealed class PageBuilder
    {
        private static readonly int[] HelveticaWidths =
        [
            278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278, 556, 556, 556, 556, 556, 556, 556, 556,
            556, 556, 278, 278, 584, 584, 584, 556, 1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778,
            667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556, 333, 556, 556, 500, 556, 556, 278, 556,
            556, 222, 222, 500, 222, 833, 556, 556, 556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,
        ];

        private readonly StringBuilder _content = new();

        public string Content => _content.ToString();

        public static double Width(string font, double size, string text)
        {
            double sum = 0;
            foreach (var ch in text)
            {
                sum += ch is >= ' ' and <= '~' ? HelveticaWidths[ch - ' '] : 556;
            }

            return sum * size / 1000 * (font == "F2" ? 1.06 : 1.0);
        }

        public void Text(string font, double size, double x, double y, string text, (double R, double G, double B) colour)
            => Append($"BT {Rgb(colour)} rg /{font} {N(size)} Tf {N(x)} {N(y)} Td ({Escape(text)}) Tj ET");

        public void Centered(string font, double size, double x, double width, double y, string text, (double R, double G, double B) colour)
            => Text(font, size, x + ((width - Width(font, size, text)) / 2), y, text, colour);

        public double Paragraph(double x, double y, double width, double size, double leading, string text)
        {
            var line = new StringBuilder();
            foreach (var word in text.Split(' '))
            {
                var candidate = line.Length == 0 ? word : line + " " + word;
                if (Width("F1", size, candidate) > width && line.Length > 0)
                {
                    Text("F1", size, x, y, line.ToString(), (0, 0, 0));
                    y -= leading;
                    line.Clear().Append(word);
                }
                else
                {
                    line.Clear().Append(candidate);
                }
            }

            if (line.Length > 0)
            {
                Text("F1", size, x, y, line.ToString(), (0, 0, 0));
                y -= leading;
            }

            return y;
        }

        public void Box(double x, double y, double w, double h, (double R, double G, double B) colour)
            => Append($"{Rgb(colour)} rg {N(x)} {N(y)} {N(w)} {N(h)} re f");

        public void Rect(double x, double y, double w, double h, (double R, double G, double B) colour)
            => Append($"{Rgb(colour)} RG 0.75 w {N(x)} {N(y)} {N(w)} {N(h)} re S");

        public void Disc(double cx, double cy, double r, (double R, double G, double B) colour)
        {
            const double K = 0.5523;
            var k = r * K;
            Append($"{Rgb(colour)} rg {N(cx + r)} {N(cy)} m "
                + $"{N(cx + r)} {N(cy + k)} {N(cx + k)} {N(cy + r)} {N(cx)} {N(cy + r)} c "
                + $"{N(cx - k)} {N(cy + r)} {N(cx - r)} {N(cy + k)} {N(cx - r)} {N(cy)} c "
                + $"{N(cx - r)} {N(cy - k)} {N(cx - k)} {N(cy - r)} {N(cx)} {N(cy - r)} c "
                + $"{N(cx + k)} {N(cy - r)} {N(cx + r)} {N(cy - k)} {N(cx + r)} {N(cy)} c f");
        }

        public void Image(string name, double x, double y, double w, double h)
            => Append($"q {N(w)} 0 0 {N(h)} {N(x)} {N(y)} cm /{name} Do Q");

        private static string Rgb((double R, double G, double B) c) => $"{N(c.R)} {N(c.G)} {N(c.B)}";

        private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        private static string Escape(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("(", "\\(", StringComparison.Ordinal).Replace(")", "\\)", StringComparison.Ordinal);

        private void Append(string op) => _content.Append(op).Append('\n');
    }

    /// <summary>A tiny classic-xref PDF writer (binary-safe streams, pages, outline tree, /Info).</summary>
    private sealed class HandPdf
    {
        public const int FontRegular = 1;
        public const int FontBold = 2;

        private readonly List<byte[]?> _objects = [];

        public HandPdf()
        {
            Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
            Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");
        }

        public int AddStream(string dict, byte[] data)
        {
            using var ms = new MemoryStream();
            ms.Write(Encoding.ASCII.GetBytes($"<< {dict} /Length {data.Length} >>\nstream\n"));
            ms.Write(data);
            ms.Write(Encoding.ASCII.GetBytes("\nendstream"));
            _objects.Add(ms.ToArray());
            return _objects.Count;
        }

        public byte[] Finish(IReadOnlyList<PageBuilder> pages, string resources, IReadOnlyList<(string Title, int Page, double Top, int Parent)> outline, string title)
        {
            var catalog = Reserve();
            var pagesId = Reserve();
            var pageIds = pages.Select(_ => Reserve()).ToArray();
            for (var i = 0; i < pages.Count; i++)
            {
                var content = AddStream(string.Empty, Encoding.Latin1.GetBytes(pages[i].Content));
                Set(pageIds[i], $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 612 792] /Contents {content} 0 R /Resources << {resources} >> >>");
            }

            Set(pagesId, $"<< /Type /Pages /Kids [{string.Join(' ', pageIds.Select(p => $"{p} 0 R"))}] /Count {pages.Count} >>");

            var outlinesId = Reserve();
            var itemIds = outline.Select(_ => Reserve()).ToArray();
            int[] Children(int parent) => [.. Enumerable.Range(0, outline.Count).Where(i => outline[i].Parent == parent)];
            for (var i = 0; i < outline.Count; i++)
            {
                var item = outline[i];
                var siblings = Children(item.Parent);
                var at = Array.IndexOf(siblings, i);
                var parentId = item.Parent < 0 ? outlinesId : itemIds[item.Parent];
                var links = (at > 0 ? $" /Prev {itemIds[siblings[at - 1]]} 0 R" : string.Empty) + (at < siblings.Length - 1 ? $" /Next {itemIds[siblings[at + 1]]} 0 R" : string.Empty);
                var kids = Children(i);
                var kidLinks = kids.Length > 0 ? $" /First {itemIds[kids[0]]} 0 R /Last {itemIds[kids[^1]]} 0 R /Count {kids.Length}" : string.Empty;
                Set(itemIds[i], string.Create(CultureInfo.InvariantCulture, $"<< /Title ({item.Title}) /Parent {parentId} 0 R{links}{kidLinks} /Dest [{pageIds[item.Page]} 0 R /XYZ 0 {item.Top} 0] >>"));
            }

            var roots = Children(-1);
            Set(outlinesId, $"<< /Type /Outlines /First {itemIds[roots[0]]} 0 R /Last {itemIds[roots[^1]]} 0 R /Count {outline.Count} >>");
            Set(catalog, $"<< /Type /Catalog /Pages {pagesId} 0 R /Outlines {outlinesId} 0 R /PageMode /UseOutlines >>");
            var info = Add($"<< /Title ({title}) /Author (Preview Clone SampleGen) /CreationDate (D:20261207120000Z) >>");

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

        private int Add(string body)
        {
            _objects.Add(Encoding.Latin1.GetBytes(body));
            return _objects.Count;
        }

        private int Reserve()
        {
            _objects.Add(null);
            return _objects.Count;
        }

        private void Set(int id, string body) => _objects[id - 1] = Encoding.Latin1.GetBytes(body);
    }
}
