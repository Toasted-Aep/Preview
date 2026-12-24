using System.Text.RegularExpressions;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Vision.Imaging;

namespace PreviewClone.Vision.Forms;

/// <summary>
/// The deterministic flat-form heuristic (M3-DESIGN §2): Sauvola binarisation → morphological horizontal/vertical line
/// extraction (run-length opening, structuring element ≈ 1/40 page width) → line clusters. A lone horizontal line ≥ 0.6 in is an
/// underline Text field (the area above it); clusters of lines form boxes: a single small square → Checkbox, a single row of evenly
/// divided small cells → Comb, other boxes → Text; grids with ≥ 2 rows and ≥ 2 columns are tables and never become fields. Hollow
/// square ink components (0.12–0.3 in) are checkboxes. Fields overlapping existing text or widgets, or with content inside, are
/// discarded; labels are the nearest text to the left/above (right for checkboxes).
/// </summary>
public sealed partial class FlatFormDetector
{
    private const double SauvolaK = 0.2;
    private const double SauvolaR = 128;

    /// <summary>Detects fields on a rendered page.</summary>
    /// <param name="page">The page raster (150–200 DPI recommended; any pixel format).</param>
    /// <param name="options">The raster DPI.</param>
    /// <param name="context">Existing text lines and widgets in page pixels.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The fields in reading order (page pixels).</returns>
    public IReadOnlyList<DetectedFormField> Detect(ImageFrameBuffer page, FormDetectOptions options, FormDetectionContext? context = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(options);
        context ??= FormDetectionContext.Empty;
        var w = page.Width;
        var h = page.Height;
        var dpi = (options.DpiX + options.DpiY) / 2;
        var ink = Binarize(PixelConverter.ToGray8(page), w, h, Math.Max(7, (int)Math.Round(dpi * 0.1)) | 1);
        ct.ThrowIfCancellationRequested();

        var lineLength = Math.Max((int)Math.Round(w / 40.0), (int)Math.Round(0.15 * options.DpiX));
        var vLineLength = Math.Max(8, (int)Math.Round(0.15 * options.DpiY));
        var horizontal = OpenRuns(ink, w, h, lineLength, horizontal: true);
        var vertical = OpenRuns(ink, w, h, vLineLength, horizontal: false);
        var hSegments = Components(horizontal, w, h).Where(r => r.Height <= Math.Max(4, dpi * 0.04)).ToList();
        var vSegments = Components(vertical, w, h).Where(r => r.Width <= Math.Max(4, dpi * 0.04)).ToList();
        ct.ThrowIfCancellationRequested();

        var candidates = new List<Candidate>();
        foreach (var cluster in Cluster(hSegments, vSegments, Math.Max(3, (int)(dpi * 0.02))))
        {
            ClassifyCluster(cluster, ink, w, h, options, candidates);
        }

        DetectCheckboxComponents(ink, w, h, options, candidates);
        ct.ThrowIfCancellationRequested();

        var fields = new List<DetectedFormField>();
        foreach (var c in Deduplicate(candidates))
        {
            if (OverlapsExisting(c, context))
            {
                continue;
            }

            var label = FindLabel(c, context.TextLines, dpi);
            var kind = c.Kind == DetectedFormFieldKind.Text && label is not null && SignatureLabel().IsMatch(label) ? DetectedFormFieldKind.Signature : c.Kind;
            fields.Add(new DetectedFormField(kind, c.Bounds, kind == DetectedFormFieldKind.Comb ? c.CombCells : 0, label, c.Confidence));
        }

        return OrderInRows(fields);
    }

