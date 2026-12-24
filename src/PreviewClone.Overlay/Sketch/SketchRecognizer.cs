using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Sketch;

/// <summary>The result of recognising one Sketch-tool stroke.</summary>
/// <param name="Kind">The recognised shape, or <see cref="SketchShapeKind.Freehand"/> when the stroke is kept as drawn.</param>
/// <param name="Confidence">The confidence in [0, 1] of the classification.</param>
/// <param name="Shape">The snapped item (document space) or <see langword="null"/> for <see cref="SketchShapeKind.Freehand"/>.</param>
public sealed record SketchRecognitionResult(SketchShapeKind Kind, double Confidence, OverlayItem? Shape);

/// <summary>
/// Classifies a single freehand stroke as a line, arrow, rectangle/square, ellipse/circle, triangle, polygon or star, or
/// keeps it freehand. Deterministic and scale/rotation tolerant; all thresholds are relative to the stroke's size.
/// </summary>
/// <remarks>
/// Pipeline: resample to equidistant points → open/closed test from the end gap → for open strokes a straightness test
/// (line) and a shaft-plus-barbs test (arrow); for closed strokes a Douglas–Peucker corner analysis (triangle,
/// rectangle, polygon, concave star, pentagram) and a principal-axis ellipse fit. Anything that fits nothing well, or
/// turns too much (a scribble), stays freehand.
/// </remarks>
public sealed class SketchRecognizer
{
    private const int ResampleCount = 64;
    private const double ClosedGapRatio = 0.2;
    private const double LineDeviation = 0.07;
    private const double PolygonError = 0.035;
    private const double EllipseError = 0.06;
    private const double AxisSnapDegrees = 8;
    private const double SquareAspect = 0.85;

    /// <summary>Gets the shared instance.</summary>
    public static SketchRecognizer Default { get; } = new();

    /// <summary>Recognises a stroke.</summary>
    /// <param name="stroke">The stroke points in document space.</param>
    /// <returns>The classification; <see cref="SketchRecognitionResult.Shape"/> carries default style and page 0.</returns>
    public SketchRecognitionResult Recognize(IReadOnlyList<InkPoint> stroke)
    {
        ArgumentNullException.ThrowIfNull(stroke);
        var points = Deduplicate(stroke.Select(p => p.Position).Where(p => p.IsFinite));
        if (points.Count < 3)
        {
            return Freehand(1);
        }

        var bounds = RectD.BoundingBox(points);
        var size = Math.Max(bounds.Width, bounds.Height);
        var diag = Math.Sqrt((bounds.Width * bounds.Width) + (bounds.Height * bounds.Height));
        var length = PathLength(points);
        if (size < 1e-9 || length < 1e-9)
        {
            return Freehand(1);
        }

        var resampled = Resample(points, ResampleCount);
        var gap = points[0].DistanceTo(points[^1]);
        return gap <= ClosedGapRatio * length
            ? RecognizeClosed(points, resampled, bounds, size, diag)
            : RecognizeOpen(points, resampled, length, diag);
    }

    /// <summary>Recognises a stroke and wraps it in a <see cref="SketchItem"/> that retains the raw stroke.</summary>
    /// <param name="stroke">The stroke points in document space (pressure is kept in the raw stroke).</param>
    /// <param name="style">The style of the sketch.</param>
    /// <param name="pageIndex">The page (or frame) index.</param>
    /// <param name="pageId">The PDF page identifier, or <see langword="null"/>.</param>
    /// <returns>The sketch item.</returns>
    public SketchItem CreateSketch(IReadOnlyList<InkPoint> stroke, OverlayStyle style, int pageIndex = 0, Guid? pageId = null)
    {
        ArgumentNullException.ThrowIfNull(stroke);
        ArgumentNullException.ThrowIfNull(style);
        var result = Recognize(stroke);
        return new SketchItem
        {
            RawStroke = stroke,
            RecognizedAs = result.Kind,
            Confidence = result.Confidence,
            Shape = result.Shape,
            Style = style,
            PageIndex = pageIndex,
            PageId = pageId,
        };
    }

