using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Signatures;

namespace PreviewClone.Core.Tests.M3;

public sealed class SignatureGeometryTests
{
    private static readonly DateTimeOffset Created = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CatmullRom_PassesThroughEveryControlPoint()
    {
        PointD[] control = [new(0, 0), new(10, 5), new(20, 0), new(30, 10)];

        var dense = CatmullRom.Interpolate(control, samplesPerSegment: 8);

        Assert.Equal(25, dense.Count);
        for (var i = 0; i < control.Length; i++)
        {
            Assert.Equal(control[i], dense[i * 8]);
        }
    }

    [Fact]
    public void CatmullRom_InterpolatesPressureLinearly()
    {
        StrokePoint[] samples = [new(0, 0, 0), new(10, 0, 1), new(20, 0, 1)];

        var dense = CatmullRom.Interpolate(samples, samplesPerSegment: 4);

        TestSupport.Near(0.5, dense[2].Pressure, 1e-12);
    }

    [Fact]
    public void Fit_ApproximatesAnArcWithinTheErrorBound()
    {
        var arc = Enumerable.Range(0, 200).Select(i => i * Math.PI / 199).Select(a => new PointD(50 * Math.Cos(a), 50 * Math.Sin(a))).ToArray();

        var segments = BezierFitter.Fit(arc, 0.25);

        Assert.InRange(segments.Count, 1, 4);
        Assert.True(BezierFitter.MaxDistance(arc, segments) <= 0.25 + 1e-6);
        Assert.Equal(arc[0], segments[0].P0);
        Assert.Equal(arc[^1], segments[^1].P3);
    }

    [Fact]
    public void Fit_CollinearPointsGiveOneSegment()
    {
        var line = Enumerable.Range(0, 20).Select(i => new PointD(i * 3, i * 1.5)).ToArray();

        Assert.Single(BezierFitter.Fit(line, 0.01));
    }

    [Fact]
    public void FitClosed_CircleIsClosedAccurateAndKeepsItsArea()
    {
        var circle = Enumerable.Range(0, 64).Select(i => i * 2 * Math.PI / 64).Select(a => new PointD(20 * Math.Cos(a), 20 * Math.Sin(a))).ToArray();

        var contour = BezierFitter.FitClosed(circle, 0.05);

        Assert.True(BezierFitter.MaxDistance(circle, contour.Segments) <= 0.05 + 1e-6);
        TestSupport.Near(Math.PI * 400, contour.SignedArea(1e-3), Math.PI * 400 * 0.01);
    }

    [Fact]
    public void FitClosed_KeepsCornersSharp()
    {
        var square = new List<PointD>();
        PointD[] corners = [new(0, 0), new(10, 0), new(10, 10), new(0, 10)];
        for (var c = 0; c < 4; c++)
        {
            for (var k = 0; k < 10; k++)
            {
                var a = corners[c];
                var b = corners[(c + 1) % 4];
                square.Add(a + ((b - a) * (k / 10.0)));
            }
        }

        var contour = BezierFitter.FitClosed(square, 0.01, cornerAngleDegrees: 60);

        foreach (var corner in corners)
        {
            Assert.Contains(contour.Segments, s => s.P0.IsNear(corner, 1e-9));
        }
    }

    [Fact]
    public void StrokeOutliner_WidthFollowsPressureWithRoundCaps()
    {
        var full = StrokeOutliner.Expand(Line(1, 1), baseWidth: 10);
        TestSupport.Near(new RectD(-5, -5, 110, 10), SignatureNormalizer.TightBounds([full]), 0.15);

        var tapered = StrokeOutliner.Expand(Line(0, 1), baseWidth: 10).Flatten(0.01);
        var thin = tapered.Where(p => p.X is > 2 and < 10).Max(p => Math.Abs(p.Y));
        var thick = tapered.Where(p => p.X is > 90 and < 98).Max(p => Math.Abs(p.Y));
        Assert.True(thin < 2.5 && thick > 4.5, $"thin {thin}, thick {thick}");
    }

