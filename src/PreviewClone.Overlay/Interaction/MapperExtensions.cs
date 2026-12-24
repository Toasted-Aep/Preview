using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Interaction;

/// <summary>Screen/document helpers built on <see cref="IDocumentCoordinateMapper"/>.</summary>
public static class MapperExtensions
{
    /// <summary>Returns how many document units one screen pixel covers (geometric mean of both axes).</summary>
    /// <param name="mapper">The mapper.</param>
    /// <returns>Document units per screen pixel.</returns>
    public static double DocumentUnitsPerScreenPixel(this IDocumentCoordinateMapper mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        var det = Math.Abs(mapper.DocumentToScreen.Determinant);
        return det > 0 && double.IsFinite(det) ? 1 / Math.Sqrt(det) : 1;
    }

    /// <summary>Converts a length in screen pixels to document units.</summary>
    /// <param name="mapper">The mapper.</param>
    /// <param name="screenPixels">The length in screen pixels.</param>
    /// <returns>The length in document units.</returns>
    public static double ScreenToDocumentLength(this IDocumentCoordinateMapper mapper, double screenPixels)
        => screenPixels * mapper.DocumentUnitsPerScreenPixel();

    /// <summary>Converts a screen-space offset to the equivalent document-space offset.</summary>
    /// <param name="mapper">The mapper.</param>
    /// <param name="screenDelta">The offset in screen pixels.</param>
    /// <returns>The offset in document units.</returns>
    public static PointD ScreenToDocumentVector(this IDocumentCoordinateMapper mapper, PointD screenDelta)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        return mapper.ScreenToDocument.TransformVector(screenDelta);
    }

    /// <summary>
    /// Returns the unit vector in document space that points visually up on screen (accounts for the PDF y axis, page
    /// rotation and canvas rotation).
    /// </summary>
    /// <param name="mapper">The mapper.</param>
    /// <returns>The document-space "up" direction.</returns>
    public static PointD DocumentUpVector(this IDocumentCoordinateMapper mapper)
    {
        var v = mapper.ScreenToDocumentVector(new PointD(0, -1));
        var length = v.Length;
        return length > 0 ? v * (1 / length) : new PointD(0, -1);
    }

    /// <summary>Returns the document-space angle (degrees, +X towards +Y) that points visually up on screen.</summary>
    /// <param name="mapper">The mapper.</param>
    /// <returns>The angle.</returns>
    public static double DocumentUpAngleDegrees(this IDocumentCoordinateMapper mapper)
    {
        var up = mapper.DocumentUpVector();
        return Math.Atan2(up.Y, up.X) * 180 / Math.PI;
    }

    /// <summary>
    /// Returns the clockwise quarter-turn rotation (0, 90, 180 or 270) that makes text drawn in a y-down local frame read
    /// upright on screen, relative to the document's own visual up (its -Y axis for images, +Y for PDF pages).
    /// </summary>
    /// <param name="mapper">The mapper.</param>
    /// <returns>The rotation in degrees.</returns>
    public static int UprightTextRotationDegrees(this IDocumentCoordinateMapper mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        var yUp = mapper.Space == CoordinateSpaceKind.PdfPagePoints;

        // Local frame "right" in document space before any rotation is +X; local "down" is -Y on y-up pages, +Y otherwise.
        // Find how far the document's +X axis appears rotated on screen.
        var screenRight = mapper.DocumentToScreen.TransformVector(new PointD(1, 0));
        var screenDown = mapper.DocumentToScreen.TransformVector(new PointD(0, yUp ? -1 : 1));
        var mirrored = (screenRight.X * screenDown.Y) - (screenRight.Y * screenDown.X) < 0;
        var angle = Math.Atan2(screenRight.Y, screenRight.X) * 180 / Math.PI;
        if (mirrored)
        {
            angle = -angle;
        }

        // Text must be counter-rotated by the angle the page appears rotated.
        var quarter = (int)Math.Round(-angle / 90.0, MidpointRounding.AwayFromZero);
        return (((quarter % 4) + 4) % 4) * 90;
    }

    /// <summary>
    /// Snaps <paramref name="point"/> so that the screen-space direction from <paramref name="anchor"/> is a multiple of
    /// <paramref name="stepDegrees"/> (45 by default), keeping the projected screen distance.
    /// </summary>
    /// <param name="mapper">The mapper (snapping is visual, so it is done on screen).</param>
    /// <param name="anchor">The fixed point in document units.</param>
    /// <param name="point">The moving point in document units.</param>
    /// <param name="stepDegrees">The angle step.</param>
    /// <returns>The snapped point in document units.</returns>
    public static PointD SnapAngle(this IDocumentCoordinateMapper? mapper, PointD anchor, PointD point, double stepDegrees = 45)
    {
        var toScreen = mapper?.DocumentToScreen ?? Matrix2D.Identity;
        var a = toScreen.Transform(anchor);
        var p = toScreen.Transform(point);
        var d = p - a;
        var length = d.Length;
        if (length < 1e-12)
        {
            return point;
        }

        var step = stepDegrees * Math.PI / 180;
        var angle = Math.Round(Math.Atan2(d.Y, d.X) / step) * step;
        var (sin, cos) = Math.SinCos(angle);
        var projected = (d.X * cos) + (d.Y * sin);
        var snapped = new PointD(a.X + (projected * cos), a.Y + (projected * sin));
        return mapper is null ? snapped : mapper.ToDocument(snapped);
    }
}
