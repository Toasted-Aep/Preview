using System.Globalization;
using System.Numerics;
using System.Text;
using PreviewClone.Core.Abstractions.Annotations;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;

namespace PreviewClone.Pdf.Engine;

/// <summary>
/// Draws text as filled glyph outlines in a content stream. DirectWrite lays the text out as it does on the canvas (shaping,
/// marks, right-to-left runs, line breaks, the system's font fallback), and the result needs no font in the PDF: every viewer
/// shows the same shapes. Colour glyphs (emoji) are drawn with their plain outline.
/// </summary>
/// <remarks>
/// A text is drawn completely or not at all: when no installed font has one of its characters, or the outlines would become
/// unreasonably large, the caller is told so and writes no appearance rather than one that shows something else.
/// </remarks>
internal sealed class TextOutlines : IDisposable
{
    /// <summary>
    /// How much text is laid out at a time (UTF-16 units). DirectWrite looks for a fallback font in a time that grows with the
    /// square of the text (20,000 Chinese characters take several seconds), and this runs on the one PDFium thread.
    /// </summary>
    private const int PieceLength = 1_000;

    /// <summary>
    /// The most characters the outlines of one appearance may take in the content stream, before it is compressed. An A4 page
    /// full of Chinese at 12 points takes less than half of it.
    /// </summary>
    public const int MaxContentLength = 8 * 1024 * 1024;

    /// <summary>The units per em of the written coordinates: as fine as a Type 1 font, and short as numbers.</summary>
    private const float UnitsPerEm = 1000;

    private readonly IDWriteFactory _factory;
    private readonly IDWriteTextFormat _format;
    private readonly float _size;

    private TextOutlines(IDWriteFactory factory, IDWriteTextFormat format, float size)
    {
        _factory = factory;
        _format = format;
        _size = size;
    }

