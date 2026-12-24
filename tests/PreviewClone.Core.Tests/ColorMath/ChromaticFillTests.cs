using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.ColorMath;

/// <summary>M2-DESIGN §3 bucket 3: the chromatic-fill qualification rules, fill-rule areas and the region contract.</summary>
public sealed class ChromaticFillTests
{
    private const double LetterArea = 612.0 * 792.0;

    [Fact]
    public void Parameters_HaveTheDesignDefaults_AndValidate()
    {
        var p = DarkAppearanceParameters.Default;
        Assert.True(p.PreserveChromaticFills);
        Assert.Equal(0.035, p.ChromaticFillMinChroma);
        Assert.Equal(0.0005, p.ChromaticFillMinAreaFraction);
        Assert.Equal(0.6, p.ChromaticFillMaxAreaFraction);
        Assert.False((p with { PreserveChromaticFills = false }).PreserveChromaticFills);
        Assert.Throws<ArgumentOutOfRangeException>(() => p with { ChromaticFillMinChroma = -0.01 });
        Assert.Throws<ArgumentOutOfRangeException>(() => p with { ChromaticFillMinChroma = double.NaN });
        Assert.Throws<ArgumentOutOfRangeException>(() => p with { ChromaticFillMinAreaFraction = 1.5 });
        Assert.Throws<ArgumentOutOfRangeException>(() => p with { ChromaticFillMaxAreaFraction = -0.1 });
    }

    [Theory]
    [InlineData(0xA8, 0xD0, 0xE0)] // light blue of the macOS reference diagram
    [InlineData(0x8F, 0xC7, 0xDB)] // light blue of the dark-reference sample
    [InlineData(0xCC, 0x87, 0x33)] // orange box
    [InlineData(0xFF, 0xED, 0x59)] // highlight yellow
    [InlineData(0x29, 0x6B, 0xC7)] // dark table-header blue
    public void ChromaticColours_AreAboveTheChromaThreshold(byte r, byte g, byte b)
    {
        var colour = new ColorRgba(r, g, b, 255);
        Assert.True(ChromaticFillClassifier.Chroma(colour) >= DarkAppearanceParameters.DefaultChromaticFillMinChroma, $"chroma {ChromaticFillClassifier.Chroma(colour)}");
        Assert.True(ChromaticFillClassifier.IsChromatic(colour));
    }

    [Theory]
    [InlineData(0x80, 0x80, 0x80)] // mid grey
    [InlineData(0x5C, 0x61, 0x61)] // grey VM box (slightly green-tinted neutral)
    [InlineData(0x0D, 0x0D, 0x0D)] // near-black App box
    [InlineData(0xFF, 0xFF, 0xFF)] // white
    [InlineData(0xED, 0xF2, 0xFA)] // near-white table row tint
    [InlineData(0xC8, 0xD0, 0xD4)] // blue-grey
    public void NeutralColours_AreBelowTheChromaThreshold(byte r, byte g, byte b)
    {
        var colour = new ColorRgba(r, g, b, 255);
        Assert.True(ChromaticFillClassifier.Chroma(colour) < DarkAppearanceParameters.DefaultChromaticFillMinChroma, $"chroma {ChromaticFillClassifier.Chroma(colour)}");
        Assert.False(ChromaticFillClassifier.IsChromatic(colour));
    }

    [Fact]
    public void IsChromatic_RequiresHalfOpacity_AndHonoursACustomThreshold()
    {
        var lightBlue = new ColorRgba(0xA8, 0xD0, 0xE0, 255);
        Assert.True(ChromaticFillClassifier.IsChromatic(lightBlue with { A = 128 }));
        Assert.False(ChromaticFillClassifier.IsChromatic(lightBlue with { A = 127 }));
        Assert.False(ChromaticFillClassifier.IsChromatic(lightBlue, DarkAppearanceParameters.Default with { ChromaticFillMinChroma = 0.06 }));
        Assert.True(ChromaticFillClassifier.IsChromatic(new ColorRgba(0x80, 0x80, 0x80, 255), DarkAppearanceParameters.Default with { ChromaticFillMinChroma = 0 }));
    }

    [Theory]
    [InlineData(200, false)] // tiny bullet: below 0.0005 of the page (≈ 242 pt²)
    [InlineData(250, true)]
    [InlineData(100 * 30, true)] // a diagram box
    [InlineData(612 * 792 * 0.59, true)]
    [InlineData(612 * 792 * 0.61, false)] // page-sized background
    [InlineData(612 * 792, false)]
    [InlineData(0, false)]
    public void AreaLimits_ExcludeTinyFillsAndPageSizedBackgrounds(double area, bool expected)
    {
        Assert.Equal(expected, ChromaticFillClassifier.IsAreaInRange(area, LetterArea));
    }

