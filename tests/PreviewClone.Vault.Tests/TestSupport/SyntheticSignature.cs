using PreviewClone.Core.Geometry;

namespace PreviewClone.Vault.Tests.TestSupport;

/// <summary>
/// A generated cursive signature in its own frame (y-down, horizontal writing line, units = paper pixels): a tall capital loop,
/// a five-loop prolate trochoid ("garland" letters whose bottoms sit on the line), a descender loop and an i-dot, all drawn
/// with a round pen of half width <see cref="HalfWidth"/>.
/// </summary>
internal sealed class SyntheticSignature
{
    private SyntheticSignature(List<PointD[]> strokes, List<(PointD Center, double Radius)> dots, double halfWidth, double baselineY)
    {
        Strokes = strokes;
        Dots = dots;
        HalfWidth = halfWidth;
        InkBaselineY = baselineY;
        var all = strokes.SelectMany(s => s).ToArray();
        var box = RectD.BoundingBox(all).Inflate(halfWidth);
        foreach (var (c, r) in dots)
        {
            box = box.Union(new RectD(c.X - r, c.Y - r, 2 * r, 2 * r));
        }

        InkBounds = box;
    }

    public IReadOnlyList<PointD[]> Strokes { get; }

    public IReadOnlyList<(PointD Center, double Radius)> Dots { get; }

    public double HalfWidth { get; }

    /// <summary>Gets the bottom of the ink where letters sit on the writing line.</summary>
    public double InkBaselineY { get; }

    /// <summary>Gets the analytic ink bounds.</summary>
    public RectD InkBounds { get; }

    /// <summary>Gets the true baseline position relative to the ink: (baseline − top) / height.</summary>
    public double RelativeBaseline => (InkBaselineY - InkBounds.Top) / InkBounds.Height;

    public static SyntheticSignature Create(double halfWidth = 6)
    {
        const double a = 12, b = 30, c = 35;
        var strokes = new List<PointD[]>();

        // Capital: a tall narrow loop whose bottom touches the writing line (y = c).
        strokes.Add(Ellipse(new PointD(5, c - 75), 22, 75, 240));

        // Five garland loops: x = a t − b sin t, y = −c cos t, t ∈ [π, 11π] (bottoms at y = c, loops at the top).
        var word = new List<PointD>();
        for (var i = 0; i <= 2400; i++)
        {
            var t = Math.PI + (10 * Math.PI * i / 2400);
            word.Add(new PointD((a * t) - (b * Math.Sin(t)), -c * Math.Cos(t)));
        }

        strokes.Add([.. word]);

        // Descender loop hanging below the line after the word.
        strokes.Add(Ellipse(new PointD(432, c + 45), 14, 45, 200));
        return new SyntheticSignature(strokes, [(new PointD(190, -80), 7)], halfWidth, c + halfWidth);
    }

    /// <summary>Returns the distance from <paramref name="p"/> to the nearest ink centre line minus the pen radius (≤ 0 = ink).</summary>
    public double SignedDistance(PointD p)
    {
        var best = double.MaxValue;
        foreach (var s in Strokes)
        {
            for (var i = 1; i < s.Length; i++)
            {
                best = Math.Min(best, SegmentDistance(p, s[i - 1], s[i]) - HalfWidth);
            }
        }

        foreach (var (center, r) in Dots)
        {
            best = Math.Min(best, p.DistanceTo(center) - r);
        }

        return best;
    }

    /// <summary>
    /// Rasterises the ink into a coverage map: <paramref name="map"/>(x, y) receives the ink coverage of the pixel whose centre
    /// is <paramref name="toFrame"/>(x + 0.5, y + 0.5) in the signature frame. <paramref name="pixelSize"/> is the frame size of a
    /// pixel (anti-aliasing width).
    /// </summary>
    public void Rasterize(float[] map, int width, int height, Matrix2D toFrame, double pixelSize)
    {
        var dist = new double[width * height];
        Array.Fill(dist, double.MaxValue);
        var fromFrame = toFrame.Invert();
        void Touch(PointD p0, PointD p1, double radius, bool disk)
        {
            var box = RectD.FromPoints(fromFrame.Transform(p0), fromFrame.Transform(p1)).Inflate((radius / pixelSize) + 2);
            var x0 = Math.Max(0, (int)Math.Floor(box.Left));
            var x1 = Math.Min(width - 1, (int)Math.Ceiling(box.Right));
            var y0 = Math.Max(0, (int)Math.Floor(box.Top));
            var y1 = Math.Min(height - 1, (int)Math.Ceiling(box.Bottom));
            for (var y = y0; y <= y1; y++)
            {
                for (var x = x0; x <= x1; x++)
                {
                    var q = toFrame.Transform(new PointD(x + 0.5, y + 0.5));
                    var d = (disk ? q.DistanceTo(p0) : SegmentDistance(q, p0, p1)) - radius;
                    if (d < dist[(y * width) + x])
                    {
                        dist[(y * width) + x] = d;
                    }
                }
            }
        }

        foreach (var s in Strokes)
        {
            for (var i = 1; i < s.Length; i++)
            {
                Touch(s[i - 1], s[i], HalfWidth, false);
            }
        }

        foreach (var (center, r) in Dots)
        {
            Touch(center, center, r, true);
        }

        for (var i = 0; i < map.Length; i++)
        {
            var cov = Math.Clamp(0.5 - (dist[i] / pixelSize), 0, 1);
            map[i] = Math.Max(map[i], (float)cov);
        }
    }

    public static double SegmentDistance(PointD p, PointD a, PointD b)
    {
        var ab = b - a;
        var len2 = (ab.X * ab.X) + (ab.Y * ab.Y);
        var t = len2 > 0 ? Math.Clamp((((p.X - a.X) * ab.X) + ((p.Y - a.Y) * ab.Y)) / len2, 0, 1) : 0;
        return p.DistanceTo(a + (ab * t));
    }

    private static PointD[] Ellipse(PointD center, double rx, double ry, int count)
    {
        var pts = new PointD[count + 1];
        for (var i = 0; i <= count; i++)
        {
            var t = 2 * Math.PI * i / count;
            pts[i] = new PointD(center.X + (rx * Math.Sin(t)), center.Y - (ry * Math.Cos(t)));
        }

        return pts;
    }
}
