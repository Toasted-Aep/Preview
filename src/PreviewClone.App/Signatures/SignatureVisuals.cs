using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Geometry;
using Windows.Foundation;

namespace PreviewClone.App.Signatures;

/// <summary>XAML geometry for vault signatures: menu thumbnails and the capture sheet's cleaned-up preview.</summary>
internal static class SignatureVisuals
{
    /// <summary>The statement shown wherever signatures are created or placed (M3-DESIGN §7).</summary>
    public const string VisualSignatureNote = "This places a picture of your signature. It is not a digital (certificate) signature.";

    /// <summary>Builds a filled, non-zero geometry from closed Bézier contours (normalised signature space, y down).</summary>
    /// <param name="contours">The contours.</param>
    /// <param name="scale">The uniform scale applied to every point.</param>
    /// <param name="offset">The offset added after scaling.</param>
    /// <returns>The geometry.</returns>
    public static PathGeometry CreateGeometry(IReadOnlyList<BezierContour> contours, double scale = 1, Point offset = default)
    {
        ArgumentNullException.ThrowIfNull(contours);
        Point Map(PointD p) => new((p.X * scale) + offset.X, (p.Y * scale) + offset.Y);
        var geometry = new PathGeometry { FillRule = FillRule.Nonzero };
        foreach (var contour in contours)
        {
            if (contour.Segments.Count == 0)
            {
                continue;
            }

            var figure = new PathFigure { StartPoint = Map(contour.Segments[0].P0), IsClosed = true, IsFilled = true };
            foreach (var segment in contour.Segments)
            {
                figure.Segments.Add(new BezierSegment { Point1 = Map(segment.P1), Point2 = Map(segment.P2), Point3 = Map(segment.P3) });
            }

            geometry.Figures.Add(figure);
        }

        return geometry;
    }

    /// <summary>Creates a uniformly scaled, centred picture of a signature that fits <paramref name="width"/> × <paramref name="height"/>.</summary>
    /// <param name="signature">The signature.</param>
    /// <param name="width">The available width in DIPs.</param>
    /// <param name="height">The available height in DIPs.</param>
    /// <param name="ink">The ink brush.</param>
    /// <returns>The element.</returns>
    public static FrameworkElement CreateThumbnail(VectorSignature signature, double width, double height, Brush ink)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var contours = signature.GetFillContours();
        var bounds = contours.Count == 0 ? signature.Bounds : contours.Skip(1).Aggregate(contours[0].ControlBounds, (r, c) => r.Union(c.ControlBounds));

        // Scale the geometry itself (normalised units are ~1 high): a Viewbox over a tiny canvas suffers from layout rounding.
        var scale = Math.Min(width / Math.Max(1e-6, bounds.Width), height / Math.Max(1e-6, bounds.Height));
        var offset = new Point(((width - (bounds.Width * scale)) / 2) - (bounds.X * scale), ((height - (bounds.Height * scale)) / 2) - (bounds.Y * scale));
        var host = new Grid { Width = width, Height = height };
        host.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = CreateGeometry(contours, scale, offset), Fill = ink });
        return host;
    }

    private static Point ToPoint(PointD point) => new(point.X, point.Y);
}