    private static SketchRecognitionResult RecognizeOpen(List<PointD> points, PointD[] resampled, double length, double diag)
    {
        var first = points[0];
        var last = points[^1];
        var chord = first.DistanceTo(last);
        if (chord > 0 && length <= 1.15 * chord)
        {
            var deviation = resampled.Max(p => DistanceToSegment(p, first, last)) / chord;
            if (deviation <= LineDeviation)
            {
                return new SketchRecognitionResult(SketchShapeKind.Line, Score(deviation, LineDeviation), new LineItem { Start = first, End = last });
            }
        }

        if (TryRecognizeArrow(points, diag) is { } arrow)
        {
            return arrow;
        }

        return Freehand(0.9);
    }

    private static SketchRecognitionResult? TryRecognizeArrow(List<PointD> points, double diag)
    {
        var simplified = DouglasPeucker(points, 0.05 * diag);
        if (simplified.Count < 3)
        {
            return null;
        }

        var a = points[simplified[0]];
        var bIndex = simplified[1];
        var b = points[bIndex];
        var shaft = a.DistanceTo(b);
        if (shaft < 0.5 * diag)
        {
            return null;
        }

        var straightness = 0.0;
        for (var i = 0; i <= bIndex; i++)
        {
            straightness = Math.Max(straightness, DistanceToSegment(points[i], a, b));
        }

        if (straightness > 0.08 * shaft)
        {
            return null;
        }

        var back = a - b;
        var farthest = 0.0;
        var barbAngle = double.NaN;
        for (var i = bIndex + 1; i < points.Count; i++)
        {
            var d = points[i].DistanceTo(b);
            if (d > 0.45 * shaft)
            {
                return null;
            }

            if (d > farthest)
            {
                farthest = d;
                barbAngle = AngleBetween(points[i] - b, back);
            }
        }

        if (farthest < 0.08 * shaft || !(barbAngle is >= 10 and <= 75))
        {
            return null;
        }

        var confidence = Math.Clamp(1 - (Math.Abs(barbAngle - 35) / 80) - (straightness / shaft), 0.5, 1);
        return new SketchRecognitionResult(SketchShapeKind.Arrow, confidence, new ArrowItem { Start = a, End = b });
    }

    private static SketchRecognitionResult RecognizeClosed(List<PointD> points, PointD[] resampled, RectD bounds, double size, double diag)
    {
        var loop = points.ToList();
        if (loop.Count > 3 && loop[0].DistanceTo(loop[^1]) < 0.05 * diag)
        {
            loop.RemoveAt(loop.Count - 1);
        }

        var vertices = SimplifyClosed(loop, 0.045 * diag, size);
        var k = vertices.Count;
        if (k > 14 || AbsoluteTurning(vertices) > 7.5 * Math.PI)
        {
            return Freehand(0.9);
        }

        var polygonError = k >= 3 ? resampled.Average(p => DistanceToPolygon(p, vertices)) / diag : double.PositiveInfinity;
        var ellipse = FitEllipse(resampled);

        if (k >= 8 && k % 2 == 0 && polygonError <= PolygonError && TryConcaveStar(vertices) is { } star)
        {
            return new SketchRecognitionResult(SketchShapeKind.Star, Score(polygonError, PolygonError), star);
        }

        if (k == 5 && TryPentagram(vertices) is { } pentagram)
        {
            return new SketchRecognitionResult(SketchShapeKind.Star, Score(polygonError, 2 * PolygonError), pentagram);
        }

        if (ellipse.Error <= EllipseError && (k >= 7 || ellipse.Error <= PolygonError))
        {
            return CreateEllipse(ellipse, bounds);
        }

        if (polygonError <= PolygonError)
        {
            switch (k)
            {
                case 3:
                    return new SketchRecognitionResult(SketchShapeKind.Triangle, Score(polygonError, PolygonError), new PolygonItem { Vertices = vertices });
                case 4 when IsRectangular(vertices):
                    return CreateRectangle(vertices, polygonError);
                case >= 4 and <= 8:
                    return new SketchRecognitionResult(SketchShapeKind.Polygon, Score(polygonError, PolygonError), new PolygonItem { Vertices = vertices });
            }
        }

        if (ellipse.Error <= 1.4 * EllipseError)
        {
            return CreateEllipse(ellipse, bounds);
        }

        return Freehand(0.8);
    }

