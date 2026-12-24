using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Tests;

/// <summary>Shared fixtures: mappers, resolvers, items and assertions.</summary>
internal static class TestSupport
{
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An image mapper; with the defaults one image pixel is one screen pixel.</summary>
    public static ImageCoordinateMapper ImageMapper(int width = 800, int height = 600, double zoom = 1)
    {
        var viewport = new ViewportTransform { Zoom = zoom };
        return new ImageCoordinateMapper(width, height, new RectD(0, 0, width, height), viewport);
    }

    /// <summary>A US Letter PDF page mapper with the given /Rotate (one point is one screen pixel at zoom 1).</summary>
    public static PdfCoordinateMapper PdfMapper(PageRotation rotation = PageRotation.None, double zoom = 1)
    {
        var page = PdfPageGeometry.FromSize(new SizeD(612, 792), rotation);
        var display = page.DisplaySizePoints;
        var viewport = new ViewportTransform { Zoom = zoom };
        return new PdfCoordinateMapper(page, new RectD(0, 0, display.Width, display.Height), viewport);
    }

    public static IOverlayPageResolver Resolver(IDocumentCoordinateMapper mapper, Guid? pageId = null)
        => new SingleSurfacePageResolver(new OverlayPageContext(0, pageId, mapper));

    public static OverlaySceneGraph ImageGraph(params OverlayItem[] items)
    {
        var graph = new OverlaySceneGraph(DocumentKind.Image);
        foreach (var item in items)
        {
            graph.Add(item);
        }

        return graph;
    }

    public static OverlaySceneGraph PdfGraph(params OverlayItem[] items)
    {
        var graph = new OverlaySceneGraph(DocumentKind.Pdf);
        foreach (var item in items)
        {
            graph.Add(item);
        }

        return graph;
    }

    public static ToolController Controller(OverlaySceneGraph graph, IDocumentCoordinateMapper mapper, OverlayTool tool = OverlayTool.Select, TimeProvider? time = null)
        => new(graph, Resolver(mapper), time is null ? null : ToolControllerOptions.Default with { TimeProvider = time }) { Tool = tool };

    /// <summary>Presses, drags through intermediate points and releases.</summary>
    public static ToolResult Drag(ToolController controller, PointD from, PointD to, PointerModifiers modifiers = PointerModifiers.None, int steps = 4)
    {
        controller.PointerPressed(new PointerInput(from, modifiers));
        for (var i = 1; i <= steps; i++)
        {
            var t = (double)i / steps;
            controller.PointerMoved(new PointerInput(new PointD(from.X + ((to.X - from.X) * t), from.Y + ((to.Y - from.Y) * t)), modifiers));
        }

        return controller.PointerReleased(new PointerInput(to, modifiers));
    }

    public static ToolResult Click(ToolController controller, PointD at, PointerModifiers modifiers = PointerModifiers.None, int clickCount = 1)
    {
        controller.PointerPressed(new PointerInput(at, modifiers, ClickCount: clickCount));
        return controller.PointerReleased(new PointerInput(at, modifiers, ClickCount: clickCount));
    }

    public static void Near(PointD expected, PointD actual, double tolerance = 1e-6)
        => Assert.True(expected.IsNear(actual, tolerance), $"Expected {expected} but got {actual} (tolerance {tolerance}).");

    public static void Near(RectD expected, RectD actual, double tolerance = 1e-6)
        => Assert.True(expected.Normalize().IsNear(actual.Normalize(), tolerance), $"Expected {expected} but got {actual} (tolerance {tolerance}).");

    public static void Near(double expected, double actual, double tolerance = 1e-6)
        => Assert.True(Math.Abs(expected - actual) <= tolerance, $"Expected {expected} but got {actual} (tolerance {tolerance}).");

    /// <summary>Creates one representative item of every markup kind (document space, image pixels).</summary>
    public static IReadOnlyList<OverlayItem> AllItemKinds() =>
    [
        new LineItem { Start = new PointD(10, 10), End = new PointD(110, 60) },
        new ArrowItem { Start = new PointD(10, 10), End = new PointD(110, 10), Control = new PointD(60, 50), StartHead = ArrowHeadStyle.Circle },
        new RectangleItem { Rect = new RectD(10, 10, 100, 50) },
        new RoundedRectangleItem { Rect = new RectD(10, 10, 100, 50), CornerRadius = 8 },
        new OvalItem { Rect = new RectD(10, 10, 100, 50) },
        new SpeechBubbleItem { Rect = new RectD(10, 10, 100, 50), TailTip = new PointD(30, 90) },
        new StarItem { Rect = new RectD(10, 10, 100, 100), PointCount = 6, InnerRadiusRatio = 0.4 },
        new PolygonItem { Vertices = [new PointD(10, 10), new PointD(110, 10), new PointD(60, 90)] },
        FreehandItem.FromStroke([new InkPoint(10, 10, 0.2), new InkPoint(40, 30, 0.8), new InkPoint(80, 20, 0.5)]),
        Overlay.Sketch.SketchRecognizer.Default.CreateSketch(Shapes.Rectangle(new RectD(10, 10, 100, 60)), Model.OverlayStyle.Default),
        new TextBoxItem { Rect = new RectD(10, 10, 120, 40), Text = "Hello", FontSize = 18 },
        new StickyNoteItem { Rect = new RectD(10, 10, 24, 24), Contents = "Note body", Author = "Reviewer", IsExpanded = true },
        new LoupeItem { Center = new PointD(60, 60), Radius = 40, Magnification = 2.5 },
        new HighlightMaskItem { Rect = new RectD(10, 10, 100, 50), Shape = SpotlightShape.Ellipse, DimOpacity = 0.6 },
        new TextMarkupItem { Quads = [new RectD(10, 10, 100, 12), new RectD(10, 24, 60, 12)], MarkupKind = TextMarkupKind.Underline },
        new StagedRedactionItem { Rect = new RectD(10, 10, 100, 20) },
    ];
}

