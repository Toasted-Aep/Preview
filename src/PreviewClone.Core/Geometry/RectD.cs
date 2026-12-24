using System.Globalization;

namespace PreviewClone.Core.Geometry;

/// <summary>
/// An axis-aligned rectangle in double precision, described by its origin corner (<see cref="X"/>, <see cref="Y"/>)
/// and its extent. <see cref="Left"/>/<see cref="Top"/> are the minimum coordinates and
/// <see cref="Right"/>/<see cref="Bottom"/> the maximum coordinates of a normalized rectangle, independent of whether
/// the coordinate space is y-down (screen, image) or y-up (PDF user space).
/// </summary>
/// <param name="X">The minimum horizontal coordinate.</param>
/// <param name="Y">The minimum vertical coordinate.</param>
/// <param name="Width">The width (may be negative before <see cref="Normalize"/>).</param>
/// <param name="Height">The height (may be negative before <see cref="Normalize"/>).</param>
public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    /// <summary>An empty rectangle at the origin.</summary>
    public static RectD Empty => default;

    /// <summary>Initializes a new rectangle from an origin and a size.</summary>
    /// <param name="location">The origin corner.</param>
    /// <param name="size">The extent.</param>
    public RectD(PointD location, SizeD size)
        : this(location.X, location.Y, size.Width, size.Height)
    {
    }

    /// <summary>Gets the minimum horizontal coordinate (<see cref="X"/>).</summary>
    public double Left => X;

    /// <summary>Gets the minimum vertical coordinate (<see cref="Y"/>).</summary>
    public double Top => Y;

    /// <summary>Gets the maximum horizontal coordinate (<c>X + Width</c>).</summary>
    public double Right => X + Width;

    /// <summary>Gets the maximum vertical coordinate (<c>Y + Height</c>).</summary>
    public double Bottom => Y + Height;

    /// <summary>Gets the origin corner.</summary>
    public PointD Location => new(X, Y);

    /// <summary>Gets the extent.</summary>
    public SizeD Size => new(Width, Height);

    /// <summary>Gets the center point.</summary>
    public PointD Center => new(X + (Width / 2), Y + (Height / 2));

    /// <summary>Gets a value indicating whether the width or height is not strictly positive (or not a number).</summary>
    public bool IsEmpty => !(Width > 0) || !(Height > 0);

    /// <summary>Gets the corner with the minimum coordinates.</summary>
    public PointD TopLeft => new(Left, Top);

    /// <summary>Gets the corner with maximum X and minimum Y.</summary>
    public PointD TopRight => new(Right, Top);

    /// <summary>Gets the corner with minimum X and maximum Y.</summary>
    public PointD BottomLeft => new(Left, Bottom);

    /// <summary>Gets the corner with the maximum coordinates.</summary>
    public PointD BottomRight => new(Right, Bottom);

    /// <summary>Creates a rectangle from its edges. The result is normalized (edges may be passed in any order).</summary>
    /// <param name="left">The left edge.</param>
    /// <param name="top">The top edge.</param>
    /// <param name="right">The right edge.</param>
    /// <param name="bottom">The bottom edge.</param>
    /// <returns>The rectangle.</returns>
    public static RectD FromLTRB(double left, double top, double right, double bottom)
        => new RectD(left, top, right - left, bottom - top).Normalize();

    /// <summary>Creates the normalized rectangle spanned by two corner points.</summary>
    /// <param name="a">The first corner.</param>
    /// <param name="b">The opposite corner.</param>
    /// <returns>The rectangle.</returns>
    public static RectD FromPoints(PointD a, PointD b) => FromLTRB(a.X, a.Y, b.X, b.Y);

    /// <summary>Returns the bounding box of a set of points, or <see cref="Empty"/> when the sequence is empty.</summary>
    /// <param name="points">The points.</param>
    /// <returns>The bounding rectangle.</returns>
    public static RectD BoundingBox(IEnumerable<PointD> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        var any = false;
        foreach (var p in points)
        {
            any = true;
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        return any ? new RectD(minX, minY, maxX - minX, maxY - minY) : Empty;
    }

    /// <summary>Returns an equivalent rectangle with non-negative width and height.</summary>
    /// <returns>The normalized rectangle.</returns>
    public RectD Normalize()
    {
        var x = X;
        var y = Y;
        var w = Width;
        var h = Height;
        if (w < 0)
        {
            x += w;
            w = -w;
        }

        if (h < 0)
        {
            y += h;
            h = -h;
        }

        return new RectD(x, y, w, h);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="point"/> lies inside the rectangle or on its edges.
    /// </summary>
    /// <param name="point">The point to test.</param>
    /// <returns>Whether the point is contained.</returns>
    public bool Contains(PointD point)
    {
        var r = Normalize();
        return point.X >= r.Left && point.X <= r.Right && point.Y >= r.Top && point.Y <= r.Bottom;
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="other"/> lies entirely inside this rectangle.</summary>
    /// <param name="other">The rectangle to test.</param>
    /// <returns>Whether the rectangle is contained.</returns>
    public bool Contains(RectD other)
    {
        var a = Normalize();
        var b = other.Normalize();
        return b.Left >= a.Left && b.Right <= a.Right && b.Top >= a.Top && b.Bottom <= a.Bottom;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the interiors of the two rectangles overlap (touching edges do not count).
    /// </summary>
    /// <param name="other">The other rectangle.</param>
    /// <returns>Whether the rectangles intersect.</returns>
    public bool IntersectsWith(RectD other)
    {
        var a = Normalize();
        var b = other.Normalize();
        return a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
    }

    /// <summary>Returns the intersection of the two rectangles, or <see cref="Empty"/> when they do not overlap.</summary>
    /// <param name="other">The other rectangle.</param>
    /// <returns>The intersection.</returns>
    public RectD Intersect(RectD other)
    {
        var a = Normalize();
        var b = other.Normalize();
        var left = Math.Max(a.Left, b.Left);
        var top = Math.Max(a.Top, b.Top);
        var right = Math.Min(a.Right, b.Right);
        var bottom = Math.Min(a.Bottom, b.Bottom);
        return right > left && bottom > top ? new RectD(left, top, right - left, bottom - top) : Empty;
    }

    /// <summary>
    /// Returns the smallest rectangle containing both rectangles. <see cref="Empty"/> (the default value) is the
    /// identity, so <c>Empty.Union(r) == r</c>; a degenerate rectangle elsewhere still contributes its location.
    /// </summary>
    /// <param name="other">The other rectangle.</param>
    /// <returns>The union.</returns>
    public RectD Union(RectD other)
    {
        var a = Normalize();
        var b = other.Normalize();
        if (a.IsEmpty && a.Location == PointD.Zero)
        {
            return b;
        }

        if (b.IsEmpty && b.Location == PointD.Zero)
        {
            return a;
        }

        return FromLTRB(Math.Min(a.Left, b.Left), Math.Min(a.Top, b.Top), Math.Max(a.Right, b.Right), Math.Max(a.Bottom, b.Bottom));
    }

    /// <summary>Returns the smallest rectangle containing this rectangle and <paramref name="point"/>.</summary>
    /// <param name="point">The point to include.</param>
    /// <returns>The extended rectangle.</returns>
    public RectD Union(PointD point)
    {
        var a = Normalize();
        return FromLTRB(Math.Min(a.Left, point.X), Math.Min(a.Top, point.Y), Math.Max(a.Right, point.X), Math.Max(a.Bottom, point.Y));
    }

    /// <summary>
    /// Grows the rectangle by <paramref name="dx"/> on the left and right and by <paramref name="dy"/> on the top and
    /// bottom (negative values shrink it; the result never has a negative extent).
    /// </summary>
    /// <param name="dx">The horizontal growth per side.</param>
    /// <param name="dy">The vertical growth per side.</param>
    /// <returns>The inflated rectangle.</returns>
    public RectD Inflate(double dx, double dy)
    {
        var r = Normalize();
        var w = Math.Max(0, r.Width + (2 * dx));
        var h = Math.Max(0, r.Height + (2 * dy));
        return new RectD(r.Center.X - (w / 2), r.Center.Y - (h / 2), w, h);
    }

    /// <summary>Grows the rectangle uniformly by <paramref name="amount"/> on every side.</summary>
    /// <param name="amount">The growth per side.</param>
    /// <returns>The inflated rectangle.</returns>
    public RectD Inflate(double amount) => Inflate(amount, amount);

    /// <summary>Returns the rectangle translated by (<paramref name="dx"/>, <paramref name="dy"/>).</summary>
    /// <param name="dx">The horizontal offset.</param>
    /// <param name="dy">The vertical offset.</param>
    /// <returns>The translated rectangle.</returns>
    public RectD Offset(double dx, double dy) => this with { X = X + dx, Y = Y + dy };

    /// <summary>Returns <see langword="true"/> when all components differ by at most <paramref name="tolerance"/>.</summary>
    /// <param name="other">The rectangle to compare with.</param>
    /// <param name="tolerance">The absolute tolerance per component.</param>
    /// <returns>Whether the rectangles are approximately equal.</returns>
    public bool IsNear(RectD other, double tolerance = 1e-9)
        => Math.Abs(X - other.X) <= tolerance && Math.Abs(Y - other.Y) <= tolerance
           && Math.Abs(Width - other.Width) <= tolerance && Math.Abs(Height - other.Height) <= tolerance;

    /// <inheritdoc />
    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"[{X}, {Y}, {Width} x {Height}]");
}