    private static SketchRecognitionResult CreateEllipse(EllipseFit fit, RectD bounds)
    {
        var confidence = Score(fit.Error, 1.4 * EllipseError);
        var aspect = Math.Min(fit.RadiusX, fit.RadiusY) / Math.Max(fit.RadiusX, fit.RadiusY);
        if (aspect >= SquareAspect)
        {
            var r = (bounds.Width + bounds.Height) / 4;
            var c = bounds.Center;
            return new SketchRecognitionResult(SketchShapeKind.Circle, confidence, new OvalItem { Rect = new RectD(c.X - r, c.Y - r, 2 * r, 2 * r) });
        }

        var angle = NormalizeQuarter(fit.AngleDegrees);
        if (Math.Abs(angle) <= AxisSnapDegrees)
        {
            return new SketchRecognitionResult(SketchShapeKind.Ellipse, confidence, new OvalItem { Rect = bounds });
        }

        // A tilted ellipse cannot be an axis-aligned oval: keep its shape as a fine polygon.
        var (sin, cos) = Math.SinCos(fit.AngleDegrees * Math.PI / 180);
        var outline = new PointD[32];
        for (var i = 0; i < outline.Length; i++)
        {
            var t = i * 2 * Math.PI / outline.Length;
            var x = fit.RadiusX * Math.Cos(t);
            var y = fit.RadiusY * Math.Sin(t);
            outline[i] = new PointD(fit.Center.X + (x * cos) - (y * sin), fit.Center.Y + (x * sin) + (y * cos));
        }

        return new SketchRecognitionResult(SketchShapeKind.Ellipse, confidence, new PolygonItem { Vertices = outline });
    }

    private static SketchRecognitionResult CreateRectangle(IReadOnlyList<PointD> vertices, double error)
    {
        // Circular mean of the edge directions modulo 90°.
        double sx = 0, sy = 0;
        for (var i = 0; i < 4; i++)
        {
            var d = vertices[(i + 1) % 4] - vertices[i];
            var theta = Math.Atan2(d.Y, d.X) * 4;
            var len = d.Length;
            sx += Math.Cos(theta) * len;
            sy += Math.Sin(theta) * len;
        }

        var angle = Math.Atan2(sy, sx) / 4;
        var (sin, cos) = Math.SinCos(angle);
        // Average the two vertices on each side instead of taking the extremes (hand-drawn corners overshoot).
        var us = vertices.Select(p => (p.X * cos) + (p.Y * sin)).Order().ToArray();
        var vs = vertices.Select(p => (-p.X * sin) + (p.Y * cos)).Order().ToArray();
        var minU = (us[0] + us[1]) / 2;
        var maxU = (us[2] + us[3]) / 2;
        var minV = (vs[0] + vs[1]) / 2;
        var maxV = (vs[2] + vs[3]) / 2;
        var width = maxU - minU;
        var height = maxV - minV;
        var isSquare = Math.Min(width, height) / Math.Max(width, height) >= SquareAspect;
        if (isSquare)
        {
            var side = (width + height) / 2;
            var cu = (minU + maxU) / 2;
            var cv = (minV + maxV) / 2;
            (minU, maxU, minV, maxV) = (cu - (side / 2), cu + (side / 2), cv - (side / 2), cv + (side / 2));
        }

        var kind = isSquare ? SketchShapeKind.Square : SketchShapeKind.Rectangle;
        var confidence = Score(error, PolygonError);
        PointD FromUv(double u, double v) => new((u * cos) - (v * sin), (u * sin) + (v * cos));
        var degrees = angle * 180 / Math.PI;
        if (Math.Abs(degrees) <= AxisSnapDegrees)
        {
            var rect = RectD.BoundingBox([FromUv(minU, minV), FromUv(maxU, maxV)]);
            if (Math.Abs(degrees) > 1e-9)
            {
                // Snap: rebuild from the centre in document axes so a slightly tilted drawing becomes axis-aligned.
                var c = FromUv((minU + maxU) / 2, (minV + maxV) / 2);
                rect = new RectD(c.X - (width / 2), c.Y - (height / 2), width, height);
                if (isSquare)
                {
                    var side = (width + height) / 2;
                    rect = new RectD(c.X - (side / 2), c.Y - (side / 2), side, side);
                }
            }

            return new SketchRecognitionResult(kind, confidence, new RectangleItem { Rect = rect });
        }

        return new SketchRecognitionResult(kind, confidence, new PolygonItem
        {
            Vertices = [FromUv(minU, minV), FromUv(maxU, minV), FromUv(maxU, maxV), FromUv(minU, maxV)],
        });
    }

