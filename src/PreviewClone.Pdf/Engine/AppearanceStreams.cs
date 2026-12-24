using System.Globalization;
using System.Text;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Pdf.Engine;

/// <summary>A generated FreeText appearance written by PDFium whose resources a file-structure edit still has to add.</summary>
/// <param name="AnnotIndex">The annotation's index in the page's <c>/Annots</c>.</param>
/// <param name="Differences">The codes outside WinAnsi the appearance uses, with their glyph names; <see langword="null"/> when it uses no font.</param>
/// <param name="Alphas">The opacities the appearance uses.</param>
internal sealed record PendingAppearanceResources(int AnnotIndex, IReadOnlyList<(int Code, string GlyphName)>? Differences, IReadOnlyList<byte> Alphas);

/// <summary>A generated FreeText appearance: the content stream (pure ASCII) and the font encoding it needs.</summary>
/// <param name="Content">The content stream (coordinates in PDF page space; the form's <c>/BBox</c> is the annotation rectangle).</param>
/// <param name="FontResourceName">The font resource name used by the content; <see langword="null"/> when the text is drawn as outlines, which need no font.</param>
/// <param name="Differences">Codes outside WinAnsi mapped to glyph names (the <c>/Differences</c> of the font encoding).</param>
/// <param name="FontSize">The font size used.</param>
internal sealed record FreeTextAppearance(string Content, string? FontResourceName, IReadOnlyList<(int Code, string GlyphName)> Differences, double FontSize)
{
    /// <summary>Gets the opacities (0 to 255) the content selects by <see cref="AppearanceStreams.OpacityResourceName"/>.</summary>
    public IReadOnlyList<byte> Alphas { get; init; } = [];
}

/// <summary>
/// Builds the appearance streams of the annotations the app generates (M3): signature stamps (filled Bézier paths, one fill
/// with the non-zero rule so holes and overlaps paint exactly like the overlay) and FreeText (borderless form text with
/// per-cell placement in comb fields, and text boxes of callers that do not say how the text is set; the text boxes of the
/// overlay do, see <see cref="TextBoxAppearance"/>).
/// Streams are written in page coordinates; PDFium's <c>FPDFAnnot_SetAP</c> gives them a <c>/BBox</c> equal to the
/// annotation rectangle and no <c>/Matrix</c>, so page and form space coincide.
/// </summary>
/// <remarks>
/// Latin text is written with the standard Helvetica. It has no glyphs for other scripts and symbols, and its encoding has
/// room for 37 letters outside WinAnsi, so any other text is drawn as outlines (<see cref="TextOutlines"/>), and one that no
/// installed font can show gets no appearance at all: an appearance never shows other characters than <c>/Contents</c>.
/// </remarks>
internal static class AppearanceStreams
{
    /// <summary>The font resource name of generated FreeText appearances.</summary>
    public const string FontResourceName = "PCHelv";

    /// <summary>Approximate Helvetica cap height (em).</summary>
    private const double CapHeight = 0.718;

    private const double Padding = 2;

    /// <summary>The distance between the baselines of Helvetica text (em).</summary>
    internal const double Leading = 1.15;

    /// <summary>The font of outlined form text (metric-compatible with Helvetica, and what the canvas uses).</summary>
    private const string FormTextFont = "Arial";

    /// <summary>The font of outlined text boxes: what the canvas uses for a text box read from a PDF.</summary>
    private const string TextBoxFont = "Segoe UI";

    private static readonly Encoding WinAnsi = CreateWinAnsi();

    // Codes WinAnsi leaves undefined (plus control codes), used for characters outside WinAnsi via /Differences.
    private static readonly int[] FreeCodes = [.. Enumerable.Range(1, 31), 0x7F, 0x81, 0x8D, 0x8F, 0x90, 0x9D];