    /// <summary>Creates an instance for one font and size.</summary>
    /// <param name="fontFamily">The font family; characters it lacks come from the fonts Windows substitutes.</param>
    /// <param name="size">The font size (points).</param>
    /// <returns>The instance, or <see langword="null"/> when DirectWrite cannot be used or the size is out of its range.</returns>
    public static TextOutlines? Create(string fontFamily, double size)
    {
        ArgumentException.ThrowIfNullOrEmpty(fontFamily);
        if (!(size is > 0 and <= 10_000))
        {
            return null;
        }

        IDWriteFactory? factory = null;
        try
        {
            factory = DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
            var format = factory.CreateTextFormat(fontFamily, null!, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, (float)size, string.Empty);
            format.WordWrapping = WordWrapping.NoWrap;
            return new TextOutlines(factory, format, (float)size);
        }
        catch (SharpGenException)
        {
            factory?.Dispose();
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _format.Dispose();
        _factory.Dispose();
    }

    /// <summary>Draws text that wraps at a width, with the line heights of its fonts (a text box).</summary>
    /// <param name="content">The content stream the paths are appended to; the fill colour is set already.</param>
    /// <param name="text">The text (line breaks start new lines). Lines below <paramref name="bottom"/> cost nothing.</param>
    /// <param name="left">The left edge (points).</param>
    /// <param name="top">The upper edge (points, y up).</param>
    /// <param name="width">The width at which lines wrap; a word that is wider is broken inside.</param>
    /// <param name="bottom">The lower edge of what is visible.</param>
    /// <param name="alignment">The horizontal alignment (justified text is drawn left aligned, like on the canvas).</param>
    /// <returns>Whether everything that is visible was drawn; otherwise the content must not be used.</returns>
    public bool DrawWrapped(StringBuilder content, string text, double left, double top, double width, double bottom, AnnotationTextAlignment alignment = AnnotationTextAlignment.Left)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            for (var start = 0; start < text.Length && top > bottom;)
            {
                var length = GetPieceLength(text, start);
                using var layout = _factory.CreateTextLayout(text.Substring(start, length), _format, (float)Math.Max(1, width), 1);
                layout.WordWrapping = WordWrapping.Wrap;
                layout.TextAlignment = alignment switch
                {
                    AnnotationTextAlignment.Center => TextAlignment.Center,
                    AnnotationTextAlignment.Right => TextAlignment.Trailing,
                    _ => TextAlignment.Leading,
                };
                var lines = layout.LineMetrics;
                var count = lines.Length;
                if (start + length < text.Length)
                {
                    // Where the last line ends depends on the text after this piece, so the next piece starts with it.
                    count--;
                    length = lines.Take(count).Sum(l => (int)l.Length);
                    if (length == 0)
                    {
                        return false; // Hundreds of characters without any width.
                    }
                }

                var height = lines.Take(count).Sum(l => l.Height);
                if (!Draw(content, layout, left, top, height, bottom))
                {
                    return false;
                }

                start += length;
                top -= height;
            }

            return true;
        }
        catch (SharpGenException)
        {
            return false;
        }
    }

    /// <summary>Draws one line that does not wrap (a line of a form value).</summary>
    /// <param name="content">The content stream the paths are appended to; the fill colour is set already.</param>
    /// <param name="text">The text, without line breaks.</param>
    /// <param name="left">The left edge (points).</param>
    /// <param name="baseline">The baseline (points, y up).</param>
    /// <param name="right">The right edge of what is visible.</param>
    /// <returns>Whether everything that is visible was drawn; otherwise the content must not be used.</returns>
    public bool DrawLine(StringBuilder content, string text, double left, double baseline, double right)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(text);
        var length = GetPieceLength(text, 0);
        return DrawAt(content, text[..length], baseline, width => length == text.Length || left + width > right + _size ? left : null);
    }

    /// <summary>Draws text centred on a point (the character of a comb cell).</summary>
    /// <param name="content">The content stream the paths are appended to; the fill colour is set already.</param>
    /// <param name="text">The text.</param>
    /// <param name="center">The horizontal centre (points).</param>
    /// <param name="baseline">The baseline (points, y up).</param>
    /// <returns>Whether it was drawn; otherwise the content must not be used.</returns>
    public bool DrawCentered(StringBuilder content, string text, double center, double baseline)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(text);
        return text.Length <= PieceLength && DrawAt(content, text, baseline, width => center - (width / 2));
    }

    /// <summary>Draws a line on a baseline.</summary>
    /// <param name="content">The content stream.</param>
    /// <param name="text">The text.</param>
    /// <param name="baseline">The baseline (points, y up).</param>
    /// <param name="left">Returns the left edge for the width of the text, or <see langword="null"/> when it cannot be drawn.</param>
    private bool DrawAt(StringBuilder content, string text, double baseline, Func<double, double?> left)
    {
        if (text.Length == 0)
        {
            return true;
        }

        try
        {
            using var layout = _factory.CreateTextLayout(text, _format, 1, 1);
            return left(layout.Metrics.WidthIncludingTrailingWhitespace) is { } x
                && Draw(content, layout, x, baseline + layout.LineMetrics[0].Baseline, float.PositiveInfinity, double.NegativeInfinity);
        }
        catch (SharpGenException)
        {
            return false;
        }
    }

    private static bool Draw(StringBuilder content, IDWriteTextLayout layout, double left, double top, float height, double bottom)
    {
        // An accent or a tall letter may reach up from the first line that is cut off.
        var margin = 2 * layout.FontSize;
        using var renderer = new Renderer(content, left, top, Math.Min(height, top - bottom + margin));
        layout.Draw(IntPtr.Zero, renderer, 0, 0);
        return !renderer.HasFailed;
    }

    /// <summary>Returns the length of the piece that starts somewhere in a text; it never ends inside a surrogate pair.</summary>
    private static int GetPieceLength(string text, int start)
        => text.Length - start <= PieceLength ? text.Length - start
            : char.IsLowSurrogate(text[start + PieceLength]) ? PieceLength - 1 : PieceLength;

    /// <summary>
    /// Returns whether a reader expects to see something for a character: not for spaces, controls, formatting characters and
    /// the letters and marks that Unicode defines as blank (Hangul fillers, variation selectors, the empty Braille cell ...).
    /// </summary>
    private static bool IsVisible(Rune rune)
        => Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator
               or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
           && rune.Value is not (0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F) or 0x2800 or 0x3164
               or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or (>= 0xE0100 and <= 0xE01EF));

    /// <summary>Receives the glyph runs of a layout and writes each of them as one path.</summary>
    /// <param name="content">The content stream.</param>
    /// <param name="left">The left edge of the layout (points).</param>
    /// <param name="top">The upper edge of the layout (points, y up).</param>
    /// <param name="height">The height of the lines to draw; runs with a baseline below them are left out.</param>
    private sealed class Renderer(StringBuilder content, double left, double top, double height) : TextRendererBase
    {
        /// <summary>Gets a value indicating whether something cannot be drawn. Exceptions must not leave a callback.</summary>
        public bool HasFailed { get; private set; }

        /// <summary>The baselines are not moved to whole units: these are points on paper, not pixels.</summary>
        /// <returns><see langword="true"/>.</returns>
        public override RawBool IsPixelSnappingDisabled(IntPtr clientDrawingContext) => true;

        public override unsafe void DrawGlyphRun(IntPtr clientDrawingContext, float baselineOriginX, float baselineOriginY, MeasuringMode measuringMode, GlyphRun glyphRun, GlyphRunDescription glyphRunDescription, IUnknown clientDrawingEffect)
        {
            using var face = glyphRun.FontFace; // a reference of its own for every run
            if (HasFailed || baselineOriginY >= height)
            {
                return;
            }

            var run = glyphRunDescription.Text ?? string.Empty;
            if (glyphRun.Indices is not { Length: > 0 } glyphs || face is null)
            {
                HasFailed = run.EnumerateRunes().Any(IsVisible);
                return;
            }

            if (!ShowsAllCharacters(face, run, new ReadOnlySpan<ushort>((void*)glyphRunDescription.ClusterMap, run.Length), glyphs))
            {
                HasFailed = true;
                return;
            }

            // DirectWrite measures from the baseline origin, which is the right end of a right-to-left run.
            var toUnits = UnitsPerEm / glyphRun.FontEmSize;
            var advances = glyphRun.Advances?.Select(a => a * toUnits).ToArray();
            var offsets = glyphRun.Offsets?.Select(o => new GlyphOffset { AdvanceOffset = o.AdvanceOffset * toUnits, AscenderOffset = o.AscenderOffset * toUnits }).ToArray();
            var scale = Scale(glyphRun.FontEmSize / UnitsPerEm);
            content.Append("q ").Append(scale).Append(" 0 0 ").Append(scale).Append(' ')
                .Append(AppearanceStreams.Num(left + baselineOriginX)).Append(' ').Append(AppearanceStreams.Num(top - baselineOriginY)).Append(" cm\n");

            // One fill for the run: the joints of connected letters are painted once.
            using var path = new PathWriter(content);
            face.GetGlyphRunOutline(UnitsPerEm, glyphs, advances, offsets, glyphRun.IsSideways, glyphRun.BidiLevel % 2 != 0, path);
            content.Append(path.Mode == FillMode.Alternate ? "f* Q\n" : "f Q\n");
            HasFailed = content.Length > MaxContentLength;
        }

        public override void DrawUnderline(IntPtr clientDrawingContext, float baselineOriginX, float baselineOriginY, ref Underline underline, IUnknown clientDrawingEffect)
        {
            // Not used by a layout without formatting.
        }

        public override void DrawStrikethrough(IntPtr clientDrawingContext, float baselineOriginX, float baselineOriginY, ref Strikethrough strikethrough, IUnknown clientDrawingEffect)
        {
            // Not used by a layout without formatting.
        }

        public override void DrawInlineObject(IntPtr clientDrawingContext, float originX, float originY, IDWriteInlineObject inlineObject, RawBool isSideways, RawBool isRightToLeft, IUnknown clientDrawingEffect)
        {
            // Not used by a layout without formatting.
        }

        /// <summary>
        /// Returns whether every visible character has a glyph with an outline. Glyph 0 stands for a character no font has, and
        /// a glyph can be empty when its font only holds pictures.
        /// </summary>
        private static bool ShowsAllCharacters(IDWriteFontFace face, string text, ReadOnlySpan<ushort> clusterMap, ushort[] glyphs)
        {
            var hasOutline = new Dictionary<ushort, bool>();
            for (int start = 0, end; start < text.Length; start = end)
            {
                end = start + 1;
                while (end < text.Length && clusterMap[end] == clusterMap[start])
                {
                    end++;
                }

                var cluster = glyphs.AsSpan(clusterMap[start]..(end < text.Length ? Math.Max(clusterMap[start], clusterMap[end]) : glyphs.Length));
                var isVisible = false;
                foreach (var rune in text.AsSpan(start, end - start).EnumerateRunes())
                {
                    isVisible |= IsVisible(rune);
                }

                var isDrawn = false;
                foreach (var glyph in cluster)
                {
                    if (!hasOutline.TryGetValue(glyph, out var drawn))
                    {
                        using var probe = new PathWriter(null);
                        face.GetGlyphRunOutline(UnitsPerEm, [glyph], [0f], [default], false, false, probe);
                        hasOutline[glyph] = drawn = probe.HasFigures;
                    }

                    if (glyph == 0 && (isVisible || drawn))
                    {
                        return false;
                    }

                    isDrawn |= drawn;
                }

                if (isVisible && !isDrawn)
                {
                    return false;
                }
            }

            return true;
        }

        private static string Scale(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);
    }

    /// <summary>Writes the figures DirectWrite reports as path operators (y up), or only notes that there are any.</summary>
    private sealed class PathWriter(StringBuilder? content) : CallbackBase, ID2D1SimplifiedGeometrySink
    {
        /// <summary>Gets a value indicating whether there was a figure.</summary>
        public bool HasFigures { get; private set; }

        /// <summary>Gets the rule the path is filled with.</summary>
        public FillMode Mode { get; private set; } = FillMode.Winding;

        /// <summary>A run can be longer than what fits the limit; the caller sees the length and gives the text up.</summary>
        private StringBuilder? Target => content is { Length: <= MaxContentLength } ? content : null;

        public void SetFillMode(FillMode fillMode) => Mode = fillMode;

        public void SetSegmentFlags(PathSegment vertexFlags)
        {
            // Only matters for strokes.
        }

        public void BeginFigure(Vector2 startPoint, FigureBegin figureBegin)
        {
            HasFigures = true;
            if (Target is { } s)
            {
                Point(s, startPoint).Append("m\n");
            }
        }

        public void AddLines(Vector2[] ointsRef)
        {
            if (Target is { } s)
            {
                foreach (var point in ointsRef)
                {
                    Point(s, point).Append("l\n");
                }
            }
        }

        public void AddBeziers(BezierSegment[] beziers)
        {
            if (Target is { } s)
            {
                foreach (var bezier in beziers)
                {
                    Point(Point(Point(s, bezier.Point1), bezier.Point2), bezier.Point3).Append("c\n");
                }
            }
        }

        public void EndFigure(FigureEnd figureEnd) => Target?.Append("h\n");

        public void Close()
        {
            // The caller fills the path.
        }

        private static StringBuilder Point(StringBuilder s, Vector2 point)
            => s.Append(CultureInfo.InvariantCulture, $"{(long)MathF.Round(point.X)} {(long)MathF.Round(-point.Y)} ");
    }
}