    private static StarItem? TryConcaveStar(IReadOnlyList<PointD> vertices)
    {
        var n = vertices.Count / 2;
        if (n is < 4 or > StarItem.MaxPointCount)
        {
            return null;
        }

        var c = Centroid(vertices);
        var even = Enumerable.Range(0, n).Select(i => vertices[2 * i].DistanceTo(c)).ToArray();
        var odd = Enumerable.Range(0, n).Select(i => vertices[(2 * i) + 1].DistanceTo(c)).ToArray();
        var outerIsEven = even.Average() >= odd.Average();
        var outer = outerIsEven ? even : odd;
        var inner = outerIsEven ? odd : even;
        if (outer.Min() <= inner.Max() || inner.Average() / outer.Average() > 0.8 || Cv(outer) > 0.2 || Cv(inner) > 0.25)
        {
            return null;
        }

        var radius = outer.Average();
        var firstOuter = vertices[outerIsEven ? 0 : 1];
        return new StarItem
        {
            Rect = new RectD(c.X - radius, c.Y - radius, 2 * radius, 2 * radius),
            PointCount = n,
            InnerRadiusRatio = inner.Average() / radius,
            RotationDegrees = Math.Atan2(firstOuter.Y - c.Y, firstOuter.X - c.X) * 180 / Math.PI,
        };
    }

    private static StarItem? TryPentagram(IReadOnlyList<PointD> vertices)
    {
        var c = Centroid(vertices);
        var sign = 0;
        for (var i = 0; i < vertices.Count; i++)
        {
            var a = vertices[i] - c;
            var b = vertices[(i + 1) % vertices.Count] - c;
            var step = Math.Atan2((a.X * b.Y) - (a.Y * b.X), (a.X * b.X) + (a.Y * b.Y)) * 180 / Math.PI;
            if (Math.Abs(Math.Abs(step) - 144) > 25)
            {
                return null;
            }

            var s = Math.Sign(step);
            if (sign != 0 && s != sign)
            {
                return null;
            }

            sign = s;
        }

        var distances = vertices.Select(v => v.DistanceTo(c)).ToArray();
        if (Cv(distances) > 0.2)
        {
            return null;
        }

        var radius = distances.Average();
        return new StarItem
        {
            Rect = new RectD(c.X - radius, c.Y - radius, 2 * radius, 2 * radius),
            PointCount = 5,
            InnerRadiusRatio = 0.382,
            RotationDegrees = Math.Atan2(vertices[0].Y - c.Y, vertices[0].X - c.X) * 180 / Math.PI,
        };
    }

    private static bool IsRectangular(IReadOnlyList<PointD> v)
    {
        for (var i = 0; i < 4; i++)
        {
            var angle = AngleBetween(v[(i + 3) % 4] - v[i], v[(i + 1) % 4] - v[i]);
            if (Math.Abs(angle - 90) > 22)
            {
                return false;
            }
        }

        return true;
    }

