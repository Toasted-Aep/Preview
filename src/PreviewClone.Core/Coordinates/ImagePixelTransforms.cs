using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Coordinates;

/// <summary>
/// The transforms that raster geometry edits apply to image pixel space (y-down, origin top-left), so vector markup in
/// pixel coordinates can follow the pixels through rotate, flip, crop and resize.
/// </summary>
public static class ImagePixelTransforms
{
    /// <summary>Returns the mapping of a rotation by quarter turns (positive = clockwise, as <see cref="IImageTransformService.Rotate90"/>).</summary>
    /// <param name="quarterTurnsClockwise">The quarter turns (any integer; taken modulo 4).</param>
    /// <param name="width">The source width in pixels.</param>
    /// <param name="height">The source height in pixels.</param>
    /// <returns>The source-to-result pixel transform.</returns>
    public static Matrix2D Rotate(int quarterTurnsClockwise, double width, double height) => (((quarterTurnsClockwise % 4) + 4) % 4) switch
    {
        1 => new Matrix2D(0, 1, -1, 0, height, 0),
        2 => new Matrix2D(-1, 0, 0, -1, width, height),
        3 => new Matrix2D(0, -1, 1, 0, 0, width),
        _ => Matrix2D.Identity,
    };

    /// <summary>Returns the mapping of a mirror (as <see cref="IImageTransformService.Flip"/>).</summary>
    /// <param name="axis">The axis.</param>
    /// <param name="width">The source width in pixels.</param>
    /// <param name="height">The source height in pixels.</param>
    /// <returns>The source-to-result pixel transform.</returns>
    public static Matrix2D Flip(FlipAxis axis, double width, double height)
        => axis == FlipAxis.Horizontal ? new Matrix2D(-1, 0, 0, 1, width, 0) : new Matrix2D(1, 0, 0, -1, 0, height);

    /// <summary>Returns the mapping of a crop to <paramref name="rect"/> (a translation by its origin).</summary>
    /// <param name="rect">The kept rectangle in source pixels.</param>
    /// <returns>The source-to-result pixel transform.</returns>
    public static Matrix2D Crop(PixelRect rect) => Matrix2D.CreateTranslation(-rect.X, -rect.Y);

    /// <summary>Returns the mapping of a resample from one pixel size to another.</summary>
    /// <param name="fromWidth">The source width.</param>
    /// <param name="fromHeight">The source height.</param>
    /// <param name="toWidth">The result width.</param>
    /// <param name="toHeight">The result height.</param>
    /// <returns>The source-to-result pixel transform.</returns>
    public static Matrix2D Resize(int fromWidth, int fromHeight, int toWidth, int toHeight)
        => Matrix2D.CreateScale((double)toWidth / Math.Max(1, fromWidth), (double)toHeight / Math.Max(1, fromHeight));
}