    private static readonly Dictionary<char, string> GlyphNames = new()
    {
        ['ğ'] = "gbreve", ['Ğ'] = "Gbreve", ['ş'] = "scedilla", ['Ş'] = "Scedilla", ['ı'] = "dotlessi", ['İ'] = "Idotaccent",
        ['ł'] = "lslash", ['Ł'] = "Lslash", ['ő'] = "ohungarumlaut", ['Ő'] = "Ohungarumlaut", ['ű'] = "uhungarumlaut",
        ['Ű'] = "Uhungarumlaut", ['č'] = "ccaron", ['Č'] = "Ccaron", ['ć'] = "cacute", ['Ć'] = "Cacute", ['ę'] = "eogonek",
        ['Ę'] = "Eogonek", ['ą'] = "aogonek", ['Ą'] = "Aogonek", ['ś'] = "sacute", ['Ś'] = "Sacute", ['ź'] = "zacute",
        ['Ź'] = "Zacute", ['ż'] = "zdotaccent", ['Ż'] = "Zdotaccent", ['ń'] = "nacute", ['Ń'] = "Nacute", ['ř'] = "rcaron",
        ['Ř'] = "Rcaron", ['ě'] = "ecaron", ['Ě'] = "Ecaron", ['ů'] = "uring", ['Ů'] = "Uring", ['đ'] = "dcroat", ['Đ'] = "Dcroat",
    };

    /// <summary>Returns the resource name of the graphics state that sets an opacity.</summary>
    /// <param name="alpha">The opacity, 0 to 255.</param>
    /// <returns>The name.</returns>
    public static string OpacityResourceName(byte alpha) => string.Create(CultureInfo.InvariantCulture, $"PCA{alpha}");

    /// <summary>Formats a number for a content stream (invariant, at most four decimals, no exponent).</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string Num(double value)
    {
        var rounded = Math.Round(value, 4);
        return rounded == 0 ? "0" : rounded.ToString("0.####", CultureInfo.InvariantCulture);
    }

    /// <summary>Builds the appearance of a vector signature stamp.</summary>
    /// <param name="appearance">The paths (page points) and colour.</param>
    /// <returns>The content stream.</returns>
    public static string VectorFill(AnnotationVectorAppearance appearance)
    {
        ArgumentNullException.ThrowIfNull(appearance);
        var fill = appearance.Fill;
        var s = new StringBuilder("q ");
        s.Append(Num(fill.R / 255.0)).Append(' ').Append(Num(fill.G / 255.0)).Append(' ').Append(Num(fill.B / 255.0)).Append(" rg\n");
        foreach (var contour in appearance.Paths)
        {
            var first = contour.Segments[0].P0;
            s.Append(Num(first.X)).Append(' ').Append(Num(first.Y)).Append(" m\n");
            foreach (var segment in contour.Segments)
            {
                if (IsLine(segment))
                {
                    s.Append(Num(segment.P3.X)).Append(' ').Append(Num(segment.P3.Y)).Append(" l\n");
                }
                else
                {
                    s.Append(Num(segment.P1.X)).Append(' ').Append(Num(segment.P1.Y)).Append(' ')
                        .Append(Num(segment.P2.X)).Append(' ').Append(Num(segment.P2.Y)).Append(' ')
                        .Append(Num(segment.P3.X)).Append(' ').Append(Num(segment.P3.Y)).Append(" c\n");
                }
            }

            s.Append("h\n");
        }

        // One fill for all contours: the non-zero rule then treats holes and overlapping strokes like the overlay does.
        s.Append("f Q");
        return s.ToString();
    }

    /// <summary>Returns whether a segment is a straight line written by <see cref="CubicBezier.Line"/>.</summary>
    /// <param name="segment">The segment.</param>
    /// <returns>Whether it is a line.</returns>
    public static bool IsLine(CubicBezier segment)
    {
        var line = CubicBezier.Line(segment.P0, segment.P3);
        var tolerance = 1e-9 * Math.Max(1, segment.ControlBounds.Width + segment.ControlBounds.Height);
        return segment.P1.IsNear(line.P1, tolerance) && segment.P2.IsNear(line.P2, tolerance);
    }

    /// <summary>Returns the rectangle a signature stamp is written with: its bounds, grown to hold every painted point.</summary>
    /// <param name="bounds">The record bounds (page points).</param>
    /// <param name="appearance">The paths.</param>
    /// <returns>The annotation rectangle.</returns>
    public static RectD StampRect(RectD bounds, AnnotationVectorAppearance appearance)
    {
        ArgumentNullException.ThrowIfNull(appearance);
        var painted = PaintedBounds(appearance);
        var rect = bounds.Normalize();
        if (rect.IsEmpty)
        {
            return painted;
        }

        const double slack = 0.01;
        return painted.Left >= rect.Left - slack && painted.Right <= rect.Right + slack && painted.Top >= rect.Top - slack && painted.Bottom <= rect.Bottom + slack
            ? rect
            : rect.Union(painted);
    }