    private static List<PointD> SimplifyClosed(List<PointD> loop, double epsilon, double size)
    {
        var far = 0;
        var farDistance = 0.0;
        for (var i = 1; i < loop.Count; i++)
        {
            var d = loop[i].DistanceTo(loop[0]);
            if (d > farDistance)
            {
                farDistance = d;
                far = i;
            }
        }

        var firstHalf = loop.Take(far + 1).ToList();
        var secondHalf = loop.Skip(far).Append(loop[0]).ToList();
        var vertices = DouglasPeucker(firstHalf, epsilon).Select(i => firstHalf[i]).ToList();
        var tail = DouglasPeucker(secondHalf, epsilon).Select(i => secondHalf[i]).ToList();
        vertices.AddRange(tail.Skip(1).Take(Math.Max(0, tail.Count - 2)));

        var changed = true;
        while (changed && vertices.Count > 3)
        {
            changed = false;

            // Merge vertices that are very close (hand-drawn corner overshoot) into their midpoint.
            for (var i = 0; i < vertices.Count && vertices.Count > 3; i++)
            {
                var j = (i + 1) % vertices.Count;
                if (vertices[i].DistanceTo(vertices[j]) < 0.08 * size)
                {
                    vertices[i] = new PointD((vertices[i].X + vertices[j].X) / 2, (vertices[i].Y + vertices[j].Y) / 2);
                    vertices.RemoveAt(j);
                    changed = true;
                    break;
                }
            }

            // Drop nearly straight vertices (e.g. the stroke's start in the middle of an edge).
            for (var i = 0; i < vertices.Count && vertices.Count > 3 && !changed; i++)
            {
                var prev = vertices[(i - 1 + vertices.Count) % vertices.Count];
                var next = vertices[(i + 1) % vertices.Count];
                if (AngleBetween(prev - vertices[i], next - vertices[i]) > 155)
                {
                    vertices.RemoveAt(i);
                    changed = true;
                }
            }
        }

        return vertices;
    }

    private static List<int> DouglasPeucker(IReadOnlyList<PointD> points, double epsilon)
    {
        var keep = new bool[points.Count];
        keep[0] = true;
        keep[^1] = true;
        var stack = new Stack<(int Start, int End)>();
        stack.Push((0, points.Count - 1));
        while (stack.Count > 0)
        {
            var (start, end) = stack.Pop();
            var maxDistance = 0.0;
            var index = -1;
            for (var i = start + 1; i < end; i++)
            {
                var d = DistanceToSegment(points[i], points[start], points[end]);
                if (d > maxDistance)
                {
                    maxDistance = d;
                    index = i;
                }
            }

            if (index >= 0 && maxDistance > epsilon)
            {
                keep[index] = true;
                stack.Push((start, index));
                stack.Push((index, end));
            }
        }

        var result = new List<int>();
        for (var i = 0; i < keep.Length; i++)
        {
            if (keep[i])
            {
                result.Add(i);
            }
        }

        return result;
    }

    private static EllipseFit FitEllipse(PointD[] points)
    {
        var c = Centroid(points);
        double sxx = 0, syy = 0, sxy = 0;
        foreach (var p in points)
        {
            var dx = p.X - c.X;
            var dy = p.Y - c.Y;
            sxx += dx * dx;
            syy += dy * dy;
            sxy += dx * dy;
        }

        var angle = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
        var (sin, cos) = Math.SinCos(angle);
        double minU = double.MaxValue, maxU = double.MinValue, minV = double.MaxValue, maxV = double.MinValue;
        foreach (var p in points)
        {
            var u = ((p.X - c.X) * cos) + ((p.Y - c.Y) * sin);
            var v = (-(p.X - c.X) * sin) + ((p.Y - c.Y) * cos);
            minU = Math.Min(minU, u);
            maxU = Math.Max(maxU, u);
            minV = Math.Min(minV, v);
            maxV = Math.Max(maxV, v);
        }

        var rx = (maxU - minU) / 2;
        var ry = (maxV - minV) / 2;
        if (rx < 1e-9 || ry < 1e-9)
        {
            return new EllipseFit(c, 1, 1, 0, double.PositiveInfinity);
        }

        var cu = (maxU + minU) / 2;
        var cv = (maxV + minV) / 2;
        var error = points.Average(p =>
        {
            var u = (((p.X - c.X) * cos) + ((p.Y - c.Y) * sin) - cu) / rx;
            var v = ((-(p.X - c.X) * sin) + ((p.Y - c.Y) * cos) - cv) / ry;
            return Math.Abs(Math.Sqrt((u * u) + (v * v)) - 1);
        });
        var center = new PointD(c.X + (cu * cos) - (cv * sin), c.Y + (cu * sin) + (cv * cos));
        return new EllipseFit(center, rx, ry, angle * 180 / Math.PI, error);
    }

