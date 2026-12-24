using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Geometry;

/// <summary>A fluent builder for <see cref="OverlayPath"/>.</summary>
public sealed class OverlayPathBuilder
{
    private readonly List<PathSegment> _segments = [];
    private bool _figureOpen;

    /// <summary>Starts a new figure.</summary>
    /// <param name="point">The start point.</param>
    /// <returns>This builder.</returns>
    public OverlayPathBuilder MoveTo(PointD point)
    {
        _segments.Add(PathSegment.MoveTo(point));
        _figureOpen = true;
        return this;
    }

    /// <summary>Adds a straight line.</summary>
    /// <param name="point">The end point.</param>
    /// <returns>This builder.</returns>
    public OverlayPathBuilder LineTo(PointD point)
    {
        EnsureFigure();
        _segments.Add(PathSegment.LineTo(point));
        return this;
    }

    /// <summary>Adds a quadratic Bezier curve.</summary>
    /// <param name="control">The control point.</param>
    /// <param name="point">The end point.</param>
    /// <returns>This builder.</returns>
    public OverlayPathBuilder QuadTo(PointD control, PointD point)
    {
        EnsureFigure();
        _segments.Add(PathSegment.QuadTo(control, point));
        return this;
    }

    /// <summary>Adds a cubic Bezier curve.</summary>
    /// <param name="control1">The first control point.</param>
    /// <param name="control2">The second control point.</param>
    /// <param name="point">The end point.</param>
    /// <returns>This builder.</returns>
    public OverlayPathBuilder CubicTo(PointD control1, PointD control2, PointD point)
    {
        EnsureFigure();
        _segments.Add(PathSegment.CubicTo(control1, control2, point));
        return this;
    }

    /// <summary>Adds an elliptical arc (SVG endpoint parameterisation).</summary>
    /// <param name="point">The end point.</param>
    /// <param name="radiusX">The x radius.</param>
    /// <param name="radiusY">The y radius.</param>
    /// <param name="rotationDegrees">The ellipse rotation.</param>
    /// <param name="isLargeArc">Whether the arc spans more than 180 degrees.</param>
    /// <param name="sweepPositive">Whether the arc runs in the positive angle direction.</param>
    /// <returns>This builder.</returns>
    public OverlayPathBuilder ArcTo(PointD point, double radiusX, double radiusY, double rotationDegrees, bool isLargeArc, bool sweepPositive)
    {
        EnsureFigure();
        _segments.Add(PathSegment.ArcTo(point, radiusX, radiusY, rotationDegrees, isLargeArc, sweepPositive));
        return this;
    }

    /// <summary>Closes the current figure.</summary>
    /// <returns>This builder.</returns>
    public OverlayPathBuilder Close()
    {
        if (_figureOpen)
        {
            _segments.Add(PathSegment.Close());
            _figureOpen = false;
        }

        return this;
    }

    /// <summary>Adds a closed rectangle figure.</summary>
    /// <param name="rect">The rectangle.</param>
    /// <returns>This builder.</returns>
    public OverlayPathBuilder AddRectangle(RectD rect)
    {
        var r = rect.Normalize();
        return MoveTo(r.TopLeft).LineTo(r.TopRight).LineTo(r.BottomRight).LineTo(r.BottomLeft).Close();
    }

    /// <summary>Adds a closed rounded-rectangle figure (radius limited to half the shorter side).</summary>
    /// <param name="rect">The rectangle.</param>
    /// <param name="radius">The corner radius.</param>
    /// <returns>This builder.</returns>
    public OverlayPathBuilder AddRoundedRectangle(RectD rect, double radius)
    {
        var r = rect.Normalize();
        var cr = Math.Clamp(radius, 0, Math.Min(r.Width, r.Height) / 2);
        if (cr <= 1e-9)
        {
            return AddRectangle(r);
        }

        return MoveTo(new PointD(r.Left + cr, r.Top))
            .LineTo(new PointD(r.Right - cr, r.Top))
            .ArcTo(new PointD(r.Right, r.Top + cr), cr, cr, 0, false, true)
            .LineTo(new PointD(r.Right, r.Bottom - cr))
            .ArcTo(new PointD(r.Right - cr, r.Bottom), cr, cr, 0, false, true)
            .LineTo(new PointD(r.Left + cr, r.Bottom))
            .ArcTo(new PointD(r.Left, r.Bottom - cr), cr, cr, 0, false, true)
            .LineTo(new PointD(r.Left, r.Top + cr))
            .ArcTo(new PointD(r.Left + cr, r.Top), cr, cr, 0, false, true)
            .Close();
    }

    /// <summary>Adds a closed ellipse figure inscribed in <paramref name="rect"/> (two half arcs).</summary>
    /// <param name="rect">The bounding rectangle.</param>
    /// <returns>This builder.</returns>
    public OverlayPathBuilder AddEllipse(RectD rect)
    {
        var r = rect.Normalize();
        var rx = r.Width / 2;
        var ry = r.Height / 2;
        var c = r.Center;
        if (rx <= 0 || ry <= 0)
        {
            return MoveTo(new PointD(r.Left, r.Top)).LineTo(new PointD(r.Right, r.Bottom));
        }

        return MoveTo(new PointD(c.X + rx, c.Y))
            .ArcTo(new PointD(c.X - rx, c.Y), rx, ry, 0, false, true)
            .ArcTo(new PointD(c.X + rx, c.Y), rx, ry, 0, false, true)
            .Close();
    }

    /// <summary>Adds a closed circle figure.</summary>
    /// <param name="center">The centre.</param>
    /// <param name="radius">The radius.</param>
    /// <returns>This builder.</returns>
    public OverlayPathBuilder AddCircle(PointD center, double radius)
        => AddEllipse(new RectD(center.X - radius, center.Y - radius, 2 * radius, 2 * radius));

    /// <summary>Adds a polyline (open) or polygon (closed) figure.</summary>
    /// <param name="points">The points.</param>
    /// <param name="closed">Whether to close the figure.</param>
    /// <returns>This builder.</returns>
    public OverlayPathBuilder AddPolyline(IReadOnlyList<PointD> points, bool closed)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count == 0)
        {
            return this;
        }

        MoveTo(points[0]);
        for (var i = 1; i < points.Count; i++)
        {
            LineTo(points[i]);
        }

        return closed ? Close() : this;
    }

    /// <summary>Builds the path.</summary>
    /// <param name="fillRule">The fill rule.</param>
    /// <returns>The path.</returns>
    public OverlayPath Build(PathFillRule fillRule = PathFillRule.NonZero) => new(_segments, fillRule);

    private void EnsureFigure()
    {
        if (_segments.Count == 0)
        {
            throw new InvalidOperationException("Call MoveTo before adding drawing commands.");
        }
    }
}