    [Fact]
    public void AreaLimits_AreInclusive_CustomisableAndRejectDegeneratePages()
    {
        var p = DarkAppearanceParameters.Default with { ChromaticFillMinAreaFraction = 0.25, ChromaticFillMaxAreaFraction = 0.5 };
        Assert.True(ChromaticFillClassifier.IsAreaInRange(25, 100, p));
        Assert.True(ChromaticFillClassifier.IsAreaInRange(50, 100, p));
        Assert.False(ChromaticFillClassifier.IsAreaInRange(24.9, 100, p));
        Assert.False(ChromaticFillClassifier.IsAreaInRange(50.1, 100, p));
        Assert.False(ChromaticFillClassifier.IsAreaInRange(10, 0));
        Assert.False(ChromaticFillClassifier.IsAreaInRange(10, double.NaN));
        Assert.False(ChromaticFillClassifier.IsAreaInRange(double.PositiveInfinity, 100));
    }

    [Fact]
    public void Qualifies_NeedsBothAChromaticColourAndAnAreaInRange()
    {
        var lightBlue = new ColorRgba(0xA8, 0xD0, 0xE0, 255);
        var grey = new ColorRgba(0xB0, 0xB0, 0xB0, 255);
        Assert.True(ChromaticFillClassifier.Qualifies(lightBlue, 432 * 112, LetterArea));
        Assert.False(ChromaticFillClassifier.Qualifies(grey, 432 * 112, LetterArea));
        Assert.False(ChromaticFillClassifier.Qualifies(lightBlue, 6 * 6, LetterArea));
        Assert.False(ChromaticFillClassifier.Qualifies(lightBlue, LetterArea, LetterArea));
    }

    [Fact]
    public void FillArea_OfSquareTriangleAndCircle_MatchesGeometry()
    {
        TestSupport.Near(100, ChromaticFillClassifier.FillArea([Square(0, 0, 10, 10)], PdfFillRule.NonZero), 1e-9);
        TestSupport.Near(50, ChromaticFillClassifier.FillArea([[new(0, 0), new(10, 0), new(0, 10)]], PdfFillRule.EvenOdd), 1e-9);
        var circle = Circle(50, 50, 20, 96);
        var polygonArea = 0.5 * 96 * 400 * Math.Sin(2 * Math.PI / 96);
        TestSupport.Near(polygonArea, ChromaticFillClassifier.FillArea([circle], PdfFillRule.NonZero), 1e-6);
    }

    [Fact]
    public void FillArea_OfADonut_DependsOnFillRuleAndWinding()
    {
        var outer = Square(0, 0, 10, 10);
        var innerSame = Square(3, 3, 7, 7);
        var innerReversed = innerSame.AsEnumerable().Reverse().ToArray();

        TestSupport.Near(100, ChromaticFillClassifier.FillArea([outer, innerSame], PdfFillRule.NonZero), 1e-9);
        TestSupport.Near(84, ChromaticFillClassifier.FillArea([outer, innerSame], PdfFillRule.EvenOdd), 1e-9);
        TestSupport.Near(84, ChromaticFillClassifier.FillArea([outer, innerReversed], PdfFillRule.NonZero), 1e-9);
        TestSupport.Near(84, ChromaticFillClassifier.FillArea([outer, innerReversed], PdfFillRule.EvenOdd), 1e-9);
    }

    [Fact]
    public void FillArea_OfASelfIntersectingStar_MatchesAWindingNumberReference()
    {
        PointD[] star = [.. Enumerable.Range(0, 5).Select(k => Polar(50, 50, 40, -90 + (k * 144)))];

        var nonZero = ChromaticFillClassifier.FillArea([star], PdfFillRule.NonZero);
        var evenOdd = ChromaticFillClassifier.FillArea([star], PdfFillRule.EvenOdd);

        TestSupport.Near(ReferenceArea(star, PdfFillRule.NonZero), nonZero, nonZero * 0.01);
        TestSupport.Near(ReferenceArea(star, PdfFillRule.EvenOdd), evenOdd, evenOdd * 0.01);
        Assert.True(nonZero > evenOdd * 1.2, $"non-zero {nonZero} should include the central pentagon (even-odd {evenOdd}).");
    }