    private static double AbsoluteTurning(IReadOnlyList<PointD> closed)
    {
        var total = 0.0;
        for (var i = 0; i < closed.Count; i++)
        {
            var a = closed[i] - closed[(i - 1 + closed.Count) % closed.Count];
            var b = closed[(i + 1) % closed.Count] - closed[i];
            total += Math.Abs(Math.Atan2((a.X * b.Y) - (a.Y * b.X), (a.X * b.X) + (a.Y * b.Y)));
        }

        return total;
    }

    private static PointD[] Resample(List<PointD> points, int count)
    {
        var total = PathLength(points);
        var step = total / (count - 1);
        var result = new PointD[count];
        result[0] = points[0];
        var filled = 1;
        var accumulated = 0.0;
        for (var i = 1; i < points.Count && filled < count; i++)
        {
            var a = points[i - 1];
            var b = points[i];
            var segment = a.DistanceTo(b);
            while (segment > 0 && accumulated + segment >= step * filled && filled < count)
            {
                var t = ((step * filled) - accumulated) / segment;
                result[filled++] = new PointD(a.X + ((b.X - a.X) * t), a.Y + ((b.Y - a.Y) * t));
            }

            accumulated += segment;
        }

        while (filled < count)
        {
            result[filled++] = points[^1];
        }

        return result;
    }

    private static List<PointD> Deduplicate(IEnumerable<PointD> points)
    {
        var result = new List<PointD>();
        foreach (var p in points)
        {
            if (result.Count == 0 || !result[^1].IsNear(p, 1e-9))
            {
                result.Add(p);
            }
        }

        return result;
    }

    private static double PathLength(IReadOnlyList<PointD> points)
    {
        var length = 0.0;
        for (var i = 1; i < points.Count; i++)
        {
            length += points[i - 1].DistanceTo(points[i]);
        }

        return length;
    }

    private static double DistanceToSegment(PointD p, PointD a, PointD b)
    {
        var ab = b - a;
        var lengthSquared = (ab.X * ab.X) + (ab.Y * ab.Y);
        if (lengthSquared < 1e-24)
        {
            return p.DistanceTo(a);
        }

        var t = Math.Clamp((((p.X - a.X) * ab.X) + ((p.Y - a.Y) * ab.Y)) / lengthSquared, 0, 1);
        return p.DistanceTo(new PointD(a.X + (ab.X * t), a.Y + (ab.Y * t)));
    }

    private static double DistanceToPolygon(PointD p, IReadOnlyList<PointD> polygon)
    {
        var best = double.MaxValue;
        for (var i = 0; i < polygon.Count; i++)
        {
            best = Math.Min(best, DistanceToSegment(p, polygon[i], polygon[(i + 1) % polygon.Count]));
        }

        return best;
    }

    private static double AngleBetween(PointD a, PointD b)
    {
        var la = a.Length;
        var lb = b.Length;
        if (la < 1e-12 || lb < 1e-12)
        {
            return 180;
        }

        return Math.Acos(Math.Clamp(((a.X * b.X) + (a.Y * b.Y)) / (la * lb), -1, 1)) * 180 / Math.PI;
    }

    private static PointD Centroid(IReadOnlyList<PointD> points)
    {
        double x = 0, y = 0;
        foreach (var p in points)
        {
            x += p.X;
            y += p.Y;
        }

        return new PointD(x / points.Count, y / points.Count);
    }

    private static double Cv(double[] values)
    {
        var mean = values.Average();
        if (mean <= 0)
        {
            return double.PositiveInfinity;
        }

        var variance = values.Average(v => (v - mean) * (v - mean));
        return Math.Sqrt(variance) / mean;
    }

    private static double NormalizeQuarter(double degrees)
    {
        var d = degrees % 90;
        if (d > 45)
        {
            d -= 90;
        }
        else if (d < -45)
        {
            d += 90;
        }

        return d;
    }

    private static double Score(double error, double threshold)
        => Math.Clamp(1 - (0.5 * error / threshold), 0.5, 1);

    private static SketchRecognitionResult Freehand(double confidence) => new(SketchShapeKind.Freehand, confidence, null);

    private readonly record struct EllipseFit(PointD Center, double RadiusX, double RadiusY, double AngleDegrees, double Error);
}
