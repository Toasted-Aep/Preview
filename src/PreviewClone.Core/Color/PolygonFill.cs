using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Color;

/// <summary>
/// Scanline geometry of filled polygons under a <see cref="PdfFillRule"/>, shared by
/// <see cref="ChromaticFillClassifier.FillArea"/> and the outline path of <see cref="PhotoMaskRasterizer"/>.
/// </summary>
/// <remarks>
/// Rings are implicitly closed; non-finite points are dropped and horizontal edges ignored (they never cross a scanline).
/// A scanline at height <c>y</c> crosses an edge when <c>top ≤ y &lt; bottom</c> (half-open), so abutting polygons share
/// their boundary without double counting. Rings are clipped to rectangles with Sutherland–Hodgman, which keeps the winding
/// number of every point inside the (convex) rectangle and so is exact for both fill rules.
/// </remarks>
internal static class PolygonFill
{
    /// <summary>Vertical samples per pixel row of the rasteriser (horizontal coverage is exact).</summary>
    public const int SubRows = 16;

    /// <summary>Slab subdivisions used by <see cref="Area"/> where edges cross inside a slab.</summary>
    private const int CrossingSubdivisions = 16;

    /// <summary>Clips a closed ring to a rectangle.</summary>
    /// <param name="ring">The ring.</param>
    /// <param name="rect">The rectangle (Top is the minimum Y).</param>
    /// <returns>The clipped ring (empty or degenerate when the ring lies outside).</returns>
    public static List<PointD> ClipRing(IReadOnlyList<PointD> ring, RectD rect)
    {
        var r = rect.Normalize();
        var output = ring.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y)).ToList();
        output = ClipEdge(output, p => p.X >= r.Left, (a, b) => AtX(a, b, r.Left));
        output = ClipEdge(output, p => p.X <= r.Right, (a, b) => AtX(a, b, r.Right));
        output = ClipEdge(output, p => p.Y >= r.Top, (a, b) => AtY(a, b, r.Top));
        output = ClipEdge(output, p => p.Y <= r.Bottom, (a, b) => AtY(a, b, r.Bottom));
        return output;
    }

    /// <summary>Builds the non-horizontal edges of the rings, sorted by their top.</summary>
    /// <param name="rings">The closed rings.</param>
    /// <returns>The edges.</returns>
    public static List<Edge> BuildEdges(IEnumerable<IReadOnlyList<PointD>> rings)
    {
        var edges = new List<Edge>();
        var points = new List<PointD>();
        foreach (var ring in rings)
        {
            points.Clear();
            foreach (var p in ring)
            {
                if (double.IsFinite(p.X) && double.IsFinite(p.Y))
                {
                    points.Add(p);
                }
            }

            if (points.Count < 3)
            {
                continue;
            }

            for (var i = 0; i < points.Count; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                if (a.Y < b.Y)
                {
                    edges.Add(new Edge(a.Y, b.Y, a.X, (b.X - a.X) / (b.Y - a.Y), 1));
                }
                else if (a.Y > b.Y)
                {
                    edges.Add(new Edge(b.Y, a.Y, b.X, (a.X - b.X) / (a.Y - b.Y), -1));
                }
            }
        }

        edges.Sort(static (p, q) => p.Top.CompareTo(q.Top));
        return edges;
    }

    /// <summary>Returns the area covered by closed rings under a fill rule.</summary>
    /// <param name="rings">The rings.</param>
    /// <param name="rule">The fill rule.</param>
    /// <returns>The covered area (square units of the ring coordinates).</returns>
    /// <remarks>
    /// The plane is cut into horizontal slabs at every edge end point; inside a slab the covered length is linear in y unless
    /// edges cross, so the midpoint rule is exact there. Slabs with crossings are sampled at
    /// <see cref="CrossingSubdivisions"/> midpoints.
    /// </remarks>
    public static double Area(IEnumerable<IReadOnlyList<PointD>> rings, PdfFillRule rule)
    {
        var edges = BuildEdges(rings);
        if (edges.Count == 0)
        {
            return 0;
        }

        var ys = new double[edges.Count * 2];
        for (var i = 0; i < edges.Count; i++)
        {
            ys[2 * i] = edges[i].Top;
            ys[(2 * i) + 1] = edges[i].Bottom;
        }

        Array.Sort(ys);
        var scanner = new Scanner(edges);
        var area = 0.0;
        for (var k = 0; k + 1 < ys.Length; k++)
        {
            var top = ys[k];
            var bottom = ys[k + 1];
            var height = bottom - top;
            if (!(height > 0))
            {
                continue;
            }

            scanner.Advance(top + (height / 2));
            if (scanner.Active.Count < 2)
            {
                continue;
            }

            if (!scanner.CrossesBetween(top, bottom))
            {
                area += scanner.CoveredLength(top + (height / 2), rule) * height;
                continue;
            }

            var step = height / CrossingSubdivisions;
            for (var s = 0; s < CrossingSubdivisions; s++)
            {
                area += scanner.CoveredLength(top + ((s + 0.5) * step), rule) * step;
            }
        }

        return area;
    }

    /// <summary>
    /// Adds the anti-aliased coverage of closed rings (tile pixel space) to a coverage buffer: <see cref="SubRows"/>
    /// samples per pixel row, each with exact horizontal span coverage. The coverage of one call never exceeds 1 per pixel.
    /// </summary>
    /// <param name="rings">The rings in tile pixels.</param>
    /// <param name="rule">The fill rule.</param>
    /// <param name="coverage">Row-major coverage, <paramref name="width"/> × <paramref name="height"/>.</param>
    /// <param name="width">The tile width.</param>
    /// <param name="height">The tile height.</param>
    public static void Accumulate(IEnumerable<IReadOnlyList<PointD>> rings, PdfFillRule rule, float[] coverage, int width, int height)
    {
        var edges = BuildEdges(rings);
        if (edges.Count == 0)
        {
            return;
        }

        var maxBottom = edges.Max(e => e.Bottom);
        var y0 = (int)Math.Max(0, Math.Floor(edges[0].Top));
        var y1 = (int)Math.Min(height - 1, Math.Ceiling(maxBottom) - 1);
        if (y1 < y0)
        {
            return;
        }

        var scanner = new Scanner(edges);
        var partial = new float[width + 1];
        var delta = new float[width + 1];
        var spans = new List<(double A, double B)>();
        const float Weight = 1f / SubRows;
        for (var y = y0; y <= y1; y++)
        {
            // Only the columns the row's spans touch are resolved and cleared, so a small fill costs its own width per row,
            // not the tile's (pages may hold thousands of chromatic fills).
            var first = width + 1;
            var last = -1;
            for (var s = 0; s < SubRows; s++)
            {
                var sy = y + ((s + 0.5) / SubRows);
                scanner.Advance(sy);
                if (scanner.Active.Count < 2)
                {
                    continue;
                }

                scanner.Spans(sy, rule, spans);
                foreach (var (a, b) in spans)
                {
                    AddSpan(partial, delta, width, a, b, Weight, ref first, ref last);
                }
            }

            if (last < first)
            {
                continue;
            }

            var run = 0f;
            var row = y * width;
            var end = Math.Min(width - 1, last);
            for (var x = first; x <= end; x++)
            {
                run += delta[x];
                var c = run + partial[x];
                if (c > 1e-6f)
                {
                    coverage[row + x] += Math.Min(1f, c);
                }
            }

            Array.Clear(partial, first, last - first + 1);
            Array.Clear(delta, first, last - first + 1);
        }
    }

    // Adds one span's coverage; widens [first, last] to every index of partial/delta it writes (all within [0, width]).
    private static void AddSpan(float[] partial, float[] delta, int width, double a, double b, float weight, ref int first, ref int last)
    {
        a = Math.Clamp(a, 0, width);
        b = Math.Clamp(b, 0, width);
        if (!(b > a))
        {
            return;
        }

        var ia = (int)a;
        var ib = (int)b;
        first = Math.Min(first, ia);
        last = Math.Max(last, ib);
        if (ia == ib)
        {
            partial[ia] += (float)(b - a) * weight;
            return;
        }

        partial[ia] += (float)(ia + 1 - a) * weight;
        delta[ia + 1] += weight;
        delta[ib] -= weight;
        if (ib < width)
        {
            partial[ib] += (float)(b - ib) * weight;
        }
    }

    private static List<PointD> ClipEdge(List<PointD> input, Func<PointD, bool> inside, Func<PointD, PointD, PointD> intersect)
    {
        if (input.Count == 0)
        {
            return input;
        }

        var output = new List<PointD>(input.Count + 4);
        for (var i = 0; i < input.Count; i++)
        {
            var current = input[i];
            var previous = input[(i + input.Count - 1) % input.Count];
            var currentIn = inside(current);
            if (currentIn != inside(previous))
            {
                output.Add(intersect(previous, current));
            }

            if (currentIn)
            {
                output.Add(current);
            }
        }

        return output;
    }

    private static PointD AtX(PointD a, PointD b, double x)
    {
        var t = (x - a.X) / (b.X - a.X);
        return new PointD(x, a.Y + ((b.Y - a.Y) * t));
    }

    private static PointD AtY(PointD a, PointD b, double y)
    {
        var t = (y - a.Y) / (b.Y - a.Y);
        return new PointD(a.X + ((b.X - a.X) * t), y);
    }

    /// <summary>A non-horizontal polygon edge: <c>x(y) = XAtTop + (y − Top) · Slope</c> for <c>Top ≤ y &lt; Bottom</c>.</summary>
    /// <param name="Top">The smaller y.</param>
    /// <param name="Bottom">The larger y.</param>
    /// <param name="XAtTop">The x at <paramref name="Top"/>.</param>
    /// <param name="Slope">dx/dy.</param>
    /// <param name="Winding">+1 when the ring runs towards +y along the edge, −1 otherwise.</param>
    internal readonly record struct Edge(double Top, double Bottom, double XAtTop, double Slope, int Winding)
    {
        /// <summary>Returns the x of the edge at <paramref name="y"/>.</summary>
        /// <param name="y">The height.</param>
        /// <returns>The x.</returns>
        public double XAt(double y) => XAtTop + ((y - Top) * Slope);
    }

    /// <summary>An active-edge table swept downwards (monotonically increasing y).</summary>
    private sealed class Scanner(List<Edge> edges)
    {
        private readonly List<(double X, int Winding)> _crossings = [];
        private readonly List<(double A, double B, int Index)> _order = [];
        private readonly List<(double A, double B)> _spans = [];
        private int _next;

        /// <summary>Gets the edges crossing the current scanline.</summary>
        public List<Edge> Active { get; } = [];

        /// <summary>Moves the sweep to <paramref name="y"/> (never upwards).</summary>
        /// <param name="y">The scanline.</param>
        public void Advance(double y)
        {
            Active.RemoveAll(e => e.Bottom <= y);
            while (_next < edges.Count && edges[_next].Top <= y)
            {
                if (edges[_next].Bottom > y)
                {
                    Active.Add(edges[_next]);
                }

                _next++;
            }
        }

        /// <summary>Returns whether two active edges swap their horizontal order between two heights.</summary>
        /// <param name="top">The upper height.</param>
        /// <param name="bottom">The lower height.</param>
        /// <returns>Whether edges cross in between.</returns>
        public bool CrossesBetween(double top, double bottom)
        {
            _order.Clear();
            for (var i = 0; i < Active.Count; i++)
            {
                _order.Add((Active[i].XAt(top), Active[i].XAt(bottom), i));
            }

            _order.Sort(static (p, q) => p.A != q.A ? p.A.CompareTo(q.A) : p.B.CompareTo(q.B));
            var tolerance = 1e-9 * Math.Max(1, _order.Max(o => Math.Abs(o.B)));
            for (var i = 1; i < _order.Count; i++)
            {
                if (_order[i].B < _order[i - 1].B - tolerance)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Returns the covered length of the scanline at <paramref name="y"/>.</summary>
        /// <param name="y">The scanline (inside the current slab).</param>
        /// <param name="rule">The fill rule.</param>
        /// <returns>The covered length.</returns>
        public double CoveredLength(double y, PdfFillRule rule)
        {
            Spans(y, rule, _spans);
            var length = 0.0;
            foreach (var (a, b) in _spans)
            {
                length += b - a;
            }

            return length;
        }

        /// <summary>Computes the covered x-intervals of the scanline at <paramref name="y"/>.</summary>
        /// <param name="y">The scanline.</param>
        /// <param name="rule">The fill rule.</param>
        /// <param name="spans">Receives the disjoint spans in increasing x.</param>
        public void Spans(double y, PdfFillRule rule, List<(double A, double B)> spans)
        {
            spans.Clear();
            _crossings.Clear();
            foreach (var e in Active)
            {
                _crossings.Add((e.XAt(y), e.Winding));
            }

            _crossings.Sort(static (p, q) => p.X.CompareTo(q.X));
            var winding = 0;
            var start = 0.0;
            foreach (var (x, w) in _crossings)
            {
                var wasInside = IsInside(winding, rule);
                winding += w;
                var inside = IsInside(winding, rule);
                if (!wasInside && inside)
                {
                    start = x;
                }
                else if (wasInside && !inside && x > start)
                {
                    spans.Add((start, x));
                }
            }
        }

        private static bool IsInside(int winding, PdfFillRule rule)
            => rule == PdfFillRule.EvenOdd ? (winding & 1) != 0 : winding != 0;
    }
}
