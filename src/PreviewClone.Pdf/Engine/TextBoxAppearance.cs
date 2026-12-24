using System.Globalization;
using System.Text;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Pdf.Engine;

/// <summary>
/// Builds the appearance of a text box whose record says how its text is set (<see cref="AnnotationRecord.TextLayout"/>), the
/// way the canvas draws it: the fill, the border centred on the edge of the box, and the text inside the padding, turned about
/// the centre of the box and cut off at its edge. Each of the three has the opacity of its own colour.
/// </summary>
/// <remarks>
/// The text is always drawn as outlines (<see cref="TextOutlines"/>): the fonts of the canvas are not among the standard fonts
/// of PDF, and only the canvas' own text layout breaks the lines where the canvas does. When that is not possible (more text
/// than an appearance should hold) Latin text falls back to the standard Helvetica in the same size.
/// </remarks>
internal static class TextBoxAppearance
{
    /// <summary>Returns the annotation rectangle of a box: half of the border is outside of the box.</summary>
    /// <param name="box">The box.</param>
    /// <param name="borderWidth">The width of the visible border, 0 for none.</param>
    /// <returns>The rectangle; <see cref="BoxOf"/> is the way back.</returns>
    public static RectD AnnotationRect(RectD box, double borderWidth) => box.Normalize().Inflate(Math.Max(0, borderWidth) / 2);

    /// <summary>Returns the box of an annotation rectangle written with <see cref="AnnotationRect"/>.</summary>
    /// <param name="rect">The annotation rectangle.</param>
    /// <param name="borderWidth">The width of the visible border, 0 for none.</param>
    /// <returns>The box.</returns>
    public static RectD BoxOf(RectD rect, double borderWidth)
    {
        // Another program may have made the annotation smaller than its border.
        var r = rect.Normalize();
        var half = Math.Min(Math.Max(0, borderWidth), Math.Min(r.Width, r.Height)) / 2;
        return RectD.FromLTRB(r.Left + half, r.Top + half, r.Right - half, r.Bottom - half);
    }

    /// <summary>Builds the appearance.</summary>
    /// <param name="box">The box (page points, y up), without the outer half of the border.</param>
    /// <param name="text">The text.</param>
    /// <param name="layout">How the text is set.</param>
    /// <param name="textColor">The text colour.</param>
    /// <param name="background">The fill, or <see langword="null"/>.</param>
    /// <param name="borderWidth">The border width, 0 for none.</param>
    /// <param name="borderColor">The border colour.</param>
    /// <param name="borderDash">The dash pattern in multiples of the border width, or <see langword="null"/>.</param>
    /// <returns>The appearance, or <see langword="null"/> when no installed font can show the text.</returns>
    public static FreeTextAppearance? Build(RectD box, string? text, AnnotationTextLayout layout, ColorRgba textColor, ColorRgba? background, double borderWidth, ColorRgba borderColor, IReadOnlyList<double>? borderDash)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var r = box.Normalize();
        var alphas = new SortedSet<byte>();
        var s = new StringBuilder("/Tx BMC q\n");
        var edges = string.Create(CultureInfo.InvariantCulture, $"{Num(r.Left)} {Num(r.Top)} {Num(r.Width)} {Num(r.Height)} re ");
        if (background is { A: > 0 } fill)
        {
            s.Append("q ").Append(Opacity(fill, alphas)).Append(AppearanceStreams.Color(fill, "rg")).Append(edges).Append("f Q\n");
        }

        if (borderWidth > 0 && borderColor.A > 0)
        {
            s.Append("q ").Append(Opacity(borderColor, alphas)).Append(AppearanceStreams.Color(borderColor, "RG")).Append(Num(borderWidth)).Append(" w 1 j 1 J ");
            if (borderDash is { Count: > 0 })
            {
                s.Append('[').AppendJoin(' ', borderDash.Select(d => Num(Math.Max(0.01, d) * borderWidth))).Append("] 0 d ");
            }

            s.Append(edges).Append("S Q\n");
        }