    /// <summary>Returns the bounds of the painted area (flattened curves, not control points).</summary>
    /// <param name="appearance">The paths.</param>
    /// <returns>The bounds.</returns>
    public static RectD PaintedBounds(AnnotationVectorAppearance appearance)
    {
        ArgumentNullException.ThrowIfNull(appearance);
        RectD? bounds = null;
        foreach (var contour in appearance.Paths)
        {
            var box = RectD.BoundingBox(contour.Flatten(0.01));
            bounds = bounds is { } b ? b.Union(box) : box;
        }

        return bounds ?? RectD.Empty;
    }

    /// <summary>
    /// Builds a FreeText appearance (text in Helvetica, or as outlines when Helvetica cannot show it; comb fields place one
    /// character per cell, centred).
    /// </summary>
    /// <param name="rect">The annotation rectangle (page points).</param>
    /// <param name="text">The text (line breaks start new lines unless it is a comb field).</param>
    /// <param name="fontSize">The font size, or <see langword="null"/> for an automatic size that fits the height.</param>
    /// <param name="combCells">The comb cell count, 0 for none.</param>
    /// <param name="textColor">The text colour.</param>
    /// <param name="background">The background fill, or <see langword="null"/>.</param>
    /// <param name="borderWidth">The border width (0 = borderless).</param>
    /// <param name="borderColor">The border colour, or <see langword="null"/> for the text colour.</param>
    /// <param name="wrap">Whether the text is a text box: long lines wrap and the text starts at the top.</param>
    /// <returns>The appearance, or <see langword="null"/> when no installed font can show the text (or it is far too long to be drawn).</returns>
    public static FreeTextAppearance? FreeText(RectD rect, string? text, double? fontSize, int combCells, ColorRgba textColor, ColorRgba? background, double borderWidth, ColorRgba? borderColor = null, bool wrap = false)
    {
        var r = rect.Normalize();
        text ??= string.Empty;
        var lines = combCells > 0
            ? [text.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal)]
            : text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var size = fontSize is { } requested && requested > 0 && double.IsFinite(requested)
            ? requested
            : Math.Clamp(Math.Min(12, (r.Height - (2 * Padding)) / Math.Max(1, lines.Length) / Leading), 4, 12);
        var differences = new List<(int Code, string GlyphName)>();
        var codes = new Dictionary<char, int>();
        var alphas = new List<byte>();
        byte alpha = 255;
        var s = new StringBuilder("/Tx BMC q\n");
        if (background is { } bg)
        {
            s.Append(Opacity(bg)).Append(Color(bg, "rg")).Append(Num(r.Left)).Append(' ').Append(Num(r.Top)).Append(' ').Append(Num(r.Width)).Append(' ').Append(Num(r.Height)).Append(" re f\n");
        }

        if (borderWidth > 0)
        {
            var half = borderWidth / 2;
            s.Append(Opacity(borderColor ?? textColor)).Append(Color(borderColor ?? textColor, "RG")).Append(Num(borderWidth)).Append(" w ").Append(Num(r.Left + half)).Append(' ').Append(Num(r.Top + half)).Append(' ')
                .Append(Num(Math.Max(0, r.Width - borderWidth))).Append(' ').Append(Num(Math.Max(0, r.Height - borderWidth))).Append(" re S\n");
        }

        // Wrapped text stays inside the border; a form text may touch the edge of its field.
        var inset = wrap ? Math.Min(Math.Max(0, borderWidth), Math.Min(r.Width, r.Height) / 2) : 0;
        var left = r.Left + inset + Padding;
        var clip = $"{Num(r.Left + inset)} {Num(r.Top + inset)} {Num(r.Width - (2 * inset))} {Num(r.Height - (2 * inset))} re W n\n";
        if (!CanUseHelvetica(lines))
        {
            if (combCells == 0)
            {
                // DirectWrite also ends a line at these characters.
                lines = lines.SelectMany(l => l.Split('\u000B', '\u000C', '\u0085', '\u2028', '\u2029')).ToArray();
            }

            s.Append(clip).Append(Opacity(textColor)).Append(Color(textColor, "rg")).Append('\n');
            if (!DrawOutlines(s, lines, r, size, combCells, inset, wrap))
            {
                return null;
            }

            s.Append("Q EMC");
            return new FreeTextAppearance(s.ToString(), null, [], size) { Alphas = alphas };
        }

        if (wrap && combCells == 0)
        {
            lines = Wrap(lines, size, r.Width - (2 * (inset + Padding)));
        }