    /// <summary>
    /// Reading (Tab and AutoFill) order: fields whose vertical extents overlap by at least half the shorter one share a row and
    /// are ordered left to right; rows go top to bottom. A pixel of jitter in a field's top never swaps two fields of one row.
    /// </summary>
    /// <param name="fields">The fields.</param>
    /// <returns>The ordered fields.</returns>
    internal static DetectedFormField[] OrderInRows(IEnumerable<DetectedFormField> fields)
    {
        var rows = new List<List<DetectedFormField>>();
        foreach (var field in fields.OrderBy(f => f.Bounds.Y + (f.Bounds.Height / 2)).ThenBy(f => f.Bounds.X))
        {
            var row = rows.Count > 0 ? rows[^1] : null;
            if (row is not null && row.Any(o => VerticalOverlap(o.Bounds, field.Bounds) >= 0.5 * Math.Min(o.Bounds.Height, field.Bounds.Height)))
            {
                row.Add(field);
            }
            else
            {
                rows.Add([field]);
            }
        }

        return rows.SelectMany(r => r.OrderBy(f => f.Bounds.X)).ToArray();

        static double VerticalOverlap(RectD a, RectD b) => Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
    }

    /// <summary>Sauvola binarisation with integral images: ink where gray &lt; m·(1 + k·(s/R − 1)).</summary>
    /// <param name="gray">The gray pixels.</param>
    /// <param name="w">The width.</param>
    /// <param name="h">The height.</param>
    /// <param name="window">The odd window size.</param>
    /// <returns>The ink mask.</returns>
    internal static bool[] Binarize(byte[] gray, int w, int h, int window)
    {
        var stride = w + 1;
        var sum = new long[stride * (h + 1)];
        var sq = new double[stride * (h + 1)];
        for (var y = 0; y < h; y++)
        {
            long rowSum = 0;
            double rowSq = 0;
            for (var x = 0; x < w; x++)
            {
                var v = gray[(y * w) + x];
                rowSum += v;
                rowSq += v * (double)v;
                sum[((y + 1) * stride) + x + 1] = sum[(y * stride) + x + 1] + rowSum;
                sq[((y + 1) * stride) + x + 1] = sq[(y * stride) + x + 1] + rowSq;
            }
        }

        var ink = new bool[w * h];
        var r = window / 2;
        Parallel.For(0, h, y =>
        {
            var y0 = Math.Max(0, y - r);
            var y1 = Math.Min(h, y + r + 1);
            for (var x = 0; x < w; x++)
            {
                var x0 = Math.Max(0, x - r);
                var x1 = Math.Min(w, x + r + 1);
                var n = (double)(x1 - x0) * (y1 - y0);
                var s = sum[(y1 * stride) + x1] - sum[(y0 * stride) + x1] - sum[(y1 * stride) + x0] + sum[(y0 * stride) + x0];
                var q = sq[(y1 * stride) + x1] - sq[(y0 * stride) + x1] - sq[(y1 * stride) + x0] + sq[(y0 * stride) + x0];
                var mean = s / n;
                var std = Math.Sqrt(Math.Max(0, (q / n) - (mean * mean)));
                var threshold = mean * (1 + (SauvolaK * ((std / SauvolaR) - 1)));
                var v = gray[(y * w) + x];
                ink[(y * w) + x] = v < threshold && v < 200;
            }
        });
        return ink;
    }

    /// <summary>Morphological opening with a 1 × <paramref name="length"/> line element (after bridging 1–2 px gaps): keeps runs
    /// of ink at least <paramref name="length"/> long.</summary>
    /// <param name="ink">The ink mask.</param>
    /// <param name="w">The width.</param>
    /// <param name="h">The height.</param>
    /// <param name="length">The minimum run length.</param>
    /// <param name="horizontal">Horizontal (rows) or vertical (columns).</param>
    /// <returns>The line mask.</returns>
    internal static bool[] OpenRuns(bool[] ink, int w, int h, int length, bool horizontal)
    {
        const int Gap = 2;
        var result = new bool[w * h];
        var lines = horizontal ? h : w;
        var span = horizontal ? w : h;
        Parallel.For(0, lines, line =>
        {
            int Index(int i) => horizontal ? (line * w) + i : (i * w) + line;
            var i = 0;
            while (i < span)
            {
                if (!ink[Index(i)])
                {
                    i++;
                    continue;
                }

                var start = i;
                var end = i;
                var j = i + 1;
                while (j < span)
                {
                    if (ink[Index(j)])
                    {
                        end = j;
                        j++;
                    }
                    else if (j - end <= Gap)
                    {
                        j++;
                    }
                    else
                    {
                        break;
                    }
                }

                if (end - start + 1 >= length)
                {
                    for (var k = start; k <= end; k++)
                    {
                        result[Index(k)] = true;
                    }
                }

                i = end + 1;
            }
        });
        return result;
    }

