using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Imaging;

public sealed class AdjustSizeCalculatorTests
{
    private readonly AdjustSizeCalculator _calc = new();

    private static AdjustSizeRequest Request(int w, int h, double dpi, double width, double height, LengthUnit unit, double? resolution = null)
        => new(w, h, dpi, dpi, width, height, unit, resolution ?? dpi);

    [Fact]
    public void Resample_PixelsProportional_DerivesHeightFromWidth()
    {
        var result = _calc.Calculate(Request(4000, 3000, 300, 2000, 0, LengthUnit.Pixels));

        Assert.Equal((2000, 1500), (result.PixelWidth, result.PixelHeight));
        Assert.Equal((300.0, 300.0), (result.DpiX, result.DpiY));
        Near(2000 / 300.0, result.PrintWidthInches);
        Near(5.0, result.PrintHeightInches);
        Assert.Equal(2000L * 1500 * 4, result.EstimatedBytes);
        Assert.Equal((2000.0, 1500.0), (result.Width, result.Height));
        Assert.True(result.ChangesPixels);
        Assert.False(result.ChangesResolution);
        Assert.False(result.IsNoOp);
    }

    [Fact]
    public void Resample_HeightDriver_DerivesWidthFromHeight()
    {
        var result = _calc.Calculate(Request(4000, 3000, 72, 0, 600, LengthUnit.Pixels) with { Driver = AdjustSizeDriver.Height });

        Assert.Equal((800, 600), (result.PixelWidth, result.PixelHeight));
    }

    [Fact]
    public void Resample_WithoutProportionalLock_UsesBothValues()
    {
        var result = _calc.Calculate(Request(4000, 3000, 72, 1000, 1000, LengthUnit.Pixels) with { ScaleProportionally = false });

        Assert.Equal((1000, 1000), (result.PixelWidth, result.PixelHeight));
    }

    [Fact]
    public void Resample_PercentUnits_ScaleSourcePixels()
    {
        var result = _calc.Calculate(Request(4000, 3000, 72, 50, 50, LengthUnit.Percent));

        Assert.Equal((2000, 1500), (result.PixelWidth, result.PixelHeight));
        Assert.Equal((50.0, 50.0), (result.Width, result.Height));
        Assert.Equal(LengthUnit.Percent, result.Unit);
    }

    [Fact]
    public void Resample_PhysicalUnits_UseTargetResolution()
    {
        var result = _calc.Calculate(Request(3000, 2400, 300, 5, 0, LengthUnit.Inches, resolution: 200));

        Assert.Equal((1000, 800), (result.PixelWidth, result.PixelHeight));
        Assert.Equal((200.0, 200.0), (result.DpiX, result.DpiY));
        Near(5.0, result.Width);
        Near(4.0, result.Height);
        Assert.True(result.ChangesResolution);
    }

    [Fact]
    public void Resample_Centimetres_ConvertThroughInches()
    {
        // 2.54 cm = 1 in = 100 px at 100 dpi.
        var result = _calc.Calculate(Request(1000, 500, 100, 2.54, 0, LengthUnit.Centimeters));

        Assert.Equal((100, 50), (result.PixelWidth, result.PixelHeight));
        Near(2.54, result.Width);
        Near(1.27, result.Height);
    }

    [Fact]
    public void NoResample_KeepsPixelsAndChangesDpiOnly()
    {
        var result = _calc.Calculate(Request(3000, 2400, 300, 5, 0, LengthUnit.Inches) with { Resample = false });

        Assert.Equal((3000, 2400), (result.PixelWidth, result.PixelHeight));
        Near(600, result.DpiX);
        Near(600, result.DpiY);
        Near(5.0, result.PrintWidthInches);
        Near(4.0, result.PrintHeightInches);
        Assert.Equal(3000L * 2400 * 4, result.EstimatedBytes);
        Assert.False(result.ChangesPixels);
        Assert.True(result.ChangesResolution);
    }

