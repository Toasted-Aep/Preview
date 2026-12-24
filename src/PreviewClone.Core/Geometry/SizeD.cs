using System.Globalization;

namespace PreviewClone.Core.Geometry;

/// <summary>A size in double precision. The unit is defined by the API using it.</summary>
/// <param name="Width">The width.</param>
/// <param name="Height">The height.</param>
public readonly record struct SizeD(double Width, double Height)
{
    /// <summary>A zero size.</summary>
    public static SizeD Empty => default;

    /// <summary>Gets a value indicating whether the width or the height is not strictly positive.</summary>
    public bool IsEmpty => !(Width > 0) || !(Height > 0);

    /// <summary>Gets the area (<c>Width × Height</c>).</summary>
    public double Area => Width * Height;

    /// <summary>Gets the aspect ratio (<c>Width / Height</c>), or 0 when the height is zero.</summary>
    public double AspectRatio => Height == 0 ? 0 : Width / Height;

    /// <summary>Returns the size with width and height exchanged (used for 90°/270° rotations).</summary>
    /// <returns>The transposed size.</returns>
    public SizeD Swap() => new(Height, Width);

    /// <summary>Returns the size scaled uniformly by <paramref name="factor"/>.</summary>
    /// <param name="factor">The scale factor.</param>
    /// <returns>The scaled size.</returns>
    public SizeD Scale(double factor) => new(Width * factor, Height * factor);

    /// <summary>Returns <see langword="true"/> when both dimensions differ by at most <paramref name="tolerance"/>.</summary>
    /// <param name="other">The size to compare with.</param>
    /// <param name="tolerance">The absolute tolerance per dimension.</param>
    /// <returns>Whether the sizes are approximately equal.</returns>
    public bool IsNear(SizeD other, double tolerance = 1e-9)
        => Math.Abs(Width - other.Width) <= tolerance && Math.Abs(Height - other.Height) <= tolerance;

    /// <inheritdoc />
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Width} x {Height}");
}