/// <summary>A controllable clock.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now += delta;
}

/// <summary>Synthetic single-stroke drawings for the sketch recogniser (image space, y down).</summary>
internal static class Shapes
{
    public static InkPoint[] Polyline(IReadOnlyList<PointD> corners, bool closed, int samplesPerEdge = 24)
    {
        var points = new List<InkPoint>();
        var count = closed ? corners.Count : corners.Count - 1;
        for (var i = 0; i < count; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Count];
            for (var s = 0; s < samplesPerEdge; s++)
            {
                var t = (double)s / samplesPerEdge;
                points.Add(new InkPoint(a.X + ((b.X - a.X) * t), a.Y + ((b.Y - a.Y) * t)));
            }
        }

        var end = closed ? corners[0] : corners[^1];
        points.Add(new InkPoint(end));
        return points.ToArray();
    }

    public static InkPoint[] Rectangle(RectD r)
        => Polyline([new PointD(r.X, r.Y), new PointD(r.Right, r.Y), new PointD(r.Right, r.Bottom), new PointD(r.X, r.Bottom)], closed: true);

    public static InkPoint[] Ellipse(PointD c, double rx, double ry, int samples = 96)
        => Enumerable.Range(0, samples + 1)
            .Select(i => i * 2 * Math.PI / samples)
            .Select(t => new InkPoint(c.X + (rx * Math.Cos(t)), c.Y + (ry * Math.Sin(t))))
            .ToArray();

    public static InkPoint[] RegularPolygon(PointD c, double r, int n, double startDegrees = -90)
        => Polyline(
            Enumerable.Range(0, n).Select(i => (startDegrees + (i * 360.0 / n)) * Math.PI / 180).Select(a => new PointD(c.X + (r * Math.Cos(a)), c.Y + (r * Math.Sin(a)))).ToArray(),
            closed: true);

    public static InkPoint[] Star(PointD c, double r, int n = 5, double innerRatio = 0.45)
        => Polyline(
            Enumerable.Range(0, 2 * n)
                .Select(i => (Angle: (-90 + (i * 180.0 / n)) * Math.PI / 180, R: i % 2 == 0 ? r : r * innerRatio))
                .Select(v => new PointD(c.X + (v.R * Math.Cos(v.Angle)), c.Y + (v.R * Math.Sin(v.Angle))))
                .ToArray(),
            closed: true,
            samplesPerEdge: 12);

    public static InkPoint[] Line(PointD a, PointD b) => Polyline([a, b], closed: false, samplesPerEdge: 48);

    /// <summary>A single-stroke arrow: the shaft, then one barb drawn back from the tip.</summary>
    public static InkPoint[] Arrow(PointD a, PointD b)
    {
        var d = b - a;
        var length = d.Length;
        var u = d * (1 / length);
        var angle = 30 * Math.PI / 180;
        var back = -u;
        var barb = new PointD((back.X * Math.Cos(angle)) - (back.Y * Math.Sin(angle)), (back.X * Math.Sin(angle)) + (back.Y * Math.Cos(angle)));
        return Polyline([a, b, b + (barb * (length * 0.25))], closed: false, samplesPerEdge: 32);
    }

    /// <summary>Rotates, scales and translates a stroke about its first point's origin.</summary>
    public static InkPoint[] Transform(InkPoint[] stroke, double degrees, double scale, PointD offset)
    {
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
        return stroke.Select(p => new InkPoint(
            (((p.X * cos) - (p.Y * sin)) * scale) + offset.X,
            (((p.X * sin) + (p.Y * cos)) * scale) + offset.Y,
            p.Pressure)).ToArray();
    }

    /// <summary>Adds deterministic jitter of the given amplitude.</summary>
    public static InkPoint[] Jitter(InkPoint[] stroke, double amplitude, int seed)
    {
        var random = new Random(seed);
        return stroke.Select(p => new InkPoint(p.X + ((random.NextDouble() - 0.5) * 2 * amplitude), p.Y + ((random.NextDouble() - 0.5) * 2 * amplitude), p.Pressure)).ToArray();
    }
}
