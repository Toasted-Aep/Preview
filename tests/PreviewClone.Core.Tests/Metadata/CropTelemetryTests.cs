using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.Metadata;

public sealed class CropTelemetryTests
{
    private readonly CropTelemetry _telemetry = new();

    private static void Near(CropTelemetryValues actual, double left, double top, double width, double height, double tolerance = 1e-9)
    {
        TestSupport.Near(left, actual.Left, tolerance);
        TestSupport.Near(top, actual.Top, tolerance);
        TestSupport.Near(width, actual.Width, tolerance);
        TestSupport.Near(height, actual.Height, tolerance);
    }

    [Fact]
    public void Pixels_AreReportedUnchanged()
    {
        var values = _telemetry.ComputeForImage(new RectD(10, 20, 100, 50), 400, 300, 72, 72, LengthUnit.Pixels);

        Assert.Equal(new CropTelemetryValues(10, 20, 100, 50, LengthUnit.Pixels), values);
    }

    [Fact]
    public void Inches_DivideByResolution()
    {
        Near(_telemetry.ComputeForImage(new RectD(100, 50, 400, 200), 1000, 1000, 200, 200, LengthUnit.Inches), 0.5, 0.25, 2, 1);
    }

    [Fact]
    public void Millimetres_UseTwentyFivePointFourPerInch()
    {
        // At 254 dpi one pixel is exactly 0.1 mm.
        Near(_telemetry.ComputeForImage(new RectD(100, 200, 300, 400), 1000, 1000, 254, 254, LengthUnit.Millimeters), 10, 20, 30, 40);
    }

    [Fact]
    public void Centimetres_AndPoints()
    {
        Near(_telemetry.ComputeForImage(new RectD(254, 0, 508, 127), 1000, 1000, 254, 254, LengthUnit.Centimeters), 2.54, 0, 5.08, 1.27);
        Near(_telemetry.ComputeForImage(new RectD(144, 0, 288, 72), 1000, 1000, 144, 144, LengthUnit.Points), 72, 0, 144, 36);
    }

    [Fact]
    public void Percent_IsRelativeToDocumentSize()
    {
        Near(_telemetry.ComputeForImage(new RectD(50, 25, 100, 50), 200, 100, 72, 72, LengthUnit.Percent), 25, 25, 50, 50);
    }

    [Fact]
    public void AnisotropicResolution_UsesPerAxisDpi()
    {
        Near(_telemetry.ComputeForImage(new RectD(100, 200, 100, 200), 1000, 1000, 100, 200, LengthUnit.Inches), 1, 1, 1, 1);
    }

    [Fact]
    public void DragInAnyDirection_IsNormalized()
    {
        var values = _telemetry.ComputeForImage(new RectD(110, 70, -100, -50), 400, 300, 72, 72, LengthUnit.Pixels);

        Assert.Equal(new CropTelemetryValues(10, 20, 100, 50, LengthUnit.Pixels), values);
    }

    [Theory]
    [InlineData(LengthUnit.Pixels)]
    [InlineData(LengthUnit.Percent)]
    [InlineData(LengthUnit.Points)]
    [InlineData(LengthUnit.Inches)]
    [InlineData(LengthUnit.Centimeters)]
    [InlineData(LengthUnit.Millimeters)]
    public void ToSelection_InvertsCompute(LengthUnit unit)
    {
        var selection = new RectD(12.5, 40, 333, 91);
        var size = new SizeD(800, 600);

        var values = _telemetry.Compute(selection, size, 150, 300, unit);
        var back = _telemetry.ToSelection(values, size, 150, 300);

        Assert.Equal(unit, values.Unit);
        TestSupport.Near(selection, back, 1e-9);
    }

    [Fact]
    public void PdfPage_ReportsTopLeftDisplayCoordinates()
    {
        // A selection 1 in from the left and bottom edges of a Letter page, 2 in wide and 1 in tall.
        var values = _telemetry.ComputeForPdfPage(new RectD(72, 72, 144, 72), PdfPageGeometry.Letter, LengthUnit.Inches);

        Near(values, 1, 9, 2, 1);
    }

    [Fact]
    public void PdfPage_RotatedPageSwapsAxes()
    {
        var page = PdfPageGeometry.Letter.WithRotation(PageRotation.Rotate90);

        var values = _telemetry.ComputeForPdfPage(new RectD(72, 72, 144, 72), page, LengthUnit.Points);

        Near(values, 72, 72, 72, 144);
    }

    [Fact]
    public void PdfPage_CropBoxOffsetIsRemoved()
    {
        var page = new PdfPageGeometry(new RectD(0, 0, 612, 792), new RectD(100, 200, 300, 400), PageRotation.None);

        var values = _telemetry.ComputeForPdfPage(new RectD(100, 500, 72, 100), page, LengthUnit.Points);

        // Effective box top is y = 600; the selection's top edge (y = 600) maps to display y = 0.
        Near(values, 0, 0, 72, 100);
    }

    [Fact]
    public void PdfPage_PercentUsesDisplaySize()
    {
        var values = _telemetry.ComputeForPdfPage(new RectD(0, 396, 306, 396), PdfPageGeometry.Letter, LengthUnit.Percent);

        Near(values, 0, 0, 50, 50);
    }

    [Fact]
    public void PdfPage_ToPdfSelectionRoundTrips()
    {
        var page = new PdfPageGeometry(new RectD(0, 0, 612, 792), new RectD(36, 36, 540, 720), PageRotation.Rotate270);
        var selection = new RectD(100, 150, 200, 75);

        var values = _telemetry.ComputeForPdfPage(selection, page, LengthUnit.Millimeters);
        var back = _telemetry.ToPdfSelection(values, page);

        TestSupport.Near(selection, back, 1e-9);
    }

    [Fact]
    public void InvalidImageSize_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _telemetry.ComputeForImage(new RectD(0, 0, 1, 1), 0, 10, 72, 72, LengthUnit.Pixels));
        Assert.Throws<ArgumentNullException>(() => _telemetry.ComputeForPdfPage(RectD.Empty, null!, LengthUnit.Points));
    }
}
