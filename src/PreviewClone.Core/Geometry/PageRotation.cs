namespace PreviewClone.Core.Geometry;

/// <summary>A PDF page rotation (<c>/Rotate</c>): the clockwise angle applied when the page is displayed.</summary>
public enum PageRotation
{
    /// <summary>No rotation.</summary>
    None = 0,

    /// <summary>90° clockwise.</summary>
    Rotate90 = 90,

    /// <summary>180°.</summary>
    Rotate180 = 180,

    /// <summary>270° clockwise (90° counter-clockwise).</summary>
    Rotate270 = 270,
}

/// <summary>Helpers for <see cref="PageRotation"/>.</summary>
public static class PageRotationExtensions
{
    /// <summary>Returns the rotation after adding <paramref name="quarterTurnsClockwise"/> (negative = counter-clockwise).</summary>
    /// <param name="rotation">The current rotation.</param>
    /// <param name="quarterTurnsClockwise">The number of 90° clockwise turns to add.</param>
    /// <returns>The normalized rotation.</returns>
    public static PageRotation Add(this PageRotation rotation, int quarterTurnsClockwise)
        => FromDegrees(rotation.ToDegrees() + (int)(((long)quarterTurnsClockwise % 4) * 90));

    /// <summary>Returns the rotation angle in degrees (0, 90, 180 or 270).</summary>
    /// <param name="rotation">The rotation.</param>
    /// <returns>The angle.</returns>
    public static int ToDegrees(this PageRotation rotation) => (int)rotation;

    /// <summary>Returns the number of clockwise quarter turns (0..3).</summary>
    /// <param name="rotation">The rotation.</param>
    /// <returns>The quarter turns.</returns>
    public static int ToQuarterTurns(this PageRotation rotation) => (int)rotation / 90;

    /// <summary>Returns <see langword="true"/> for 90° and 270°, where displayed width and height are exchanged.</summary>
    /// <param name="rotation">The rotation.</param>
    /// <returns>Whether the dimensions swap.</returns>
    public static bool SwapsDimensions(this PageRotation rotation)
        => rotation is PageRotation.Rotate90 or PageRotation.Rotate270;

    /// <summary>
    /// Converts any multiple of 90 degrees (including negative values and values ≥ 360) to a normalized rotation.
    /// </summary>
    /// <param name="degrees">The angle in degrees.</param>
    /// <returns>The normalized rotation.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="degrees"/> is not a multiple of 90.</exception>
    public static PageRotation FromDegrees(int degrees)
    {
        if (degrees % 90 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(degrees), degrees, "Page rotation must be a multiple of 90 degrees.");
        }

        var normalized = degrees % 360;
        if (normalized < 0)
        {
            normalized += 360;
        }

        return (PageRotation)normalized;
    }

    /// <summary>Attempts to convert an arbitrary angle to a rotation.</summary>
    /// <param name="degrees">The angle in degrees.</param>
    /// <param name="rotation">The normalized rotation when successful.</param>
    /// <returns><see langword="true"/> when <paramref name="degrees"/> is a multiple of 90.</returns>
    public static bool TryFromDegrees(int degrees, out PageRotation rotation)
    {
        if (degrees % 90 != 0)
        {
            rotation = PageRotation.None;
            return false;
        }

        rotation = FromDegrees(degrees);
        return true;
    }
}