    private static List<PixelRect> Components(bool[] mask, int w, int h)
    {
        var visited = new bool[mask.Length];
        var result = new List<PixelRect>();
        var stack = new Stack<int>();
        for (var start = 0; start < mask.Length; start++)
        {
            if (!mask[start] || visited[start])
            {
                continue;
            }

            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
            stack.Push(start);
            visited[start] = true;
            while (stack.Count > 0)
            {
                var p = stack.Pop();
                var x = p % w;
                var y = p / w;
                x0 = Math.Min(x0, x);
                x1 = Math.Max(x1, x);
                y0 = Math.Min(y0, y);
                y1 = Math.Max(y1, y);
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var nx = x + dx;
                        var ny = y + dy;
                        if ((dx | dy) == 0 || nx < 0 || ny < 0 || nx >= w || ny >= h)
                        {
                            continue;
                        }

                        var q = (ny * w) + nx;
                        if (mask[q] && !visited[q])
                        {
                            visited[q] = true;
                            stack.Push(q);
                        }
                    }
                }
            }

            result.Add(new PixelRect(x0, y0, x1 - x0 + 1, y1 - y0 + 1));
        }

        return result;
    }

    private static List<LineCluster> Cluster(List<PixelRect> hs, List<PixelRect> vs, int tolerance)
    {
        var all = hs.Select(r => (Rect: r, Horizontal: true)).Concat(vs.Select(r => (Rect: r, Horizontal: false))).ToArray();
        var parent = Enumerable.Range(0, all.Length).ToArray();
        int Find(int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }

            return i;
        }

        for (var i = 0; i < all.Length; i++)
        {
            for (var j = i + 1; j < all.Length; j++)
            {
                if (all[i].Horizontal != all[j].Horizontal && Touch(all[i].Rect, all[j].Rect, tolerance))
                {
                    parent[Find(i)] = Find(j);
                }
            }
        }

        return all.Select((item, i) => (item, root: Find(i)))
            .GroupBy(t => t.root)
            .Select(g => new LineCluster(
                MergeLines(g.Where(t => t.item.Horizontal).Select(t => t.item.Rect), horizontal: true, tolerance),
                MergeLines(g.Where(t => !t.item.Horizontal).Select(t => t.item.Rect), horizontal: false, tolerance)))
            .ToList();
    }

    private static bool Touch(PixelRect a, PixelRect b, int t)
        => a.X - t <= b.X + b.Width && b.X - t <= a.X + a.Width && a.Y - t <= b.Y + b.Height && b.Y - t <= a.Y + a.Height;

    private static List<PixelRect> MergeLines(IEnumerable<PixelRect> lines, bool horizontal, int tolerance)
    {
        var sorted = lines.OrderBy(r => horizontal ? r.Y : r.X).ToList();
        var merged = new List<PixelRect>();
        foreach (var r in sorted)
        {
            var index = merged.FindIndex(m => horizontal
                ? Math.Abs(Center(m, false) - Center(r, false)) <= tolerance && r.X <= m.X + m.Width + tolerance && m.X <= r.X + r.Width + tolerance
                : Math.Abs(Center(m, true) - Center(r, true)) <= tolerance && r.Y <= m.Y + m.Height + tolerance && m.Y <= r.Y + r.Height + tolerance);
            if (index < 0)
            {
                merged.Add(r);
            }
            else
            {
                var m = merged[index];
                var x0 = Math.Min(m.X, r.X);
                var y0 = Math.Min(m.Y, r.Y);
                merged[index] = new PixelRect(x0, y0, Math.Max(m.X + m.Width, r.X + r.Width) - x0, Math.Max(m.Y + m.Height, r.Y + r.Height) - y0);
            }
        }

        return merged;
    }

    private static double Center(PixelRect r, bool x) => x ? r.X + (r.Width / 2.0) : r.Y + (r.Height / 2.0);

    private static void ClassifyCluster(LineCluster cluster, bool[] ink, int w, int h, FormDetectOptions options, List<Candidate> output)
    {
        var dpiX = options.DpiX;
        var dpiY = options.DpiY;
        if (cluster.Vertical.Count == 0 || cluster.Horizontal.Count == 1)
        {
            foreach (var line in cluster.Horizontal)
            {
                AddUnderline(line, ink, w, h, options, output);
            }

            return;
        }

        if (cluster.Horizontal.Count < 2 || cluster.Vertical.Count < 2)
        {
            return;
        }

        var ys = cluster.Horizontal.Select(r => Center(r, false)).OrderBy(v => v).ToArray();
        var xs = cluster.Vertical.Select(r => Center(r, true)).OrderBy(v => v).ToArray();
        var rows = ys.Length - 1;
        var cols = xs.Length - 1;
        if (rows >= 2 && cols >= 2)
        {
            return; // A table: never fields.
        }

        if (rows == 1 && cols >= 2)
        {
            var widths = Enumerable.Range(0, cols).Select(i => xs[i + 1] - xs[i]).ToArray();
            var mean = widths.Average();
            var spread = widths.Max() - widths.Min();
            var height = ys[1] - ys[0];
            if (spread <= Math.Max(3, mean * 0.15) && mean <= 0.5 * dpiX && mean <= height * 1.6)
            {
                var bounds = RectD.FromLTRB(xs[0], ys[0], xs[^1], ys[1]);
                if (InteriorInk(ink, w, h, bounds, xs.Skip(1).Take(cols - 1).ToArray()) <= 0.12)
                {
                    output.Add(new Candidate(DetectedFormFieldKind.Comb, bounds, cols, 0.85));
                }

                return;
            }
        }

        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                var cell = RectD.FromLTRB(xs[c], ys[r], xs[c + 1], ys[r + 1]);
                if (cell.Width < 0.1 * dpiX || cell.Height < 0.1 * dpiY || InteriorInk(ink, w, h, cell, []) > 0.12)
                {
                    continue;
                }

                var square = cell.Width / cell.Height is >= 0.75 and <= 1.33;
                var side = Math.Max(cell.Width / dpiX, cell.Height / dpiY);
                if (square && side is >= 0.1 and <= 0.32)
                {
                    output.Add(new Candidate(DetectedFormFieldKind.Checkbox, cell, 0, 0.85));
                }
                else if (cell.Width >= 0.4 * dpiX)
                {
                    output.Add(new Candidate(DetectedFormFieldKind.Text, cell, 0, 0.8));
                }
            }
        }
    }

    private static void AddUnderline(PixelRect line, bool[] ink, int w, int h, FormDetectOptions options, List<Candidate> output)
    {
        if (line.Width < 0.6 * options.DpiX || line.Width > 0.9 * w)
        {
            return;
        }

        // The field is the area above the line, up to 0.28 in or to the nearest ink above; ink right on the line means the
        // underline belongs to existing text (or the field is already filled).
        var maxHeight = (int)Math.Round(0.28 * options.DpiY);
        var x0 = line.X + 2;
        var x1 = line.X + line.Width - 2;
        var height = 0;
        for (var y = line.Y - 2; y >= Math.Max(0, line.Y - maxHeight); y--)
        {
            var count = 0;
            for (var x = x0; x < x1; x++)
            {
                count += ink[(y * w) + x] ? 1 : 0;
            }

            if (count > (x1 - x0) * 0.02)
            {
                break;
            }

            height = line.Y - y;
        }

        if (height < 0.12 * options.DpiY)
        {
            return;
        }

        var bounds = new RectD(line.X, line.Y - height, line.Width, height);
        output.Add(new Candidate(DetectedFormFieldKind.Text, bounds, 0, 0.7));
    }

    private static void DetectCheckboxComponents(bool[] ink, int w, int h, FormDetectOptions options, List<Candidate> output)
    {
        var min = 0.1 * Math.Min(options.DpiX, options.DpiY);
        var max = 0.32 * Math.Max(options.DpiX, options.DpiY);
        foreach (var r in Components(ink, w, h))
        {
            if (r.Width < min || r.Height < min || r.Width > max || r.Height > max || (double)r.Width / r.Height is < 0.75 or > 1.33)
            {
                continue;
            }

            var band = Math.Max(1, Math.Min(r.Width, r.Height) / 8);
            if (SideInk(ink, w, r.X, r.Y, r.Width, band, true) < 0.8 || SideInk(ink, w, r.X, r.Y + r.Height - band, r.Width, band, true) < 0.8
                || SideInk(ink, w, r.X, r.Y, r.Height, band, false) < 0.8 || SideInk(ink, w, r.X + r.Width - band, r.Y, r.Height, band, false) < 0.8)
            {
                continue;
            }

            var bounds = new RectD(r.X, r.Y, r.Width, r.Height);
            if (InteriorInk(ink, w, h, bounds, []) <= 0.35)
            {
                output.Add(new Candidate(DetectedFormFieldKind.Checkbox, bounds, 0, 0.85));
            }
        }
    }

    private static double SideInk(bool[] ink, int w, int x, int y, int length, int band, bool horizontal)
    {
        var hits = 0;
        for (var i = 0; i < length; i++)
        {
            var any = false;
            for (var b = 0; b < band && !any; b++)
            {
                any = horizontal ? ink[((y + b) * w) + x + i] : ink[((y + i) * w) + x + b];
            }

            hits += any ? 1 : 0;
        }

        return (double)hits / length;
    }

    private static double InteriorInk(bool[] ink, int w, int h, RectD bounds, double[] dividers)
    {
        var inset = Math.Max(3, Math.Min(bounds.Width, bounds.Height) * 0.15);
        var x0 = (int)Math.Ceiling(bounds.X + inset);
        var x1 = (int)Math.Floor(bounds.Right - inset);
        var y0 = (int)Math.Ceiling(bounds.Y + inset);
        var y1 = (int)Math.Floor(bounds.Bottom - inset);
        if (x1 <= x0 || y1 <= y0)
        {
            return 0;
        }

        long count = 0;
        long total = 0;
        for (var y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
        {
            for (var x = Math.Max(0, x0); x < Math.Min(w, x1); x++)
            {
                if (dividers.Any(d => Math.Abs(x - d) <= inset))
                {
                    continue;
                }

                total++;
                count += ink[(y * w) + x] ? 1 : 0;
            }
        }

        return total == 0 ? 0 : (double)count / total;
    }

    private static IEnumerable<Candidate> Deduplicate(List<Candidate> candidates)
    {
        var kept = new List<Candidate>();
        foreach (var c in candidates.OrderByDescending(c => c.Confidence).ThenByDescending(c => c.Bounds.Width * c.Bounds.Height))
        {
            if (!kept.Any(k => Overlap(k.Bounds, c.Bounds) > 0.5))
            {
                kept.Add(c);
            }
        }

        return kept;
    }

    /// <summary>Intersection area over the smaller rectangle's area.</summary>
    private static double Overlap(RectD a, RectD b)
    {
        if (!a.IntersectsWith(b))
        {
            return 0;
        }

        var i = a.Intersect(b);
        var smaller = Math.Min(a.Width * a.Height, b.Width * b.Height);
        return smaller <= 0 ? 0 : i.Width * i.Height / smaller;
    }

    private static bool OverlapsExisting(Candidate c, FormDetectionContext context)
    {
        if (context.ExistingWidgets.Any(wd => Overlap(wd.Normalize(), c.Bounds) > 0.3))
        {
            return true;
        }

        // Text inside the field (filled value, or a table/paragraph region): discard. Labels beside the field do not overlap.
        var inner = c.Bounds.Inflate(-Math.Min(c.Bounds.Width, c.Bounds.Height) * 0.1, -Math.Min(c.Bounds.Width, c.Bounds.Height) * 0.1);
        return context.TextLines.SelectMany(l => l.Words).Any(word =>
        {
            var b = word.Quad.Bounds;
            if (!b.IntersectsWith(inner))
            {
                return false;
            }

            var i = b.Intersect(inner);
            return i.Width * i.Height >= 0.5 * b.Width * b.Height;
        });
    }

    private static string? FindLabel(Candidate c, IReadOnlyList<OcrLine> lines, double dpi)
    {
        var field = c.Bounds;
        string? best = null;
        var bestScore = double.MaxValue;
        var reach = 2.0 * dpi;
        foreach (var line in lines)
        {
            var lb = line.Quad.Bounds;
            var lineHeight = Math.Max(1, lb.Height);
            var verticalOverlap = Math.Min(lb.Bottom, field.Bottom + (lineHeight * 0.5)) - Math.Max(lb.Top, field.Top - lineHeight);
            if (verticalOverlap > 0)
            {
                // Left of the field: the trailing words after the last wide gap.
                var left = line.Words.Where(word => word.Quad.Bounds.Right <= field.Left + (lineHeight * 0.5)).ToList();
                if (left.Count > 0 && field.Left - left[^1].Quad.Bounds.Right is var gap && gap >= -lineHeight && gap <= reach)
                {
                    var start = left.Count - 1;
                    while (start > 0 && left[start].Quad.Bounds.Left - left[start - 1].Quad.Bounds.Right <= lineHeight * 1.5)
                    {
                        start--;
                    }

                    Consider(string.Join(' ', left.Skip(start).Select(word => word.Text)), Math.Max(0, gap) * (c.Kind == DetectedFormFieldKind.Checkbox ? 1.5 : 1));
                }

                // Right of the field (checkbox captions).
                var right = line.Words.Where(word => word.Quad.Bounds.Left >= field.Right - (lineHeight * 0.5)).ToList();
                if (right.Count > 0 && right[0].Quad.Bounds.Left - field.Right is var rgap && rgap <= reach)
                {
                    var end = 0;
                    while (end < right.Count - 1 && right[end + 1].Quad.Bounds.Left - right[end].Quad.Bounds.Right <= lineHeight * 1.5)
                    {
                        end++;
                    }

                    Consider(string.Join(' ', right.Take(end + 1).Select(word => word.Text)), Math.Max(0, rgap) * (c.Kind == DetectedFormFieldKind.Checkbox ? 0.8 : 3));
                }
            }

            // Above the field. A caption above a field starts near the field's left edge; a title or instruction line that merely
            // spans across it (starting far to the left) loses against a label on the field's own row.
            var horizontalOverlap = Math.Min(lb.Right, field.Right) - Math.Max(lb.Left, field.Left);
            if (horizontalOverlap > 0 && lb.Bottom <= field.Top + (lineHeight * 0.5) && field.Top - lb.Bottom <= reach * 0.5)
            {
                var misalignment = Math.Max(0, Math.Abs(lb.Left - field.Left) - lineHeight);
                Consider(line.Text, (Math.Max(0, field.Top - lb.Bottom) * 1.2) + (lineHeight * 0.5) + (misalignment * 0.5));
            }
        }

        return best;

        void Consider(string text, double score)
        {
            var cleaned = text.Trim().TrimEnd(':', '.', '_', ' ').Trim();
            if (cleaned.Length > 0 && score < bestScore)
            {
                best = cleaned;
                bestScore = score;
            }
        }
    }

    [GeneratedRegex(@"\b(sign|signature|signed|unterschrift|unterzeichnet|firma|signatur|handtekening|assinatura|imza)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SignatureLabel();

    private sealed record LineCluster(List<PixelRect> Horizontal, List<PixelRect> Vertical);

    private sealed record Candidate(DetectedFormFieldKind Kind, RectD Bounds, int CombCells, double Confidence);
}
