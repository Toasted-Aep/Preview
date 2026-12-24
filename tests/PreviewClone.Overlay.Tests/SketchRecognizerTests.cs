using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Model;
using PreviewClone.Overlay.Sketch;

namespace PreviewClone.Overlay.Tests;

public sealed class SketchRecognizerTests
{
    private static readonly double[] Rotations = [0, 30, 75, 160];
    private static readonly double[] Scales = [0.5, 1, 3];

    [Fact]
    public void CleanCorpus_IsRecognisedAtLeastNinetyPercentOfTheTime()
    {
        var (correct, total, failures) = Evaluate(jitter: 0);

        Assert.True(correct >= 0.9 * total, $"{correct}/{total} correct. Misses: {string.Join(", ", failures.Take(12))}");
    }

    [Fact]
    public void NoisyCorpus_IsMostlyRecognised()
    {
        var (correct, total, failures) = Evaluate(jitter: 0.012);

        Assert.True(correct >= 0.75 * total, $"{correct}/{total} correct. Misses: {string.Join(", ", failures.Take(12))}");
    }

    [Fact]
    public void Scribbles_NeverSnapToAShape()
    {
        for (var seed = 1; seed <= 6; seed++)
        {
            var random = new Random(seed);
            var walk = new List<InkPoint> { new(0, 0) };
            for (var i = 0; i < 160; i++)
            {
                var angle = random.NextDouble() * 2 * Math.PI;
                var last = walk[^1];
                walk.Add(new InkPoint(last.X + (Math.Cos(angle) * 12), last.Y + (Math.Sin(angle) * 12)));
            }

            Assert.Equal(SketchShapeKind.Freehand, SketchRecognizer.Default.Recognize(walk).Kind);
        }

        var zigzag = Shapes.Polyline(Enumerable.Range(0, 14).Select(i => new PointD(i * 8, i % 2 == 0 ? 0 : 120)).ToArray(), closed: false, samplesPerEdge: 10);
        Assert.Equal(SketchShapeKind.Freehand, SketchRecognizer.Default.Recognize(zigzag).Kind);
        Assert.Equal(SketchShapeKind.Freehand, SketchRecognizer.Default.Recognize([new InkPoint(1, 1), new InkPoint(2, 2)]).Kind);
    }

    [Fact]
    public void CreateSketch_RetainsRawStrokeConfidenceAndStyle()
    {
        var stroke = Shapes.Ellipse(new PointD(200, 200), 120, 60);
        var style = OverlayStyle.Default with { StrokeWidth = 5 };

        var sketch = SketchRecognizer.Default.CreateSketch(stroke, style, pageIndex: 2);

        Assert.Equal(SketchShapeKind.Ellipse, sketch.RecognizedAs);
        Assert.Equal(stroke.Length, sketch.RawStroke.Count);
        Assert.InRange(sketch.Confidence, 0.01, 1);
        Assert.Equal(2, sketch.PageIndex);
        Assert.Equal(style, sketch.Style);
        var oval = Assert.IsType<OvalItem>(sketch.GetDisplayedItem());
        TestSupport.Near(new RectD(80, 140, 240, 120), oval.Rect, 2);
        Assert.IsType<FreehandItem>((sketch with { ShowRaw = true }).GetDisplayedItem());
    }

    private static (int Correct, int Total, List<string> Failures) Evaluate(double jitter)
    {
        var corpus = new (SketchShapeKind Expected, InkPoint[] Stroke)[]
        {
            (SketchShapeKind.Line, Shapes.Line(new PointD(0, 0), new PointD(200, 0))),
            (SketchShapeKind.Arrow, Shapes.Arrow(new PointD(0, 0), new PointD(200, 0))),
            (SketchShapeKind.Rectangle, Shapes.Rectangle(new RectD(-100, -50, 200, 100))),
            (SketchShapeKind.Square, Shapes.Rectangle(new RectD(-80, -80, 160, 160))),
            (SketchShapeKind.Ellipse, Shapes.Ellipse(default, 110, 50)),
            (SketchShapeKind.Circle, Shapes.Ellipse(default, 90, 90)),
            (SketchShapeKind.Triangle, Shapes.RegularPolygon(default, 100, 3)),
            (SketchShapeKind.Polygon, Shapes.RegularPolygon(default, 100, 6)),
            (SketchShapeKind.Star, Shapes.Star(default, 100)),
        };

        var correct = 0;
        var total = 0;
        var failures = new List<string>();
        var seed = 0;
        foreach (var (expected, stroke) in corpus)
        {
            foreach (var rotation in Rotations)
            {
                foreach (var scale in Scales)
                {
                    var transformed = Shapes.Transform(stroke, rotation, scale, new PointD(400, 300));
                    if (jitter > 0)
                    {
                        transformed = Shapes.Jitter(transformed, jitter * 200 * scale, ++seed);
                    }

                    var actual = SketchRecognizer.Default.Recognize(transformed).Kind;
                    total++;
                    if (actual == expected)
                    {
                        correct++;
                    }
                    else
                    {
                        failures.Add($"{expected}@{rotation}deg x{scale} -> {actual}");
                    }
                }
            }
        }

        return (correct, total, failures);
    }
}
