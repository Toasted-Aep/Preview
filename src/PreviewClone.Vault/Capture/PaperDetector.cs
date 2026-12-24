using PreviewClone.Core.Geometry;

namespace PreviewClone.Vault.Capture;

/// <summary>
/// Finds the sheet of paper in a photo: Otsu split of a blurred, reduced copy → largest bright component → convex hull →
/// largest-area inscribed quadrilateral → validation (area, convexity, angles, quad-likeness, edge contrast) → sub-pixel
/// refinement of every edge from the intensity gradient along its normal at full resolution (robust line fit, corners =
/// intersections of adjacent edge lines).
/// </summary>
internal static class PaperDetector
{
    private const int DetectionSide = 800;
    private const double MinAreaFraction = 0.12;

    /// <summary>Detects the paper corners.</summary>
    /// <param name="image">The full-resolution gray image.</param>
    /// <returns>The corners (TopLeft, TopRight, BottomRight, BottomLeft) or <see langword="null"/> when no paper edge was found.</returns>
    public static PointD[]? Detect(GrayImage image)
    {
        var factor = Math.Max(1, (int)Math.Ceiling(Math.Max(image.Width, image.Height) / (double)DetectionSide));
        var small = image.Downscale(factor).GaussianBlur(1.5);
        var threshold = small.OtsuThreshold(out var separation);
        if (separation < 0.12)
        {
            return null;
        }

        var mask = new bool[small.Data.Length];
        for (var i = 0; i < mask.Length; i++)
        {
            mask[i] = small.Data[i] > threshold;
        }

        var component = LargestComponent(mask, small.Width, small.Height, out var area);
        var total = small.Width * small.Height;
        if (component is null || area < MinAreaFraction * total || area > 0.985 * total)
        {
            return null;
        }

        var hull = ConvexHull(BoundaryPoints(component, small.Width, small.Height));
        if (hull.Count < 4)
        {
            return null;
        }

        var quad = LargestQuad(hull);
        var quadArea = PolygonArea(quad);
        if (quadArea < MinAreaFraction * total || quadArea < 0.85 * area || !IsReasonableQuad(quad))
        {
            return null;
        }

        var supported = 0;
        for (var e = 0; e < 4; e++)
        {
            var a = quad[e];
            var b = quad[(e + 1) % 4];
            if (OnFrame(a, small) && OnFrame(b, small))
            {
                continue;
            }

            if (EdgeContrast(small, a, b, quad) > 0.08)
            {
                supported++;
            }
        }

        if (supported < 2)
        {
            return null;
        }

        var full = quad.Select(p => new PointD(p.X * factor, p.Y * factor)).ToArray();
        return Order(Refine(image, full, factor));
    }

    /// <summary>
    /// Estimates the true width/height ratio of the rectangle seen as <paramref name="corners"/> by a pinhole camera with square
    /// pixels and the principal point at the image centre (Zhang &amp; He, "Whiteboard scanning and image enhancement", 2007);
    /// falls back to the mean side-length ratio for near-affine views.
    /// </summary>
    /// <param name="corners">TopLeft, TopRight, BottomRight, BottomLeft in image pixels.</param>
    /// <param name="imageWidth">The image width.</param>
    /// <param name="imageHeight">The image height.</param>
    /// <returns>The aspect ratio (width / height).</returns>
    public static double EstimateAspectRatio(IReadOnlyList<PointD> corners, int imageWidth, int imageHeight)
    {
        var (tl, tr, br, bl) = (corners[0], corners[1], corners[2], corners[3]);
        var sideRatio = (tl.DistanceTo(tr) + bl.DistanceTo(br)) / Math.Max(1e-9, tl.DistanceTo(bl) + tr.DistanceTo(br));
        var u0 = imageWidth / 2.0;
        var v0 = imageHeight / 2.0;
        var m1 = (X: tl.X - u0, Y: tl.Y - v0, Z: 1.0);
        var m2 = (X: tr.X - u0, Y: tr.Y - v0, Z: 1.0);
        var m3 = (X: bl.X - u0, Y: bl.Y - v0, Z: 1.0);
        var m4 = (X: br.X - u0, Y: br.Y - v0, Z: 1.0);
        var c14 = Cross(m1, m4);
        var d2 = Dot(Cross(m2, m4), m3);
        var d3 = Dot(Cross(m3, m4), m2);
        if (Math.Abs(d2) < 1e-12 || Math.Abs(d3) < 1e-12)
        {
            return sideRatio;
        }

        var k2 = Dot(c14, m3) / d2;
        var k3 = Dot(c14, m2) / d3;
        var n2 = (X: (k2 * m2.X) - m1.X, Y: (k2 * m2.Y) - m1.Y, Z: (k2 * m2.Z) - m1.Z);
        var n3 = (X: (k3 * m3.X) - m1.X, Y: (k3 * m3.Y) - m1.Y, Z: (k3 * m3.Z) - m1.Z);
        var scale = Math.Max(imageWidth, imageHeight);
        var nz = n2.Z * n3.Z;
        var f2 = Math.Abs(nz) > 1e-15 ? -((n2.X * n3.X) + (n2.Y * n3.Y)) / nz : double.PositiveInfinity;
        if (!(f2 > 0))
        {
            return sideRatio;
        }

        var ratio = double.IsInfinity(f2) || f2 > 1e4 * scale * scale
            ? Math.Sqrt(((n2.X * n2.X) + (n2.Y * n2.Y)) / ((n3.X * n3.X) + (n3.Y * n3.Y)))
            : Math.Sqrt(((((n2.X * n2.X) + (n2.Y * n2.Y)) / f2) + (n2.Z * n2.Z)) / ((((n3.X * n3.X) + (n3.Y * n3.Y)) / f2) + (n3.Z * n3.Z)));
        return double.IsFinite(ratio) && ratio > sideRatio * 0.6 && ratio < sideRatio / 0.6 ? ratio : sideRatio;
    }