    [Fact]
    public void NoResample_HeightDriverInMillimetres()
    {
        // 1000 x 500 px at 100 dpi prints 10 x 5 in; asking for a 63.5 mm (2.5 in) height doubles the resolution.
        var result = _calc.Calculate(Request(1000, 500, 100, 0, 63.5, LengthUnit.Millimeters) with { Resample = false, Driver = AdjustSizeDriver.Height });

        Near(200, result.DpiY);
        Near(127.0, result.Width);
        Near(63.5, result.Height);
        Assert.Equal((1000, 500), (result.PixelWidth, result.PixelHeight));
    }

    [Fact]
    public void NoResample_ResolutionDriver_AppliesResolutionField()
    {
        var result = _calc.Calculate(Request(3000, 2400, 300, 3000, 2400, LengthUnit.Pixels, resolution: 150) with
        {
            Resample = false,
            Driver = AdjustSizeDriver.Resolution,
        });

        Assert.Equal((3000, 2400), (result.PixelWidth, result.PixelHeight));
        Assert.Equal((150.0, 150.0), (result.DpiX, result.DpiY));
        Near(20.0, result.PrintWidthInches);
        Near(16.0, result.PrintHeightInches);
    }

    [Fact]
    public void NoResample_PreservesAnisotropicResolutionRatio()
    {
        var request = new AdjustSizeRequest(1000, 1000, 100, 200, 0, 0, LengthUnit.Pixels, 300) { Resample = false, Driver = AdjustSizeDriver.Resolution };

        var result = _calc.Calculate(request);

        Assert.Equal((300.0, 600.0), (result.DpiX, result.DpiY));
    }

    [Fact]
    public void NoResample_PercentChangesPrintSizeThroughDpi()
    {
        var result = _calc.Calculate(Request(1000, 500, 100, 50, 50, LengthUnit.Percent) with { Resample = false });

        Assert.Equal((1000, 500), (result.PixelWidth, result.PixelHeight));
        Near(200, result.DpiX);
        Near(50, result.Width);
        Near(50, result.Height);
        Near(5.0, result.PrintWidthInches);
    }

    [Fact]
    public void NoResample_UnchangedRequestIsNoOp()
    {
        var result = _calc.Calculate(AdjustSizeRequest.FromSource(640, 480, 72, 72) with { Resample = false });

        Assert.True(result.IsNoOp);
        Assert.Equal((640, 480), (result.PixelWidth, result.PixelHeight));
    }

    [Fact]
    public void FitPreset_ResampleScalesToFitBox()
    {
        var preset = AdjustSizeFitPreset.Standard.Single(p => p.Name.StartsWith("800", StringComparison.Ordinal));

        var landscape = _calc.Calculate(Request(4000, 3000, 72, 0, 0, LengthUnit.Pixels) with { FitPreset = preset });
        var portrait = _calc.Calculate(Request(3000, 4000, 72, 0, 0, LengthUnit.Pixels) with { FitPreset = preset });

        Assert.Equal((800, 600), (landscape.PixelWidth, landscape.PixelHeight));
        Assert.Equal((450, 600), (portrait.PixelWidth, portrait.PixelHeight));
    }

    [Fact]
    public void FitPreset_PhysicalBoxWithResample_UsesResolution()
    {
        var letter = new AdjustSizeFitPreset("Letter", 8.5, 11, LengthUnit.Inches);

        var result = _calc.Calculate(Request(3000, 2000, 300, 0, 0, LengthUnit.Inches) with { FitPreset = letter });

        Assert.Equal((2550, 1700), (result.PixelWidth, result.PixelHeight));
        Near(8.5, result.Width);
    }

    [Fact]
    public void FitPreset_WithoutResample_RaisesDpiUntilPrintFits()
    {
        var a4 = AdjustSizeFitPreset.Standard.Single(p => p.Unit == LengthUnit.Millimeters);

        var result = _calc.Calculate(Request(2550, 3300, 300, 0, 0, LengthUnit.Millimeters) with { FitPreset = a4, Resample = false });

        Assert.Equal((2550, 3300), (result.PixelWidth, result.PixelHeight));
        Near(210 / 25.4, result.PrintWidthInches, 1e-9);
        Assert.True(result.PrintHeightInches <= (297 / 25.4) + 1e-9);
        Near(210, result.Width, 1e-9);
        Assert.False(result.ChangesPixels);
    }