    [Fact]
    public void StrokeOutliner_SingleSampleIsADot()
    {
        var dot = StrokeOutliner.Expand([new StrokePoint(5, 5, 1)], baseWidth: 4);

        TestSupport.Near(new RectD(3, 3, 4, 4), SignatureNormalizer.TightBounds([dot]), 1e-3);
        TestSupport.Near(3.5, new PressureWidthOptions().Width(10, 0), 1e-12);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PressureWidthOptions(MinFactor: 1.5));
    }

    [Fact]
    public void Normalizer_ScalesInkToHeightOneWithTheBaselineAtThreeQuarters()
    {
        var m = SignatureNormalizer.ComputeTransform(new RectD(10, 20, 200, 50), baselineY: 60);

        TestSupport.Near(new PointD(0, 0.75), m.Transform(new PointD(10, 60)));
        TestSupport.Near(-0.05, m.Transform(new PointD(10, 20)).Y, 1e-12);
        TestSupport.Near(0.95, m.Transform(new PointD(10, 70)).Y, 1e-12);

        var noBaseline = SignatureNormalizer.ComputeTransform(new RectD(10, 20, 200, 50), null);
        TestSupport.Near(new RectD(0, 0, 4, 1), noBaseline.TransformBounds(new RectD(10, 20, 200, 50)));
    }

    [Fact]
    public void EstimateBaseline_IgnoresAscendersAndDescenders()
    {
        IReadOnlyList<PointD>[] strokes =
        [
            [new(0, 100), new(300, 100)],     // body on the writing line
            [new(100, 100), new(100, 40)],    // ascender
            [new(50, 100), new(50, 130)],     // descender
        ];

        TestSupport.Near(100, SignatureNormalizer.EstimateBaseline(strokes)!.Value, 1e-9);
        Assert.Null(SignatureNormalizer.EstimateBaseline([]));
    }

    [Fact]
    public void CreateFromStrokes_SmoothsAndNormalises()
    {
        IReadOnlyList<StrokePoint>[] raw =
        [
            [new(10, 50, 0.3), new(30, 20, 0.6), new(50, 60, 0.9), new(70, 25, 0.5)],
            [new(90, 40), new(120, 45)],
        ];

        var signature = SignatureGeometry.CreateFromStrokes(raw, "  Alex  ", baseWidth: 3, Created);

        Assert.Equal("Alex", signature.Name);
        Assert.Equal(SignatureSource.Drawn, signature.Source);
        Assert.Empty(signature.Outlines);
        TestSupport.Near(1, signature.Bounds.Height, 1e-9);
        TestSupport.Near(0, signature.Bounds.X, 1e-9);
        Assert.Equal(VectorSignature.NormalizedBaseline, signature.Baseline);
        Assert.True(signature.StrokeWidth is > 0 and < 0.2);
        Assert.Equal(2, signature.GetFillContours().Count);
        Assert.Throws<ArgumentException>(() => SignatureGeometry.CreateFromStrokes([[]], "x", 3, Created));
    }

    [Fact]
    public void CreateFromOutlines_NormalisesTracedContours()
    {
        var contour = BezierContour.FromPolygon([new(10, 20), new(60, 20), new(60, 40), new(10, 40)]);

        var signature = SignatureGeometry.CreateFromOutlines([contour], "Scan", SignatureSource.Camera, Created, baselineY: 35);

        TestSupport.Near(new RectD(0, 0, 2.5, 1), signature.Bounds, 1e-9);
        TestSupport.Near(2.5, signature.AspectRatio, 1e-9);
        Assert.Equal(SignatureSource.Camera, signature.Source);
    }

    private static StrokePoint[] Line(double fromPressure, double toPressure)
        => Enumerable.Range(0, 51).Select(i => new StrokePoint(i * 2, 0, fromPressure + ((toPressure - fromPressure) * i / 50.0))).ToArray();
}
