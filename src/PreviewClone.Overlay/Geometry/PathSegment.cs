using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Geometry;

/// <summary>The kind of a <see cref="PathSegment"/>.</summary>
public enum PathSegmentKind
{
    /// <summary>Starts a new figure at <see cref="PathSegment.Point"/>.</summary>
    MoveTo,

    /// <summary>A straight line to <see cref="PathSegment.Point"/>.</summary>
    LineTo,

    /// <summary>A quadratic Bezier curve through <see cref="PathSegment.Control1"/> to <see cref="PathSegment.Point"/>.</summary>
    QuadTo,

    /// <summary>A cubic Bezier curve through <see cref="PathSegment.Control1"/> and <see cref="PathSegment.Control2"/> to <see cref="PathSegment.Point"/>.</summary>
    CubicTo,

    /// <summary>
    /// An elliptical arc to <see cref="PathSegment.Point"/> in SVG endpoint parameterisation (radii, x-axis rotation,
    /// large-arc flag, sweep flag). Maps directly to Win2D <c>CanvasPathBuilder.AddArc</c>.
    /// </summary>
    ArcTo,

    /// <summary>Closes the current figure with a straight line to its start point.</summary>
    Close,
}

/// <summary>The rule deciding which regions of a self-overlapping or multi-figure path are filled.</summary>
public enum PathFillRule
{
    /// <summary>A point is inside when a ray from it crosses an odd number of edges (holes for nested figures).</summary>
    EvenOdd,

    /// <summary>A point is inside when the winding number is not zero.</summary>
    NonZero,
}

/// <summary>
/// One renderer-neutral path command. Unused fields are zero. For <see cref="PathSegmentKind.ArcTo"/>,
/// <see cref="SweepPositive"/> means the arc runs in the direction of increasing angle (from +X towards +Y), which is
/// clockwise on a y-down screen; transforms with a negative determinant flip it.
/// </summary>
/// <param name="Kind">The command.</param>
/// <param name="Point">The end point (unused for <see cref="PathSegmentKind.Close"/>).</param>
/// <param name="Control1">The first control point (quadratic and cubic curves).</param>
/// <param name="Control2">The second control point (cubic curves).</param>
/// <param name="RadiusX">The arc's x radius.</param>
/// <param name="RadiusY">The arc's y radius.</param>
/// <param name="RotationDegrees">The arc ellipse's x-axis rotation in degrees (from +X towards +Y).</param>
/// <param name="IsLargeArc">Whether the arc spans more than 180 degrees.</param>
/// <param name="SweepPositive">Whether the arc runs in the positive angle direction.</param>
public readonly record struct PathSegment(
    PathSegmentKind Kind,
    PointD Point,
    PointD Control1 = default,
    PointD Control2 = default,
    double RadiusX = 0,
    double RadiusY = 0,
    double RotationDegrees = 0,
    bool IsLargeArc = false,
    bool SweepPositive = false)
{
    /// <summary>Creates a move-to command.</summary>
    /// <param name="point">The new figure's start.</param>
    /// <returns>The segment.</returns>
    public static PathSegment MoveTo(PointD point) => new(PathSegmentKind.MoveTo, point);

    /// <summary>Creates a line-to command.</summary>
    /// <param name="point">The end point.</param>
    /// <returns>The segment.</returns>
    public static PathSegment LineTo(PointD point) => new(PathSegmentKind.LineTo, point);

    /// <summary>Creates a quadratic Bezier command.</summary>
    /// <param name="control">The control point.</param>
    /// <param name="point">The end point.</param>
    /// <returns>The segment.</returns>
    public static PathSegment QuadTo(PointD control, PointD point) => new(PathSegmentKind.QuadTo, point, control);

    /// <summary>Creates a cubic Bezier command.</summary>
    /// <param name="control1">The first control point.</param>
    /// <param name="control2">The second control point.</param>
    /// <param name="point">The end point.</param>
    /// <returns>The segment.</returns>
    public static PathSegment CubicTo(PointD control1, PointD control2, PointD point) => new(PathSegmentKind.CubicTo, point, control1, control2);

    /// <summary>Creates an elliptical arc command (SVG endpoint parameterisation).</summary>
    /// <param name="point">The end point.</param>
    /// <param name="radiusX">The x radius.</param>
    /// <param name="radiusY">The y radius.</param>
    /// <param name="rotationDegrees">The ellipse rotation.</param>
    /// <param name="isLargeArc">Whether the arc spans more than 180 degrees.</param>
    /// <param name="sweepPositive">Whether the arc runs in the positive angle direction.</param>
    /// <returns>The segment.</returns>
    public static PathSegment ArcTo(PointD point, double radiusX, double radiusY, double rotationDegrees, bool isLargeArc, bool sweepPositive)
        => new(PathSegmentKind.ArcTo, point, default, default, radiusX, radiusY, rotationDegrees, isLargeArc, sweepPositive);

    /// <summary>Creates a close-figure command.</summary>
    /// <returns>The segment.</returns>
    public static PathSegment Close() => new(PathSegmentKind.Close, default);
}