    [Fact]
    public void EstimatedBytes_UsesBytesPerPixelAndFrameCount()
    {
        var request = AdjustSizeRequest.FromSource(100, 50, 72, 72, pixelFormat: PixelFormatKind.Rgba16Float) with { FrameCount = 3 };

        var result = _calc.Calculate(request);

        Assert.Equal(8, request.BytesPerPixel);
        Assert.Equal(100L * 50 * 8 * 3, result.EstimatedBytes);
    }

    [Theory]
    [InlineData(LengthUnit.Pixels, 640, 480)]
    [InlineData(LengthUnit.Percent, 100, 100)]
    [InlineData(LengthUnit.Inches, 640 / 72.0, 480 / 72.0)]
    [InlineData(LengthUnit.Points, 640, 480)]
    [InlineData(LengthUnit.Centimeters, 640 / 72.0 * 2.54, 480 / 72.0 * 2.54)]
    public void FromSource_ProducesNoOpRequestInEveryUnit(LengthUnit unit, double width, double height)
    {
        var request = AdjustSizeRequest.FromSource(640, 480, 72, 72, unit);
        var result = _calc.Calculate(request);

        Near(width, request.Width, 1e-9);
        Near(height, request.Height, 1e-9);
        Assert.True(result.IsNoOp);
        Near(width, result.Width, 1e-9);
        Near(height, result.Height, 1e-9);
    }

    [Fact]
    public void TinyRequests_ClampToOnePixel()
    {
        var result = _calc.Calculate(Request(1000, 10, 72, 0.2, 0, LengthUnit.Pixels));

        Assert.Equal((1, 1), (result.PixelWidth, result.PixelHeight));
    }

    [Fact]
    public void InvalidSourceDpi_FallsBackTo96()
    {
        Assert.Equal(96.0, AdjustSizeCalculator.SanitizeDpi(0));
        Assert.Equal(96.0, AdjustSizeCalculator.SanitizeDpi(double.NaN));
        Assert.Equal(300.0, AdjustSizeCalculator.SanitizeDpi(300));

        var result = _calc.Calculate(new AdjustSizeRequest(96, 96, 0, -1, 1, 1, LengthUnit.Inches, 0));
        Assert.Equal((96, 96), (result.PixelWidth, result.PixelHeight));
    }

    [Fact]
    public void InvalidRequests_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => _calc.Calculate(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => _calc.Calculate(Request(0, 10, 72, 1, 1, LengthUnit.Pixels)));
        Assert.Throws<ArgumentOutOfRangeException>(() => _calc.Calculate(Request(10, 10, 72, -1, 1, LengthUnit.Pixels)));
        Assert.Throws<ArgumentOutOfRangeException>(() => _calc.Calculate(Request(10, 10, 72, double.NaN, 1, LengthUnit.Pixels)));
        Assert.Throws<ArgumentOutOfRangeException>(() => _calc.Calculate(Request(10, 10, 72, 1, 1, LengthUnit.Pixels) with { BytesPerPixel = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => _calc.Calculate(Request(10, 10, 72, 1, 1, LengthUnit.Pixels) with { FrameCount = 0 }));
    }

    [Fact]
    public void StandardPresets_IncludePixelAndPhysicalBoxes()
    {
        Assert.Contains(AdjustSizeFitPreset.Standard, p => p.Unit == LengthUnit.Pixels && p.Width == 1920 && p.Height == 1080);
        Assert.Contains(AdjustSizeFitPreset.Standard, p => p.Unit == LengthUnit.Inches);
        Assert.All(AdjustSizeFitPreset.Standard, p => Assert.True(p.Width > 0 && p.Height > 0));
    }
}
