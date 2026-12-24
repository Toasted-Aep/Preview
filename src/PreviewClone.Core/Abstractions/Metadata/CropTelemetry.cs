using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Metadata;

/// <summary>Live selection/crop telemetry values (Inspector Crop tab), measured from the top-left of the document.</summary>
/// <param name="Left">The distance from the left edge.</param>
/// <param name="Top">The distance from the top edge.</param>
/// <param name="Width">The selection width.</param>
/// <param name="Height">The selection height.</param>
/// <param name="Unit">The unit of all four values.</param>
public readonly record struct CropTelemetryValues(double Left, double Top, double Width, double Height, LengthUnit Unit);

/// <summary>
/// Pure conversion between a selection rectangle in document units and Left/Top/Width/Height in any
/// <see cref="LengthUnit"/>. Percent values are relative to the document width (Left, Width) and height (Top, Height).
/// </summary>
public sealed class CropTelemetry
{
    /// <summary>
    /// Computes telemetry for a selection in a top-left-origin, y-down document space measured in pixels at
    /// <paramref name="dpiX"/> × <paramref name="dpiY"/>.
    /// </summary>
    /// <param name="selection">The selection in document pixels.</param>
    /// <param name="documentSize">The document size in pixels (percent basis).</param>
    /// <param name="dpiX">The horizontal resolution.</param>
    /// <param name="dpiY">The vertical resolution.</param>
    /// <param name="unit">The output unit.</param>
    /// <returns>The telemetry values.</returns>
    public CropTelemetryValues Compute(RectD selection, SizeD documentSize, double dpiX, double dpiY, LengthUnit unit)
    {
        var r = selection.Normalize();
        return new CropTelemetryValues(
            UnitConverter.FromPixels(r.Left, unit, dpiX, documentSize.Width),
            UnitConverter.FromPixels(r.Top, unit, dpiY, documentSize.Height),
            UnitConverter.FromPixels(r.Width, unit, dpiX, documentSize.Width),
            UnitConverter.FromPixels(r.Height, unit, dpiY, documentSize.Height),
            unit);
    }

    /// <summary>Computes telemetry for an image selection (EXIF-normalised pixels).</summary>
    /// <param name="selectionPixels">The selection in image pixels.</param>
    /// <param name="imageWidth">The image width in pixels.</param>
    /// <param name="imageHeight">The image height in pixels.</param>
    /// <param name="dpiX">The horizontal resolution.</param>
    /// <param name="dpiY">The vertical resolution.</param>
    /// <param name="unit">The output unit.</param>
    /// <returns>The telemetry values.</returns>
    public CropTelemetryValues ComputeForImage(RectD selectionPixels, int imageWidth, int imageHeight, double dpiX, double dpiY, LengthUnit unit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(imageWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(imageHeight);
        return Compute(selectionPixels, new SizeD(imageWidth, imageHeight), dpiX, dpiY, unit);
    }

    /// <summary>
    /// Computes telemetry for a PDF selection given in user space (bottom-left origin). Values are measured on the
    /// displayed (rotated, cropped) page from its top-left corner; pixels are counted at
    /// <paramref name="pixelsPerInch"/> (72 = one pixel per point).
    /// </summary>
    /// <param name="selectionInUserSpace">The selection in PDF user space points.</param>
    /// <param name="page">The page geometry.</param>
    /// <param name="unit">The output unit.</param>
    /// <param name="pixelsPerInch">The resolution used for <see cref="LengthUnit.Pixels"/>.</param>
    /// <returns>The telemetry values.</returns>
    public CropTelemetryValues ComputeForPdfPage(RectD selectionInUserSpace, PdfPageGeometry page, LengthUnit unit, double pixelsPerInch = UnitConverter.PointsPerInch)
    {
        ArgumentNullException.ThrowIfNull(page);
        var scale = pixelsPerInch / UnitConverter.PointsPerInch;
        var display = page.PageToDisplay.TransformBounds(selectionInUserSpace);
        var size = page.DisplaySizePoints;
        return Compute(
            new RectD(display.X * scale, display.Y * scale, display.Width * scale, display.Height * scale),
            new SizeD(size.Width * scale, size.Height * scale),
            pixelsPerInch,
            pixelsPerInch,
            unit);
    }

    /// <summary>Converts telemetry values back to a selection in document pixels (top-left origin).</summary>
    /// <param name="values">The telemetry values.</param>
    /// <param name="documentSize">The document size in pixels (percent basis).</param>
    /// <param name="dpiX">The horizontal resolution.</param>
    /// <param name="dpiY">The vertical resolution.</param>
    /// <returns>The selection rectangle in document pixels.</returns>
    public RectD ToSelection(CropTelemetryValues values, SizeD documentSize, double dpiX, double dpiY)
        => new(
            UnitConverter.ToPixels(values.Left, values.Unit, dpiX, documentSize.Width),
            UnitConverter.ToPixels(values.Top, values.Unit, dpiY, documentSize.Height),
            UnitConverter.ToPixels(values.Width, values.Unit, dpiX, documentSize.Width),
            UnitConverter.ToPixels(values.Height, values.Unit, dpiY, documentSize.Height));

    /// <summary>Converts telemetry values measured on a displayed PDF page back to a selection in user space.</summary>
    /// <param name="values">The telemetry values.</param>
    /// <param name="page">The page geometry.</param>
    /// <param name="pixelsPerInch">The resolution used for <see cref="LengthUnit.Pixels"/>.</param>
    /// <returns>The selection rectangle in PDF user space points.</returns>
    public RectD ToPdfSelection(CropTelemetryValues values, PdfPageGeometry page, double pixelsPerInch = UnitConverter.PointsPerInch)
    {
        ArgumentNullException.ThrowIfNull(page);
        var scale = pixelsPerInch / UnitConverter.PointsPerInch;
        var size = page.DisplaySizePoints;
        var display = ToSelection(values, new SizeD(size.Width * scale, size.Height * scale), pixelsPerInch, pixelsPerInch);
        var displayPoints = new RectD(display.X / scale, display.Y / scale, display.Width / scale, display.Height / scale);
        return page.DisplayToPage.TransformBounds(displayPoints);
    }
}
