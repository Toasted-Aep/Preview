using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Vision;

/// <summary>
/// Pure geometry for Live Text (M3-DESIGN §1): maps OCR quads from source pixels to PDF page points or image pixels through
/// the M1 coordinate model (<see cref="PdfPageGeometry.DisplayToPage"/>, <see cref="ImagePixelTransforms"/>), sorts lines
/// into reading order, and hit-tests / selects words over quads.
/// </summary>
public static class OcrGeometry
{
    /// <summary>
    /// Returns the transform from pixels of a full-page render (display orientation, <c>/Rotate</c> applied, the effective
    /// box scaled to <paramref name="pixelWidth"/> × <paramref name="pixelHeight"/>) to PDF user space points.
    /// </summary>
    /// <param name="page">The page geometry.</param>
    /// <param name="pixelWidth">The render width in pixels.</param>
    /// <param name="pixelHeight">The render height in pixels.</param>
    /// <returns>The transform.</returns>
    public static Matrix2D PagePixelsToPoints(PdfPageGeometry page, int pixelWidth, int pixelHeight)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelHeight);
        var display = page.DisplaySizePoints;
        if (display.IsEmpty)
        {
            throw new ArgumentException("The page has an empty effective box.", nameof(page));
        }

        return Matrix2D.CreateScale(display.Width / pixelWidth, display.Height / pixelHeight) * page.DisplayToPage;
    }

    /// <summary>Returns the inverse of <see cref="PagePixelsToPoints"/> (PDF points → render pixels).</summary>
    /// <param name="page">The page geometry.</param>
    /// <param name="pixelWidth">The render width in pixels.</param>
    /// <param name="pixelHeight">The render height in pixels.</param>
    /// <returns>The transform.</returns>
    public static Matrix2D PagePointsToPixels(PdfPageGeometry page, int pixelWidth, int pixelHeight)
        => PagePixelsToPoints(page, pixelWidth, pixelHeight).Invert();

    /// <summary>Returns a copy of <paramref name="result"/> with every word and line quad transformed (text and order kept).</summary>
    /// <param name="result">The OCR result.</param>
    /// <param name="transform">The transform.</param>
    /// <returns>The transformed lines.</returns>
    public static IReadOnlyList<OcrLine> TransformLines(IReadOnlyList<OcrLine> result, Matrix2D transform)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Select(l => l with
        {
            Quad = l.Quad.Transform(transform),
            Words = l.Words.Select(w => w with { Quad = w.Quad.Transform(transform) }).ToArray(),
        }).ToArray();
    }

    /// <summary>
    /// Builds the PDF text layer of a scanned page from OCR run on a full-page render: lines are sorted into reading order in
    /// pixel space, then mapped to PDF page points.
    /// </summary>
    /// <param name="result">The OCR result (render pixels).</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="page">The page geometry.</param>
    /// <param name="pixelWidth">The render width.</param>
    /// <param name="pixelHeight">The render height.</param>
    /// <returns>The layer in <see cref="CoordinateSpaceKind.PdfPagePoints"/>.</returns>
    public static TextLayer ToPdfTextLayer(OcrResult result, int pageIndex, PdfPageGeometry page, int pixelWidth, int pixelHeight)
    {
        ArgumentNullException.ThrowIfNull(result);
        var lines = TransformLines(SortReadingOrder(result.Lines), PagePixelsToPoints(page, pixelWidth, pixelHeight));
        return new TextLayer(pageIndex, CoordinateSpaceKind.PdfPagePoints, lines, TextLayerSource.Ocr, result.LanguageTag, result.Tier);
    }

    /// <summary>
    /// Builds the text layer of an image frame from OCR run on a (possibly downscaled) copy of size
    /// <paramref name="sourceWidth"/> × <paramref name="sourceHeight"/>: lines sorted into reading order, quads scaled to the
    /// frame's pixel grid with <see cref="ImagePixelTransforms.Resize"/>.
    /// </summary>
    /// <param name="result">The OCR result (source pixels).</param>
    /// <param name="frameIndex">The frame index.</param>
    /// <param name="sourceWidth">The OCR input width.</param>
    /// <param name="sourceHeight">The OCR input height.</param>
    /// <param name="imageWidth">The frame width (EXIF-normalised pixels).</param>
    /// <param name="imageHeight">The frame height.</param>
    /// <returns>The layer in <see cref="CoordinateSpaceKind.ImagePixels"/>.</returns>
    public static TextLayer ToImageTextLayer(OcrResult result, int frameIndex, int sourceWidth, int sourceHeight, int imageWidth, int imageHeight)
    {
        ArgumentNullException.ThrowIfNull(result);
        var transform = ImagePixelTransforms.Resize(sourceWidth, sourceHeight, imageWidth, imageHeight);
        var lines = TransformLines(SortReadingOrder(result.Lines), transform);
        return new TextLayer(frameIndex, CoordinateSpaceKind.ImagePixels, lines, TextLayerSource.Ocr, result.LanguageTag, result.Tier);
    }

    /// <summary>
    /// Sorts lines into reading order in a <b>y-down</b> space (pixels): the lines are deskewed by their median angle, then a
    /// recursive X–Y cut splits the page at vertical whitespace gaps wider than one median line height (columns, read left to
    /// right) and otherwise at horizontal gaps (bands, read top to bottom, consecutive bands sharing a column gap merged into
    /// one multi-column block so columns below a full-width title still read column by column); lines that cannot be
    /// separated are grouped into rows (vertical overlap ≥ half the smaller height) read left to right. Deterministic.
    /// </summary>
    /// <param name="lines">The lines.</param>
    /// <returns>The lines in reading order.</returns>
    public static IReadOnlyList<OcrLine> SortReadingOrder(IReadOnlyList<OcrLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (lines.Count <= 1)
        {
            return lines.ToArray();
        }

        var angles = lines.Select(l => l.Quad.AngleDegrees).Order().ToArray();
        var median = angles[angles.Length / 2];
        var deskew = Matrix2D.CreateRotation(-median);
        var boxes = lines.Select((l, i) => new Box(i, l.Quad.Transform(deskew).Bounds)).ToList();
        var heights = boxes.Select(b => b.Rect.Height).Order().ToArray();
        var lineHeight = Math.Max(heights[heights.Length / 2], 1e-9);
        var order = new List<int>(lines.Count);
        Cut(boxes, lineHeight, order);
        return order.Select(i => lines[i]).ToArray();
    }

    /// <summary>Returns the word under <paramref name="point"/> (document space), or <see langword="null"/>.</summary>
    /// <param name="layer">The text layer.</param>
    /// <param name="point">The point in the layer's space.</param>
    /// <param name="tolerance">Extra distance around word quads that still hits.</param>
    /// <returns>The word position.</returns>
    public static TextPosition? HitTest(TextLayer layer, PointD point, double tolerance = 0)
    {
        ArgumentNullException.ThrowIfNull(layer);
        for (var l = 0; l < layer.Lines.Count; l++)
        {
            var line = layer.Lines[l];
            if (!line.Quad.Contains(point, tolerance + (line.Quad.Height / 2)))
            {
                continue;
            }

            for (var w = 0; w < line.Words.Count; w++)
            {
                if (line.Words[w].Quad.Contains(point, tolerance))
                {
                    return new TextPosition(l, w);
                }
            }
        }

        return null;
    }

    /// <summary>Returns whether <paramref name="point"/> is over recognised text (I-beam cursor).</summary>
    /// <param name="layer">The text layer.</param>
    /// <param name="point">The point in the layer's space.</param>
    /// <param name="tolerance">Extra distance around line quads that still hits.</param>
    /// <returns><see langword="true"/> when over a line.</returns>
    public static bool IsOverText(TextLayer layer, PointD point, double tolerance = 0)
    {
        ArgumentNullException.ThrowIfNull(layer);
        return layer.Lines.Any(l => l.Quad.Contains(point, tolerance));
    }

    /// <summary>Returns the word nearest to <paramref name="point"/> (drag selection beyond the text), or <see langword="null"/> when the layer is empty.</summary>
    /// <param name="layer">The text layer.</param>
    /// <param name="point">The point in the layer's space.</param>
    /// <returns>The nearest word.</returns>
    public static TextPosition? Nearest(TextLayer layer, PointD point)
    {
        ArgumentNullException.ThrowIfNull(layer);
        TextPosition? best = null;
        var bestDistance = double.PositiveInfinity;
        for (var l = 0; l < layer.Lines.Count; l++)
        {
            var words = layer.Lines[l].Words;
            for (var w = 0; w < words.Count; w++)
            {
                var d = words[w].Quad.DistanceTo(point);
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = new TextPosition(l, w);
                }
            }
        }

        return best;
    }

    /// <summary>Returns the words between a drag's anchor and focus points (each snapped to the nearest word).</summary>
    /// <param name="layer">The text layer.</param>
    /// <param name="anchor">Where the drag started (layer space).</param>
    /// <param name="focus">Where the pointer is now (layer space).</param>
    /// <returns>The range, or <see langword="null"/> when the layer is empty.</returns>
    public static TextRange? Select(TextLayer layer, PointD anchor, PointD focus)
    {
        var a = HitTest(layer, anchor) ?? Nearest(layer, anchor);
        var b = HitTest(layer, focus) ?? Nearest(layer, focus);
        return a is { } start && b is { } end ? new TextRange(start, end) : null;
    }

    /// <summary>Returns the range covering every word (Ctrl+A on an image), or <see langword="null"/> when empty.</summary>
    /// <param name="layer">The text layer.</param>
    /// <returns>The range.</returns>
    public static TextRange? SelectAll(TextLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        return layer.IsEmpty ? null : new TextRange(new TextPosition(0, 0), new TextPosition(layer.Lines.Count - 1, layer.Lines[^1].Words.Count - 1));
    }

    /// <summary>
    /// Returns <paramref name="layer"/> without the words whose bounds intersect any of <paramref name="boxes"/> (same
    /// coordinate space; used for staged redaction boxes): a line keeps its remaining words, a line left empty is dropped.
    /// </summary>
    /// <param name="layer">The text layer.</param>
    /// <param name="boxes">The boxes.</param>
    /// <returns>The filtered layer, or the same instance when no word is covered.</returns>
    public static TextLayer RemoveWordsIn(TextLayer layer, IReadOnlyList<RectD> boxes)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(boxes);
        if (boxes.Count == 0)
        {
            return layer;
        }

        var changed = false;
        var lines = new List<OcrLine>(layer.Lines.Count);
        foreach (var line in layer.Lines)
        {
            var words = line.Words.Where(w => !boxes.Any(b => w.Quad.Bounds.Normalize().IntersectsWith(b))).ToArray();
            if (words.Length == line.Words.Count)
            {
                lines.Add(line);
                continue;
            }

            changed = true;
            if (words.Length > 0)
            {
                var hull = RectD.BoundingBox(words.SelectMany(w => new[] { w.Quad.TopLeft, w.Quad.TopRight, w.Quad.BottomRight, w.Quad.BottomLeft }));
                lines.Add(new OcrLine(string.Join(' ', words.Select(w => w.Text)), words, QuadD.FromRect(hull), line.Angle));
            }
        }

        return changed ? layer with { Lines = lines } : layer;
    }

    /// <summary>Returns the selected text: words joined by spaces within a line, lines joined by <c>\n</c> (Ctrl+C).</summary>
    /// <param name="layer">The text layer.</param>
    /// <param name="range">The range (clamped to the layer).</param>
    /// <returns>The text.</returns>
    public static string GetText(TextLayer layer, TextRange range)
    {
        ArgumentNullException.ThrowIfNull(layer);
        var parts = new List<string>();
        foreach (var (line, first, last) in EnumerateLines(layer, range))
        {
            var words = line.Words;
            parts.Add(first == 0 && last == words.Count - 1
                ? line.Text
                : string.Join(' ', Enumerable.Range(first, last - first + 1).Select(i => words[i].Text)));
        }

        return string.Join('\n', parts);
    }

    /// <summary>Returns one highlight quad per selected line (from the first to the last selected word of that line).</summary>
    /// <param name="layer">The text layer.</param>
    /// <param name="range">The range (clamped to the layer).</param>
    /// <returns>The quads in layer space.</returns>
    public static IReadOnlyList<QuadD> GetSelectionQuads(TextLayer layer, TextRange range)
    {
        ArgumentNullException.ThrowIfNull(layer);
        var quads = new List<QuadD>();
        foreach (var (line, first, last) in EnumerateLines(layer, range))
        {
            var a = line.Words[first].Quad;
            var b = line.Words[last].Quad;
            quads.Add(new QuadD(a.TopLeft, b.TopRight, b.BottomRight, a.BottomLeft));
        }

        return quads;
    }

    /// <summary>Maps layer-space quads to screen pixels with a coordinate mapper (PDF or image).</summary>
    /// <param name="quads">The quads.</param>
    /// <param name="mapper">The mapper of the page/frame.</param>
    /// <returns>The screen quads.</returns>
    public static IReadOnlyList<QuadD> ToScreen(IReadOnlyList<QuadD> quads, IDocumentCoordinateMapper mapper)
    {
        ArgumentNullException.ThrowIfNull(quads);
        ArgumentNullException.ThrowIfNull(mapper);
        var m = mapper.DocumentToScreen;
        return quads.Select(q => q.Transform(m)).ToArray();
    }

    private static IEnumerable<(OcrLine Line, int First, int Last)> EnumerateLines(TextLayer layer, TextRange range)
    {
        if (layer.IsEmpty)
        {
            yield break;
        }

        var startLine = Math.Clamp(range.Start.Line, 0, layer.Lines.Count - 1);
        var endLine = Math.Clamp(range.End.Line, 0, layer.Lines.Count - 1);
        for (var l = startLine; l <= endLine; l++)
        {
            var line = layer.Lines[l];
            var first = l == range.Start.Line ? Math.Clamp(range.Start.Word, 0, line.Words.Count - 1) : 0;
            var last = l == range.End.Line ? Math.Clamp(range.End.Word, 0, line.Words.Count - 1) : line.Words.Count - 1;
            if (first <= last)
            {
                yield return (line, first, last);
            }
        }
    }

    private static void Cut(List<Box> boxes, double lineHeight, List<int> order)
    {
        if (boxes.Count == 1)
        {
            order.Add(boxes[0].Index);
            return;
        }

        if (TrySplit(boxes, Left, Right, lineHeight, out var columns))
        {
            foreach (var group in columns)
            {
                Cut(group, lineHeight, order);
            }

            return;
        }

        if (TrySplit(boxes, b => b.Rect.Top, b => b.Rect.Bottom, 0, out var bands))
        {
            // Consecutive bands that share a column gap form one multi-column block (read column by column); a band that
            // spans the gap (a title) stays on its own. The whole set is not column-splittable (tested above), so every
            // merged block is a strict subset and the recursion terminates.
            var i = 0;
            while (i < bands.Count)
            {
                var block = bands[i];
                var j = i + 1;
                while (j < bands.Count)
                {
                    var candidate = block.Concat(bands[j]).ToList();
                    if (!TrySplit(candidate, Left, Right, lineHeight, out _))
                    {
                        break;
                    }

                    block = candidate;
                    j++;
                }

                Cut(block, lineHeight, order);
                i = j;
            }

            return;
        }

        // Inseparable: group into rows by vertical overlap, read each row left to right.
        var sorted = boxes.OrderBy(b => b.Rect.Top).ThenBy(b => b.Rect.Left).ThenBy(b => b.Index).ToList();
        var rows = new List<List<Box>>();
        foreach (var box in sorted)
        {
            var row = rows.Count > 0 ? rows[^1] : null;
            if (row is not null)
            {
                var top = row.Min(b => b.Rect.Top);
                var bottom = row.Max(b => b.Rect.Bottom);
                var overlap = Math.Min(bottom, box.Rect.Bottom) - Math.Max(top, box.Rect.Top);
                if (overlap >= 0.5 * Math.Min(box.Rect.Height, bottom - top))
                {
                    row.Add(box);
                    continue;
                }
            }

            rows.Add([box]);
        }

        foreach (var row in rows)
        {
            order.AddRange(row.OrderBy(b => b.Rect.Left).ThenBy(b => b.Index).Select(b => b.Index));
        }
    }

    private static bool TrySplit(List<Box> boxes, Func<Box, double> start, Func<Box, double> end, double minGap, out List<List<Box>> groups)
    {
        groups = [];
        var sorted = boxes.OrderBy(start).ThenBy(b => b.Index).ToList();
        var current = new List<Box> { sorted[0] };
        var reach = end(sorted[0]);
        for (var i = 1; i < sorted.Count; i++)
        {
            var b = sorted[i];
            if (start(b) - reach > minGap)
            {
                groups.Add(current);
                current = [];
            }

            current.Add(b);
            reach = Math.Max(reach, end(b));
        }

        groups.Add(current);
        return groups.Count > 1;
    }

    private static double Left(Box b) => b.Rect.Left;

    private static double Right(Box b) => b.Rect.Right;

    private readonly record struct Box(int Index, RectD Rect);
}
