namespace PreviewClone.Core.Geometry;

/// <summary>The EXIF/TIFF <c>Orientation</c> tag (0x0112): how stored pixels must be transformed for display.</summary>
public enum ExifOrientation
{
    /// <summary>Row 0 is the visual top, column 0 the visual left (no transform).</summary>
    Normal = 1,

    /// <summary>Mirrored horizontally.</summary>
    FlipHorizontal = 2,

    /// <summary>Rotated 180°.</summary>
    Rotate180 = 3,

    /// <summary>Mirrored vertically.</summary>
    FlipVertical = 4,

    /// <summary>Mirrored across the main (top-left to bottom-right) diagonal.</summary>
    Transpose = 5,

    /// <summary>The stored image must be rotated 90° clockwise for display.</summary>
    Rotate90Clockwise = 6,

    /// <summary>Mirrored across the anti-diagonal (top-right to bottom-left).</summary>
    Transverse = 7,

    /// <summary>The stored image must be rotated 270° clockwise (90° counter-clockwise) for display.</summary>
    Rotate270Clockwise = 8,
}

/// <summary>Helpers that describe how to normalise an <see cref="ExifOrientation"/>.</summary>
public static class ExifOrientationExtensions
{
    /// <summary>
    /// Converts a raw tag value to an orientation; out-of-range values (0, 9+, missing tags) map to
    /// <see cref="ExifOrientation.Normal"/> as recommended by the EXIF specification.
    /// </summary>
    /// <param name="value">The raw tag value.</param>
    /// <returns>The orientation.</returns>
    public static ExifOrientation FromTagValue(int value)
        => value is >= 1 and <= 8 ? (ExifOrientation)value : ExifOrientation.Normal;

    /// <summary>Returns <see langword="true"/> when the value is one of the eight defined orientations.</summary>
    /// <param name="orientation">The orientation.</param>
    /// <returns>Whether it is defined.</returns>
    public static bool IsDefined(this ExifOrientation orientation)
        => orientation is >= ExifOrientation.Normal and <= ExifOrientation.Rotate270Clockwise;

    /// <summary>Returns <see langword="true"/> when the displayed image has width and height exchanged (tags 5–8).</summary>
    /// <param name="orientation">The orientation.</param>
    /// <returns>Whether the dimensions swap.</returns>
    public static bool SwapsDimensions(this ExifOrientation orientation)
        => orientation is ExifOrientation.Transpose or ExifOrientation.Rotate90Clockwise
            or ExifOrientation.Transverse or ExifOrientation.Rotate270Clockwise;

    /// <summary>Returns <see langword="true"/> when pixels must be moved to normalise the orientation.</summary>
    /// <param name="orientation">The orientation.</param>
    /// <returns>Whether a transform is required.</returns>
    public static bool RequiresTransform(this ExifOrientation orientation)
        => orientation.IsDefined() && orientation != ExifOrientation.Normal;

    /// <summary>Returns the displayed (normalised) size of an image stored as <paramref name="storedWidth"/> × <paramref name="storedHeight"/>.</summary>
    /// <param name="orientation">The orientation.</param>
    /// <param name="storedWidth">The stored width in pixels.</param>
    /// <param name="storedHeight">The stored height in pixels.</param>
    /// <returns>The normalised width and height.</returns>
    public static (int Width, int Height) GetNormalizedSize(this ExifOrientation orientation, int storedWidth, int storedHeight)
        => orientation.SwapsDimensions() ? (storedHeight, storedWidth) : (storedWidth, storedHeight);

    /// <summary>
    /// Decomposes the orientation into "optionally mirror horizontally first, then rotate clockwise by N quarter turns",
    /// the sequence an image transform service applies to normalise stored pixels.
    /// </summary>
    /// <param name="orientation">The orientation.</param>
    /// <returns>The flip flag and the number of clockwise quarter turns (0..3).</returns>
    public static (bool FlipHorizontalFirst, int QuarterTurnsClockwise) ToFlipThenRotate(this ExifOrientation orientation)
        => orientation switch
        {
            ExifOrientation.FlipHorizontal => (true, 0),
            ExifOrientation.Rotate180 => (false, 2),
            ExifOrientation.FlipVertical => (true, 2),
            ExifOrientation.Transpose => (true, 3),
            ExifOrientation.Rotate90Clockwise => (false, 1),
            ExifOrientation.Transverse => (true, 1),
            ExifOrientation.Rotate270Clockwise => (false, 3),
            _ => (false, 0),
        };

    /// <summary>
    /// Returns the transform that maps continuous coordinates of the stored image (top-left origin, y-down,
    /// <c>[0, storedWidth] × [0, storedHeight]</c>) to the normalised display image. The pixel with index
    /// (<c>x</c>, <c>y</c>) maps to the pixel whose centre is the transform of (<c>x + 0.5</c>, <c>y + 0.5</c>).
    /// </summary>
    /// <param name="orientation">The orientation.</param>
    /// <param name="storedWidth">The stored width in pixels.</param>
    /// <param name="storedHeight">The stored height in pixels.</param>
    /// <returns>The normalising transform.</returns>
    public static Matrix2D GetNormalizingTransform(this ExifOrientation orientation, double storedWidth, double storedHeight)
    {
        var w = storedWidth;
        var h = storedHeight;
        return orientation switch
        {
            // x' = W - x, y' = y
            ExifOrientation.FlipHorizontal => new Matrix2D(-1, 0, 0, 1, w, 0),

            // x' = W - x, y' = H - y
            ExifOrientation.Rotate180 => new Matrix2D(-1, 0, 0, -1, w, h),

            // x' = x, y' = H - y
            ExifOrientation.FlipVertical => new Matrix2D(1, 0, 0, -1, 0, h),

            // x' = y, y' = x
            ExifOrientation.Transpose => new Matrix2D(0, 1, 1, 0, 0, 0),

            // x' = H - y, y' = x
            ExifOrientation.Rotate90Clockwise => new Matrix2D(0, 1, -1, 0, h, 0),

            // x' = H - y, y' = W - x
            ExifOrientation.Transverse => new Matrix2D(0, -1, -1, 0, h, w),

            // x' = y, y' = W - x
            ExifOrientation.Rotate270Clockwise => new Matrix2D(0, -1, 1, 0, 0, w),

            _ => Matrix2D.Identity,
        };
    }

    /// <summary>
    /// Maps a stored pixel index to the pixel index it occupies in the normalised image (useful for CPU remapping).
    /// </summary>
    /// <param name="orientation">The orientation.</param>
    /// <param name="x">The stored pixel column.</param>
    /// <param name="y">The stored pixel row.</param>
    /// <param name="storedWidth">The stored width in pixels.</param>
    /// <param name="storedHeight">The stored height in pixels.</param>
    /// <returns>The normalised pixel column and row.</returns>
    public static (int X, int Y) MapStoredPixel(this ExifOrientation orientation, int x, int y, int storedWidth, int storedHeight)
        => orientation switch
        {
            ExifOrientation.FlipHorizontal => (storedWidth - 1 - x, y),
            ExifOrientation.Rotate180 => (storedWidth - 1 - x, storedHeight - 1 - y),
            ExifOrientation.FlipVertical => (x, storedHeight - 1 - y),
            ExifOrientation.Transpose => (y, x),
            ExifOrientation.Rotate90Clockwise => (storedHeight - 1 - y, x),
            ExifOrientation.Transverse => (storedHeight - 1 - y, storedWidth - 1 - x),
            ExifOrientation.Rotate270Clockwise => (y, storedWidth - 1 - x),
            _ => (x, y),
        };
}