        // The text has a frame of its own, y up from its lower left corner; a clockwise turn is negative there.
        var (width, height) = layout.RotationDegrees % 180 == 0 ? (r.Width, r.Height) : (r.Height, r.Width);
        var (cos, sin) = layout.RotationDegrees switch { 90 => (0, 1), 180 => (-1, 0), 270 => (0, -1), _ => (1, 0) };
        var x = r.Center.X - (((cos * width) + (sin * height)) / 2);
        var y = r.Center.Y - (((cos * height) - (sin * width)) / 2);
        s.Append("q ").Append(Opacity(textColor, alphas)).Append(cos).Append(' ').Append(-sin).Append(' ').Append(sin).Append(' ').Append(cos).Append(' ')
            .Append(Num(x)).Append(' ').Append(Num(y)).Append(" cm 0 0 ").Append(Num(width)).Append(' ').Append(Num(height)).Append(" re W n\n");

        text = (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var start = s.Length;
        s.Append(AppearanceStreams.Color(textColor, "rg")).Append('\n');
        string? font = null;
        var differences = new List<(int Code, string GlyphName)>();
        if (textColor.A > 0 && !DrawOutlines(s, text, layout, width, height))
        {
            s.Length = start;
            if (!DrawHelvetica(s, text, layout, textColor, width, height, differences))
            {
                return null;
            }

            font = AppearanceStreams.FontResourceName;
        }

        s.Append("Q Q EMC");
        return new FreeTextAppearance(s.ToString(), font, differences, layout.FontSize) { Alphas = [.. alphas] };
    }

    private static string Num(double value) => AppearanceStreams.Num(value);

    private static string Opacity(ColorRgba color, SortedSet<byte> alphas)
    {
        if (color.A == 255)
        {
            return string.Empty;
        }

        alphas.Add(color.A);
        return $"/{AppearanceStreams.OpacityResourceName(color.A)} gs ";
    }

    private static bool DrawOutlines(StringBuilder s, string text, AnnotationTextLayout layout, double width, double height)
    {
        using var outlines = TextOutlines.Create(layout.FontFamily, layout.FontSize);
        return outlines is not null
            && outlines.DrawWrapped(s, text, layout.Padding, height - layout.Padding, width - (2 * layout.Padding), 0, layout.Alignment);
    }

    private static bool DrawHelvetica(StringBuilder s, string text, AnnotationTextLayout layout, ColorRgba color, double width, double height, List<(int Code, string GlyphName)> differences)
    {
        var size = layout.FontSize;
        var available = Math.Max(1, width - (2 * layout.Padding));
        var lines = text.Split('\n');
        if (!AppearanceStreams.CanUseHelvetica(lines))
        {
            return false;
        }

        var codes = new Dictionary<char, int>();
        s.Append("BT /").Append(AppearanceStreams.FontResourceName).Append(' ').Append(Num(size)).Append(" Tf ").Append(AppearanceStreams.Color(color, "rg"));
        var baseline = height - layout.Padding - (size * 0.8);
        foreach (var line in AppearanceStreams.Wrap(lines, size, available))
        {
            if (baseline < -size)
            {
                break; // below the box
            }

            var used = line.TrimEnd(' ').Sum(AppearanceStreams.HelveticaWidth) * size / 1000;
            var left = layout.Padding + (layout.Alignment switch
            {
                AnnotationTextAlignment.Center => (available - used) / 2,
                AnnotationTextAlignment.Right => available - used,
                _ => 0,
            });
            s.Append("1 0 0 1 ").Append(Num(left)).Append(' ').Append(Num(baseline)).Append(" Tm <").Append(AppearanceStreams.Encode(line, codes, differences)).Append("> Tj\n");
            baseline -= size * AppearanceStreams.Leading;
        }

        s.Append("ET\n");
        return true;
    }
}