    [Fact]
    public void FillArea_IsClipped_AndIgnoresDegenerateRings()
    {
        TestSupport.Near(25, ChromaticFillClassifier.FillArea([Square(0, 0, 10, 10)], PdfFillRule.NonZero, RectD.FromLTRB(5, 5, 20, 20)), 1e-9);
        Assert.Equal(0, ChromaticFillClassifier.FillArea([Square(0, 0, 10, 10)], PdfFillRule.NonZero, RectD.FromLTRB(20, 20, 30, 30)));
        Assert.Equal(0, ChromaticFillClassifier.FillArea([[new(0, 0), new(10, 10)], [new(0, 0), new(5, 0), new(10, 0)]], PdfFillRule.NonZero));
    }

    [Fact]
    public void FromOutline_CopiesRings_AndDerivesBoundsAndQuadClippedToTheClip()
    {
        var ring = new List<PointD>(Square(10, 20, 110, 70));
        var region = PdfImageRegion.FromOutline(3, [ring], PdfFillRule.EvenOdd, RectD.FromLTRB(0, 0, 60, 100));
        ring[0] = new PointD(-500, -500);

        Assert.Equal(3, region.PageIndex);
        Assert.Equal(ImageContentClass.ChromaticFill, region.Class);
        Assert.Equal(PdfFillRule.EvenOdd, region.FillRule);
        Assert.Equal(RectD.FromLTRB(0, 0, 60, 100), region.Clip);
        Assert.Equal(new PointD(10, 20), region.Outline![0][0]);
        TestSupport.Near(RectD.FromLTRB(10, 20, 60, 70), region.Bounds);
        Assert.Equal(new PointD[] { new(10, 20), new(60, 20), new(60, 70), new(10, 70) }, region.Quad);
        Assert.True(region.KeepsOriginalColors);
        Assert.False(region.IsPhoto);
    }

    [Fact]
    public void FromOutline_RejectsNullAndDegenerateOutlines_AndTheQuadContractIsUnchanged()
    {
        Assert.Throws<ArgumentNullException>(() => PdfImageRegion.FromOutline(0, null!, PdfFillRule.NonZero));
        Assert.Throws<ArgumentException>(() => PdfImageRegion.FromOutline(0, [null!], PdfFillRule.NonZero));
        Assert.Throws<ArgumentException>(() => PdfImageRegion.FromOutline(0, [[new(0, 0), new(1, 1)]], PdfFillRule.NonZero));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfImageRegion.FromOutline(-1, [Square(0, 0, 1, 1)], PdfFillRule.NonZero));

        var quad = PdfImageRegion.FromQuad(0, Square(0, 0, 4, 4), ImageContentClass.Monochrome);
        Assert.Null(quad.Outline);
        Assert.Null(quad.Clip);
        Assert.Equal(PdfFillRule.NonZero, quad.FillRule);
        Assert.False(quad.KeepsOriginalColors);
        Assert.Throws<ArgumentOutOfRangeException>(() => quad with { FillRule = (PdfFillRule)7 });
        Assert.Throws<ArgumentException>(() => quad with { Outline = [null!] });
    }

    internal static PointD[] Square(double l, double t, double r, double b) => [new(l, t), new(r, t), new(r, b), new(l, b)];

    internal static PointD[] Circle(double cx, double cy, double radius, int segments)
        => [.. Enumerable.Range(0, segments).Select(k => Polar(cx, cy, radius, k * 360.0 / segments))];

    private static PointD Polar(double cx, double cy, double radius, double degrees)
    {
        var a = degrees * Math.PI / 180;
        return new PointD(cx + (radius * Math.Cos(a)), cy + (radius * Math.Sin(a)));
    }

    // Dense point sampling with an explicit winding-number test (independent of the scanline implementation).
    private static double ReferenceArea(PointD[] polygon, PdfFillRule rule)
    {
        const int N = 600;
        var bounds = RectD.BoundingBox(polygon);
        var dx = bounds.Width / N;
        var dy = bounds.Height / N;
        var inside = 0;
        for (var j = 0; j < N; j++)
        {
            for (var i = 0; i < N; i++)
            {
                var p = new PointD(bounds.Left + ((i + 0.5) * dx), bounds.Top + ((j + 0.5) * dy));
                var w = Winding(polygon, p);
                inside += (rule == PdfFillRule.EvenOdd ? (w & 1) != 0 : w != 0) ? 1 : 0;
            }
        }

        return inside * dx * dy;
    }

    private static int Winding(PointD[] polygon, PointD p)
    {
        var w = 0;
        for (var i = 0; i < polygon.Length; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Length];
            var cross = ((b.X - a.X) * (p.Y - a.Y)) - ((p.X - a.X) * (b.Y - a.Y));
            if (a.Y <= p.Y && b.Y > p.Y && cross > 0)
            {
                w++;
            }
            else if (a.Y > p.Y && b.Y <= p.Y && cross < 0)
            {
                w--;
            }
        }

        return w;
    }
}