    /// <summary>Orders four corners as TopLeft, TopRight, BottomRight, BottomLeft (clockwise on screen, starting nearest the origin).</summary>
    /// <param name="corners">The corners in any cyclic order.</param>
    /// <returns>The ordered corners.</returns>
    public static PointD[] Order(IReadOnlyList<PointD> corners)
    {
        var list = corners.ToList();
        if (PolygonSignedArea(list) < 0)
        {
            list.Reverse();
        }

        var start = 0;
        for (var i = 1; i < 4; i++)
        {
            if (list[i].X + list[i].Y < list[start].X + list[start].Y)
            {
                start = i;
            }
        }

        return [list[start], list[(start + 1) % 4], list[(start + 2) % 4], list[(start + 3) % 4]];
    }

    /// <summary>Returns the shoelace signed area (positive for clockwise-on-screen order in y-down coordinates).</summary>
    /// <param name="points">The polygon.</param>
    /// <returns>The signed area.</returns>
    public static double PolygonSignedArea(IReadOnlyList<PointD> points)
    {
        double sum = 0;
        for (var i = 0; i < points.Count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Count];
            sum += (a.X * b.Y) - (b.X * a.Y);
        }

        return sum / 2;
    }

    private static double PolygonArea(IReadOnlyList<PointD> points) => Math.Abs(PolygonSignedArea(points));

    private static (double X, double Y, double Z) Cross((double X, double Y, double Z) a, (double X, double Y, double Z) b)
        => ((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));

    private static double Dot((double X, double Y, double Z) a, (double X, double Y, double Z) b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    private static bool[]? LargestComponent(bool[] mask, int width, int height, out int bestArea)
    {
        var labels = new int[mask.Length];
        var stack = new Stack<int>();
        var bestLabel = 0;
        bestArea = 0;
        var label = 0;
        for (var start = 0; start < mask.Length; start++)
        {
            if (!mask[start] || labels[start] != 0)
            {
                continue;
            }

            label++;
            var area = 0;
            labels[start] = label;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var p = stack.Pop();
                area++;
                var x = p % width;
                var y = p / width;
                if (x > 0)
                {
                    Visit(p - 1);
                }

                if (x < width - 1)
                {
                    Visit(p + 1);
                }

                if (y > 0)
                {
                    Visit(p - width);
                }

                if (y < height - 1)
                {
                    Visit(p + width);
                }
            }

            if (area > bestArea)
            {
                bestArea = area;
                bestLabel = label;
            }
        }

        if (bestLabel == 0)
        {
            return null;
        }

        var result = new bool[mask.Length];
        for (var i = 0; i < mask.Length; i++)
        {
            result[i] = labels[i] == bestLabel;
        }

        return result;

        void Visit(int q)
        {
            if (mask[q] && labels[q] == 0)
            {
                labels[q] = label;
                stack.Push(q);
            }
        }
    }

    private static List<PointD> BoundaryPoints(bool[] component, int width, int height)
    {
        // Pixel-corner points of the leftmost/rightmost pixel of every row and topmost/bottommost of every column.
        var points = new List<PointD>();
        for (var y = 0; y < height; y++)
        {
            int first = -1, last = -1;
            for (var x = 0; x < width; x++)
            {
                if (component[(y * width) + x])
                {
                    if (first < 0)
                    {
                        first = x;
                    }

                    last = x;
                }
            }

            if (first >= 0)
            {
                points.Add(new PointD(first, y));
                points.Add(new PointD(first, y + 1));
                points.Add(new PointD(last + 1, y));
                points.Add(new PointD(last + 1, y + 1));
            }
        }

        return points;
    }

    private static List<PointD> ConvexHull(List<PointD> points)
    {
        var sorted = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        if (sorted.Length < 3)
        {
            return [.. sorted];
        }

        var hull = new PointD[sorted.Length * 2];
        var k = 0;
        foreach (var p in sorted)
        {
            while (k >= 2 && Cross(hull[k - 2], hull[k - 1], p) <= 0)
            {
                k--;
            }

            hull[k++] = p;
        }

        for (int i = sorted.Length - 2, lower = k + 1; i >= 0; i--)
        {
            var p = sorted[i];
            while (k >= lower && Cross(hull[k - 2], hull[k - 1], p) <= 0)
            {
                k--;
            }

            hull[k++] = p;
        }

        return [.. hull.Take(k - 1)];
    }

    private static double Cross(PointD o, PointD a, PointD b) => ((a.X - o.X) * (b.Y - o.Y)) - ((a.Y - o.Y) * (b.X - o.X));

    private static PointD[] LargestQuad(List<PointD> hull)
    {
        var pts = hull;
        while (pts.Count > 120)
        {
            pts = [.. pts.Where((_, i) => i % 2 == 0)];
        }

        var n = pts.Count;
        var best = 0.0;
        int[] bestIdx = [0, 1, 2, 3];
        for (var i = 0; i < n; i++)
        {
            for (var k = i + 2; k < n; k++)
            {
                double bestJ = 0, bestL = 0;
                int jIdx = -1, lIdx = -1;
                for (var j = i + 1; j < k; j++)
                {
                    var t = Math.Abs(Cross(pts[i], pts[j], pts[k]));
                    if (t > bestJ)
                    {
                        bestJ = t;
                        jIdx = j;
                    }
                }

                for (var l = k + 1; l < i + n; l++)
                {
                    var t = Math.Abs(Cross(pts[k], pts[l % n], pts[i]));
                    if (t > bestL)
                    {
                        bestL = t;
                        lIdx = l % n;
                    }
                }

                if (jIdx >= 0 && lIdx >= 0 && bestJ + bestL > best)
                {
                    best = bestJ + bestL;
                    bestIdx = [i, jIdx, k, lIdx];
                }
            }
        }

        return [pts[bestIdx[0]], pts[bestIdx[1]], pts[bestIdx[2]], pts[bestIdx[3]]];
    }

    private static bool IsReasonableQuad(PointD[] q)
    {
        var sign = 0;
        for (var i = 0; i < 4; i++)
        {
            var a = q[(i + 3) % 4];
            var b = q[i];
            var c = q[(i + 1) % 4];
            var cross = Cross(a, b, c);
            var s = Math.Sign(cross);
            if (s == 0 || (sign != 0 && s != sign))
            {
                return false;
            }

            sign = s;
            var u = a - b;
            var v = c - b;
            var cos = ((u.X * v.X) + (u.Y * v.Y)) / Math.Max(1e-9, u.Length * v.Length);
            var angle = Math.Acos(Math.Clamp(cos, -1, 1)) * 180 / Math.PI;
            if (angle is < 35 or > 145)
            {
                return false;
            }
        }

        return true;
    }

    private static bool OnFrame(PointD p, GrayImage img) => p.X <= 2 || p.Y <= 2 || p.X >= img.Width - 2 || p.Y >= img.Height - 2;

    private static double EdgeContrast(GrayImage img, PointD a, PointD b, PointD[] quad)
    {
        var center = new PointD(quad.Average(p => p.X), quad.Average(p => p.Y));
        var d = b - a;
        var len = d.Length;
        var n = new PointD(-d.Y / len, d.X / len);
        var mid = (a + b) * 0.5;
        if (((mid.X - center.X) * n.X) + ((mid.Y - center.Y) * n.Y) < 0)
        {
            n = -n; // Outward normal.
        }

        double sum = 0;
        var count = 0;
        for (var t = 0.15; t <= 0.85; t += 0.05)
        {
            var p = a + (d * t);
            var inside = p - (n * 3);
            var outside = p + (n * 3);
            if (outside.X < 0 || outside.Y < 0 || outside.X > img.Width || outside.Y > img.Height)
            {
                continue;
            }

            sum += img.Sample(inside.X, inside.Y) - img.Sample(outside.X, outside.Y);
            count++;
        }

        return count == 0 ? 0 : sum / count;
    }

    private static PointD[] Refine(GrayImage image, PointD[] quad, int factor)
    {
        var blurred = image.GaussianBlur(1.0);
        var center = new PointD(quad.Average(p => p.X), quad.Average(p => p.Y));
        var radius = (2.0 * factor) + 3;
        var lines = new (PointD Point, PointD Direction)?[4];
        for (var e = 0; e < 4; e++)
        {
            lines[e] = FitEdge(blurred, quad[e], quad[(e + 1) % 4], center, radius);
        }

        var result = new PointD[4];
        for (var i = 0; i < 4; i++)
        {
            var before = lines[(i + 3) % 4];
            var after = lines[i];
            result[i] = quad[i];
            if (before is { } l1 && after is { } l2 && Intersect(l1, l2) is { } p && p.DistanceTo(quad[i]) <= radius + (2 * factor))
            {
                result[i] = p;
            }
        }

        return result;
    }

    private static (PointD Point, PointD Direction)? FitEdge(GrayImage img, PointD a, PointD b, PointD center, double radius)
    {
        var d = b - a;
        var len = d.Length;
        if (len < 10)
        {
            return null;
        }

        var dir = d * (1 / len);
        var n = new PointD(-dir.Y, dir.X);
        var mid = (a + b) * 0.5;
        if (((mid.X - center.X) * n.X) + ((mid.Y - center.Y) * n.Y) < 0)
        {
            n = -n;
        }

        var found = new List<PointD>();
        const int Samples = 48;
        for (var s = 0; s < Samples; s++)
        {
            var t = 0.08 + (0.84 * s / (Samples - 1));
            var p = a + (d * t);
            double bestG = 0, bestOffset = double.NaN;
            var steps = (int)Math.Ceiling(radius / 0.5);
            var values = new double[(2 * steps) + 3];
            for (var k = 0; k < values.Length; k++)
            {
                var off = (k - steps - 1) * 0.5;
                var q = p + (n * off);
                values[k] = q.X < 0 || q.Y < 0 || q.X > img.Width || q.Y > img.Height ? double.NaN : img.Sample(q.X, q.Y);
            }

            var grads = new double[values.Length];
            for (var k = 1; k < values.Length - 1; k++)
            {
                grads[k] = (values[k - 1] - values[k + 1]) / 1.0; // Drop going outward (paper is brighter), per pixel.
                if (double.IsNaN(grads[k]))
                {
                    grads[k] = 0;
                }
            }

            var bestK = -1;
            for (var k = 2; k < values.Length - 2; k++)
            {
                if (grads[k] > bestG)
                {
                    bestG = grads[k];
                    bestK = k;
                }
            }

            if (bestK < 0 || bestG < 0.03)
            {
                continue;
            }

            var (g0, g1, g2) = (grads[bestK - 1], grads[bestK], grads[bestK + 1]);
            var denom = g0 - (2 * g1) + g2;
            var delta = Math.Abs(denom) > 1e-12 ? Math.Clamp(0.5 * (g0 - g2) / denom, -0.5, 0.5) : 0;
            bestOffset = (bestK + delta - steps - 1) * 0.5;
            found.Add(p + (n * bestOffset));
        }

        if (found.Count < 8)
        {
            return null;
        }

        var line = FitLine(found);
        for (var round = 0; round < 2; round++)
        {
            var kept = found.Where(p => DistanceToLine(p, line) <= 1.5).ToList();
            if (kept.Count < 8)
            {
                return null;
            }

            line = FitLine(kept);
            found = kept;
        }

        return line;
    }

    private static (PointD Point, PointD Direction) FitLine(List<PointD> points)
    {
        var cx = points.Average(p => p.X);
        var cy = points.Average(p => p.Y);
        double sxx = 0, syy = 0, sxy = 0;
        foreach (var p in points)
        {
            sxx += (p.X - cx) * (p.X - cx);
            syy += (p.Y - cy) * (p.Y - cy);
            sxy += (p.X - cx) * (p.Y - cy);
        }

        var angle = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
        return (new PointD(cx, cy), new PointD(Math.Cos(angle), Math.Sin(angle)));
    }

    private static double DistanceToLine(PointD p, (PointD Point, PointD Direction) line)
    {
        var v = p - line.Point;
        return Math.Abs((v.X * line.Direction.Y) - (v.Y * line.Direction.X));
    }

    private static PointD? Intersect((PointD Point, PointD Direction) l1, (PointD Point, PointD Direction) l2)
    {
        var denom = (l1.Direction.X * l2.Direction.Y) - (l1.Direction.Y * l2.Direction.X);
        if (Math.Abs(denom) < 1e-6)
        {
            return null;
        }

        var w = l2.Point - l1.Point;
        var t = ((w.X * l2.Direction.Y) - (w.Y * l2.Direction.X)) / denom;
        return l1.Point + (l1.Direction * t);
    }
}