        s.Append(clip).Append(Opacity(textColor));
        s.Append("BT /").Append(FontResourceName).Append(' ').Append(Num(size)).Append(" Tf ").Append(Color(textColor, "rg"));
        if (combCells > 0)
        {
            // r.Top is the smaller y (RectD is y-up here): the baseline centres the cap height vertically.
            var cell = r.Width / combCells;
            var baseline = CenteredBaseline(r, size);
            var chars = lines[0];
            for (var i = 0; i < chars.Length && i < combCells; i++)
            {
                var width = HelveticaWidth(chars[i]) * size / 1000;
                var x = r.Left + (i * cell) + ((cell - width) / 2);
                s.Append("1 0 0 1 ").Append(Num(x)).Append(' ').Append(Num(baseline)).Append(" Tm <")
                    .Append(Encode(chars[i].ToString(), codes, differences)).Append("> Tj\n");
            }
        }
        else
        {
            var leading = size * Leading;
            var baseline = lines.Length == 1 && !wrap ? CenteredBaseline(r, size) : FirstBaseline(r, size, inset);
            for (var i = 0; i < lines.Length; i++)
            {
                var y = lines.Length == 1 ? baseline : baseline - (i * leading);
                s.Append("1 0 0 1 ").Append(Num(left)).Append(' ').Append(Num(y)).Append(" Tm <")
                    .Append(Encode(lines[i], codes, differences)).Append("> Tj\n");
            }
        }

        s.Append("ET Q EMC");
        return new FreeTextAppearance(s.ToString(), FontResourceName, differences, size) { Alphas = alphas };

