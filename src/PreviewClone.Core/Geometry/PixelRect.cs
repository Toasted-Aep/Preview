using System.Globalization;

namespace PreviewClone.Core.Geometry;

/// <summary>An integer rectangle in pixel space (top-left origin, y-down).</summary>
/// <param name="X">The left pixel column.</param>
/// <param name="Y">The top pixel row.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    /// <summary>An empty rectangle at the origin.</summary>
    public static PixelRect Empty => default;

    /// <summary>Gets the exclusive right column (<c>X + Width</c>).</summary>
    public int Right => X + Width;

    /// <summary>Gets the exclusive bottom row (<c>Y + Height</c>).</summary>
    public int Bottom => Y + Height;

    /// <summary>Gets a value indicating whether the width or height is not strictly positive.</summary>
    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>Gets the number of pixels covered.</summary>
    public long Area => IsEmpty ? 0 : (long)Width * Height;

    /// <summary>Returns <see langword="true"/> when pixel (<paramref name="x"/>, <paramref name="y"/>) is inside.</summary>
    /// <param name="x">The pixel column.</param>
    /// <param name="y">The pixel row.</param>
    /// <returns>Whether the pixel is contained.</returns>
    public bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;

    /// <summary>Returns <see langword="true"/> when <paramref name="other"/> lies entirely inside this rectangle.</summary>
    /// <param name="other">The rectangle to test.</param>
    /// <returns>Whether the rectangle is contained.</returns>
    public bool Contains(PixelRect other)
        => other.X >= X && other.Y >= Y && other.Right <= Right && other.Bottom <= Bottom;

    /// <summary>Returns the intersection, or <see cref="Empty"/> when the rectangles do not overlap.</summary>
    /// <param name="other">The other rectangle.</param>
    /// <returns>The intersection.</returns>
    public PixelRect Intersect(PixelRect other)
    {
        var left = Math.Max(X, other.X);
        var top = Math.Max(Y, other.Y);
        var right = Math.Min(Right, other.Right);
        var bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top ? new PixelRect(left, top, right - left, bottom - top) : Empty;
    }

    /// <summary>Converts to a <see cref="RectD"/>.</summary>
    /// <returns>The equivalent double-precision rectangle.</returns>
    public RectD ToRectD() => new(X, Y, Width, Height);

    /// <summary>
    /// Returns the smallest pixel rectangle that fully covers <paramref name="rect"/> (edges rounded outwards).
    /// Values within 1e-6 of an integer are snapped first so that exact pixel rectangles survive round-trips.
    /// </summary>
    /// <param name="rect">The rectangle to cover.</param>
    /// <returns>The covering pixel rectangle.</returns>
    public static PixelRect FromRectOutward(RectD rect)
    {
        var r = rect.Normalize();
        var left = (int)Math.Floor(Snap(r.Left));
        var top = (int)Math.Floor(Snap(r.Top));
        var right = (int)Math.Ceiling(Snap(r.Right));
        var bottom = (int)Math.Ceiling(Snap(r.Bottom));
        return new PixelRect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    /// <summary>Returns the pixel rectangle whose edges are the rounded edges of <paramref name="rect"/>.</summary>
    /// <param name="rect">The rectangle to round.</param>
    /// <returns>The rounded pixel rectangle.</returns>
    public static PixelRect FromRectRounded(RectD rect)
    {
        var r = rect.Normalize();
        var left = (int)Math.Round(r.Left, MidpointRounding.AwayFromZero);
        var top = (int)Math.Round(r.Top, MidpointRounding.AwayFromZero);
        var right = (int)Math.Round(r.Right, MidpointRounding.AwayFromZero);
        var bottom = (int)Math.Round(r.Bottom, MidpointRounding.AwayFromZero);
        return new PixelRect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private static double Snap(double v)
    {
        var rounded = Math.Round(v);
        return Math.Abs(v - rounded) < 1e-6 ? rounded : v;
    }

    /// <inheritdoc />
    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"[{X}, {Y}, {Width} x {Height}]");
}
