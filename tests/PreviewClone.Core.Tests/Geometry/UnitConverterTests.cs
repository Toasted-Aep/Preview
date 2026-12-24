using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.Geometry;

public sealed class UnitConverterTests
{
    [Theory]
    [InlineData(1.0, LengthUnit.Inches, 300.0, 300.0)]
    [InlineData(2.54, LengthUnit.Centimeters, 300.0, 300.0)]
    [InlineData(25.4, LengthUnit.Millimeters, 96.0, 96.0)]
    [InlineData(72.0, LengthUnit.Points, 150.0, 150.0)]
    [InlineData(123.0, LengthUnit.Pixels, 1.0, 123.0)]
    public void ToPixels_PhysicalUnits(double value, LengthUnit unit, double dpi, double expectedPixels)
    {
        Assert.Equal(expectedPixels, UnitConverter.ToPixels(value, unit, dpi), 9);
    }

    [Fact]
    public void Percent_IsRelativeToBasis()
    {
        Assert.Equal(400, UnitConverter.ToPixels(50, LengthUnit.Percent, 72, 800), 9);
        Assert.Equal(25, UnitConverter.FromPixels(200, LengthUnit.Percent, 72, 800), 9);
        Assert.Throws<ArgumentOutOfRangeException>(() => UnitConverter.FromPixels(200, LengthUnit.Percent, 72, 0));
    }

    [Theory]
    [InlineData(LengthUnit.Pixels)]
    [InlineData(LengthUnit.Percent)]
    [InlineData(LengthUnit.Points)]
    [InlineData(LengthUnit.Inches)]
    [InlineData(LengthUnit.Centimeters)]
    [InlineData(LengthUnit.Millimeters)]
    public void RoundTrip_FromPixelsToPixels(LengthUnit unit)
    {
        const double pixels = 1234.5;
        var value = UnitConverter.FromPixels(pixels, unit, 240, 2000);
        Assert.Equal(pixels, UnitConverter.ToPixels(value, unit, 240, 2000), 9);
    }

    [Fact]
    public void PointsPixelsHelpers()
    {
        Assert.Equal(200, UnitConverter.PointsToPixels(144, 100), 9);
        Assert.Equal(144, UnitConverter.PixelsToPoints(200, 100), 9);
        Assert.Equal(2.54, UnitConverter.Convert(1, LengthUnit.Inches, LengthUnit.Centimeters, 300), 9);
        Assert.Equal(1.0, UnitConverter.ToInches(72, LengthUnit.Points), 12);
        Assert.Equal(25.4, UnitConverter.FromInches(1, LengthUnit.Millimeters), 12);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-72.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidDpi_ThrowsForPhysicalUnits(double dpi)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => UnitConverter.ToPixels(1, LengthUnit.Inches, dpi));
        Assert.Equal(5, UnitConverter.ToPixels(5, LengthUnit.Pixels, dpi));
    }

    [Fact]
    public void ToInches_RejectsNonPhysicalUnits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => UnitConverter.ToInches(1, LengthUnit.Pixels));
        Assert.True(LengthUnit.Millimeters.IsPhysical());
        Assert.False(LengthUnit.Percent.IsPhysical());
        Assert.Equal("cm", LengthUnit.Centimeters.GetSymbol());
    }
}