        string Opacity(ColorRgba color)
        {
            if (color.A == alpha)
            {
                return string.Empty;
            }

            alpha = color.A;
            if (!alphas.Contains(alpha))
            {
                alphas.Add(alpha);
            }

            return $"/{OpacityResourceName(alpha)} gs ";
        }
    }

    private static double CenteredBaseline(RectD r, double size) => r.Top + ((r.Height - (size * CapHeight)) / 2);

    private static double FirstBaseline(RectD r, double size, double inset) => r.Bottom - inset - Padding - (size * 0.8);

    /// <summary>Draws the text of a FreeText as outlines, in the places Helvetica text has.</summary>
    /// <returns>Whether the whole text was drawn.</returns>
    private static bool DrawOutlines(StringBuilder s, string[] lines, RectD r, double size, int combCells, double inset, bool wrap)
    {
        using var outlines = TextOutlines.Create(wrap && combCells == 0 ? TextBoxFont : FormTextFont, size);
        if (outlines is null)
        {
            return false;
        }

        var left = r.Left + inset + Padding;
        if (wrap && combCells == 0)
        {
            return outlines.DrawWrapped(s, string.Join('\n', lines), left, r.Bottom - inset - Padding, r.Width - (2 * (inset + Padding)), r.Top);
        }

        if (combCells == 0)
        {
            var y = lines.Length == 1 ? CenteredBaseline(r, size) : FirstBaseline(r, size, inset);
            return lines.TakeWhile((_, i) => y - (i * size * Leading) > r.Top - size)
                .Select((line, i) => outlines.DrawLine(s, line, left, y - (i * size * Leading), r.Right))
                .All(drawn => drawn);
        }

        // What a reader sees as one character goes into one cell, also when it takes several codes (marks, emoji).
        var cell = r.Width / combCells;
        var baseline = CenteredBaseline(r, size);
        var characters = StringInfo.GetTextElementEnumerator(lines[0]);
        for (var i = 0; i < combCells && characters.MoveNext(); i++)
        {
            if (!outlines.DrawCentered(s, characters.GetTextElement(), r.Left + ((i + 0.5) * cell), baseline))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns whether a text consists of characters of WinAnsi and line breaks only.</summary>
    /// <param name="text">The text.</param>
    /// <returns>Whether it does.</returns>
    public static bool IsWinAnsi(string? text) => text is null || text.All(c => c is '\r' or '\n' || IsWinAnsi(c));

    /// <summary>
    /// Returns whether the standard Helvetica shows a text: characters of WinAnsi, and Latin letters outside it as long as
    /// there are free codes for them. Viewers draw the latter by glyph name; for other scripts and symbols they show empty
    /// boxes, or nothing.
    /// </summary>
    internal static bool CanUseHelvetica(string[] lines)
    {
        var letters = new HashSet<char>();
        return lines.All(line => line.All(c => IsWinAnsi(c) || (IsLatinLetter(c) && (letters.Contains(c) || (letters.Count < FreeCodes.Length && letters.Add(c))))));

        static bool IsLatinLetter(char c) => c is (>= '\u0100' and <= '\u024F') or (>= '\u1E00' and <= '\u1EFF') && char.IsLetter(c);
    }

    private static bool IsWinAnsi(char c)
    {
        if (c is >= ' ' and <= '~')
        {
            return true;
        }

        Span<byte> code = stackalloc byte[4];
        Span<char> back = stackalloc char[4];
        return !char.IsControl(c) && WinAnsi.GetBytes([c], code) == 1 && WinAnsi.GetChars(code[..1], back) == 1 && back[0] == c;
    }

    /// <summary>Breaks lines at spaces so they fit a width (a word that is wider than the box is broken inside).</summary>
    internal static string[] Wrap(string[] lines, double size, double width)
    {
        var available = width * 1000 / size;
        var result = new List<string>();
        foreach (var line in lines)
        {
            var current = new StringBuilder();
            var currentWidth = 0.0;
            var lastSpace = -1;
            foreach (var c in line)
            {
                var advance = HelveticaWidth(c);
                if (currentWidth + advance > available && current.Length > 0 && c != ' ')
                {
                    var keep = lastSpace > 0 ? lastSpace : current.Length;
                    var rest = current.ToString(keep, current.Length - keep).TrimStart(' ');
                    result.Add(current.ToString(0, keep));
                    current.Clear().Append(rest);
                    currentWidth = rest.Sum(HelveticaWidth);
                    lastSpace = -1;
                }

                if (c == ' ')
                {
                    lastSpace = current.Length;
                }

                current.Append(c);
                currentWidth += advance;
            }

            result.Add(current.ToString());
        }

        return [.. result];
    }

    /// <summary>Returns the Helvetica advance width of a character in 1/1000 em (accented letters use their base letter).</summary>
    /// <param name="c">The character.</param>
    /// <returns>The width.</returns>
    public static double HelveticaWidth(char c)
    {
        if (c is >= ' ' and <= '~')
        {
            return AsciiWidths[c - ' '];
        }

        var decomposed = c.ToString().Normalize(NormalizationForm.FormD);
        if (decomposed.Length > 0 && decomposed[0] is >= ' ' and <= '~' && decomposed[0] != c)
        {
            return AsciiWidths[decomposed[0] - ' '];
        }

        return c switch
        {
            'ß' => 611,
            'Æ' => 1000,
            'æ' => 889,
            'Ø' or 'Œ' => 778,
            'ø' => 611,
            'ı' => 278,
            'ł' => 222,
            'Ł' => 556,
            '€' => 556,
            '×' or '÷' or '±' => 584,
            _ => 556,
        };
    }

    internal static string Color(ColorRgba color, string op)
        => string.Create(CultureInfo.InvariantCulture, $"{Num(color.R / 255.0)} {Num(color.G / 255.0)} {Num(color.B / 255.0)} {op} ");

    /// <summary>
    /// Encodes text that <see cref="CanUseHelvetica"/> as hexadecimal font codes: WinAnsi where possible, otherwise free codes
    /// named via /Differences.
    /// </summary>
    internal static string Encode(string text, Dictionary<char, int> codes, List<(int Code, string GlyphName)> differences)
    {
        var hex = new StringBuilder(text.Length * 2);
        Span<byte> one = stackalloc byte[4];
        foreach (var c in text)
        {
            if (!codes.TryGetValue(c, out var code))
            {
                if (WinAnsi.GetBytes([c], one) == 1 && (one[0] != (byte)'?' || c == '?'))
                {
                    code = one[0];
                }
                else
                {
                    code = FreeCodes[differences.Count];
                    differences.Add((code, GlyphNames.TryGetValue(c, out var name) ? name : string.Create(CultureInfo.InvariantCulture, $"uni{(int)c:X4}")));
                    codes[c] = code;
                }
            }

            hex.Append(code.ToString("X2", CultureInfo.InvariantCulture));
        }

        return hex.ToString();
    }

    private static Encoding CreateWinAnsi()
    {
        // Windows-1252 is WinAnsiEncoding; .NET Core needs the code-pages provider for it.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252, new EncoderReplacementFallback("?"), DecoderFallback.ReplacementFallback);
    }

    // Helvetica (AFM) advance widths for ' ' .. '~'.
    private static readonly short[] AsciiWidths =
    [
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278,
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556,
        1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778,
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556,
        333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556,
        556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,
    ];
}
