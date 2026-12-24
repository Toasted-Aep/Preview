using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Model;
using PreviewClone.Overlay.Serialization;
using static PreviewClone.Overlay.Tests.TestSupport;

namespace PreviewClone.Overlay.Tests;

public sealed class SerializationTests
{
    [Fact]
    public void ClipboardJson_RoundTripsEveryItemKind()
    {
        var items = AllItemKinds();

        var json = OverlayItemSerializer.Serialize(items, CoordinateSpaceKind.ImagePixels);
        Assert.True(OverlayItemSerializer.TryDeserialize(json, out var payload));

        Assert.Equal(CoordinateSpaceKind.ImagePixels, payload.Space);
        Assert.Equal(items.Select(i => i.Kind).ToArray(), payload.Items.Select(i => i.Kind).ToArray());
        Assert.Equal(items.Select(i => i.Id).ToArray(), payload.Items.Select(i => i.Id).ToArray());
        Assert.Equal(json, OverlayItemSerializer.Serialize(payload.Items, CoordinateSpaceKind.ImagePixels));
        var ink = (FreehandItem)payload.Items.Single(i => i.Kind == OverlayItemKind.Freehand);
        Assert.Equal(new[] { 0.2, 0.8, 0.5 }, ink.Strokes[0].Select(p => p.Pressure).ToArray());
        Assert.False(OverlayItemSerializer.TryDeserialize("{\"format\":\"something-else\"}", out _));
    }

    [Fact]
    public void PrepareForPaste_GivesFreshIdentitiesOffsetAndTargetPage()
    {
        var page = Guid.NewGuid();
        var sketch = (SketchItem)AllItemKinds().Single(i => i.Kind == OverlayItemKind.Sketch);
        var rect = new RectangleItem { Rect = new RectD(0, 0, 10, 10), PageIndex = 3 };

        var pasted = OverlayItemSerializer.PrepareForPaste([rect, sketch], new PointD(5, 7), targetPageIndex: 1, targetPageId: page);

        Assert.All(pasted, p => Assert.Equal(1, p.PageIndex));
        Assert.All(pasted, p => Assert.Equal(page, p.PageId));
        Assert.NotEqual(rect.Id, pasted[0].Id);
        Near(new RectD(5, 7, 10, 10), ((RectangleItem)pasted[0]).Rect);
        var pastedSketch = (SketchItem)pasted[1];
        Assert.NotEqual(sketch.Id, pastedSketch.Id);
        Near(sketch.RawStroke[0].Position + new PointD(5, 7), pastedSketch.RawStroke[0].Position);
    }

    [Fact]
    public void AnnotationRecords_RoundTripLosslessKinds()
    {
        var converter = AnnotationRecordConverter.Default;
        var style = OverlayStyle.Default with { StrokeColor = ColorRgba.HighlightBlue, StrokeWidth = 2.5, Opacity = 0.8 };
        OverlayItem[] items =
        [
            new LineItem { Start = new PointD(10, 10), End = new PointD(90, 40), Style = style, Comment = "Look here", Author = "Ada" },
            new RectangleItem { Rect = new RectD(10, 10, 100, 50), Style = style with { FillColor = ColorRgba.White } },
            new OvalItem { Rect = new RectD(10, 10, 100, 50), Style = style },
            new PolygonItem { Vertices = [new PointD(0, 0), new PointD(50, 0), new PointD(25, 40), new PointD(5, 30)], Style = style },
            FreehandItem.FromStroke([new InkPoint(0, 0), new InkPoint(10, 5), new InkPoint(20, 0)]) with { Style = style },
            new TextBoxItem { Rect = new RectD(10, 10, 120, 30), Text = "Hello", TextColor = ColorRgba.MarkupRed },
            new StickyNoteItem { Rect = new RectD(10, 10, 24, 24), Contents = "Body", IsExpanded = true, Author = "Ada" },
            new TextMarkupItem { Quads = [new RectD(10, 10, 80, 12), new RectD(10, 24, 40, 12)], MarkupKind = TextMarkupKind.StrikeOut },
            new StagedRedactionItem { Rect = new RectD(10, 10, 60, 14), Style = OverlayStyle.Default with { StrokeColor = ColorRgba.Black, FillColor = ColorRgba.Black } },
        ];

        foreach (var item in items.Select(i => i with { PageIndex = 2 }))
        {
            var record = converter.ToRecord(item);
            var back = converter.FromRecord(record);

            Assert.True(AnnotationRecordConverter.Describe(item.Kind).IsLossless, item.Kind.ToString());
            Assert.Equal(item.Kind, back.Kind);
            Assert.Equal(item.Id, back.Id);
            Assert.Equal(2, back.PageIndex);
            Assert.Equal(item.Author, back.Author);
            Near(item.Bounds, back.Bounds, 1e-9);
            Assert.Equal(item.Style.StrokeColor, back.Style.StrokeColor);
            Near(item.Style.Opacity, back.Style.Opacity, 0.005);
        }

        var line = (LineItem)converter.FromRecord(converter.ToRecord(items[0]));
        Assert.Equal("Look here", line.Comment);
        Assert.Equal(items[0] is LineItem l ? l.End : default, line.End);
        Assert.Equal(4, ((PolygonItem)converter.FromRecord(converter.ToRecord(items[3]))).Vertices.Count);
        Assert.Equal("Hello", ((TextBoxItem)converter.FromRecord(converter.ToRecord(items[5]))).Text);
        var note = (StickyNoteItem)converter.FromRecord(converter.ToRecord(items[6]));
        Assert.True(note.IsExpanded);
        Assert.Equal("Body", note.Contents);
        Assert.Equal(TextMarkupKind.StrikeOut, ((TextMarkupItem)converter.FromRecord(converter.ToRecord(items[7]))).MarkupKind);
    }

    [Fact]
    public void AnnotationRecords_MapUnsupportedKindsToClosestPdfKindWithoutSmugglingData()
    {
        var converter = AnnotationRecordConverter.Default;
        var cases = new (OverlayItem Item, AnnotationKind Expected, OverlayItemKind ComesBackAs)[]
        {
            (new RoundedRectangleItem { Rect = new RectD(0, 0, 100, 60), CornerRadius = 12 }, AnnotationKind.Polygon, OverlayItemKind.Polygon),
            (new SpeechBubbleItem { Rect = new RectD(0, 0, 100, 60), TailTip = new PointD(20, 100) }, AnnotationKind.Polygon, OverlayItemKind.Polygon),
            (new StarItem { Rect = new RectD(0, 0, 100, 100), PointCount = 5 }, AnnotationKind.Polygon, OverlayItemKind.Polygon),
            (new LoupeItem { Center = new PointD(50, 50), Radius = 30, Magnification = 2 }, AnnotationKind.Circle, OverlayItemKind.Oval),
            (new HighlightMaskItem { Rect = new RectD(0, 0, 80, 40) }, AnnotationKind.Square, OverlayItemKind.Rectangle),
            (AllItemKinds().Single(i => i.Kind == OverlayItemKind.Sketch), AnnotationKind.Square, OverlayItemKind.Rectangle),
        };

        foreach (var (item, expected, comesBackAs) in cases)
        {
            var info = AnnotationRecordConverter.Describe(item.Kind);
            var record = converter.ToRecord(item);
            var back = converter.FromRecord(record);

            Assert.False(info.IsLossless, item.Kind.ToString());
            Assert.False(string.IsNullOrWhiteSpace(info.Loss));
            Assert.Equal(expected, record.Kind);
            Assert.Null(record.Contents);
            Assert.Equal(comesBackAs, back.Kind);
            Near(item is StarItem star ? RectD.BoundingBox(star.GetVertices()) : item.Bounds, back.Bounds, 1.5);
        }

        Assert.Equal(10, converter.ToRecord(new StarItem { Rect = new RectD(0, 0, 100, 100), PointCount = 5 }).Vertices!.Count);
        Assert.Equal(Enum.GetValues<OverlayItemKind>().Length, AnnotationRecordConverter.ConversionTable.Count);
    }

    [Fact]
    public void SceneGraph_LoadsRecordsAndPreservesUnknownAnnotations()
    {
        var stamp = new AnnotationRecord(Guid.NewGuid(), AnnotationKind.Stamp, 1, new RectD(10, 10, 50, 20), ColorRgba.Black, null, 1, "Approved", "Ada", null, null, null, null, false);
        var square = new AnnotationRecord(Guid.NewGuid(), AnnotationKind.Square, 0, new RectD(0, 0, 40, 40), ColorRgba.MarkupRed, null, 2, null, null, null, null, null, null, false);
        var graph = PdfGraph();

        graph.LoadFrom([stamp, square]);
        var records = graph.ToAnnotationRecords();

        Assert.IsType<PreservedAnnotationItem>(graph.Find(stamp.Id));
        Assert.IsType<RectangleItem>(graph.Find(square.Id));
        Assert.Equal(stamp, records.Single(r => r.Id == stamp.Id));
        Assert.Equal(square.Bounds, records.Single(r => r.Id == square.Id).Bounds);
    }

    [Fact]
    public void ForeignFreeTextRecord_ShowsItsTextColourOnItsBackground_AndRoundTripsBoth()
    {
        // A foreign text box as the PDF importer reads it: red text (record stroke) on a white background (record fill).
        var converter = AnnotationRecordConverter.Default;
        var record = new AnnotationRecord(Guid.NewGuid(), AnnotationKind.FreeText, 0, new RectD(100, 500, 200, 60), new ColorRgba(255, 0, 0, 255),
            ColorRgba.White, 1, "Text box", null, null, null, null, null, false);

        var box = Assert.IsType<TextBoxItem>(converter.FromRecord(record));
        Assert.Equal(new ColorRgba(255, 0, 0, 255), box.TextColor);
        Assert.Equal(ColorRgba.White, box.Style.FillColor);

        var back = converter.ToRecord(box);
        Assert.Equal(new ColorRgba(255, 0, 0, 255), back.Stroke);
        Assert.Equal(ColorRgba.White, back.Fill);
    }

    [Fact]
    public void ATextBoxThatDoesNotSayHowItIsSet_HasTheDefaultsOfANewBox()
    {
        var box = new TextBoxItem();
        Assert.Equal(
            AnnotationTextLayout.Unspecified,
            new AnnotationTextLayout(box.FontFamily, box.FontSize, box.TextRotationDegrees, AnnotationTextAlignment.Left, box.Padding));
        Assert.Equal(TextAlignmentKind.Left, box.Alignment);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.3)]
    public void TextBox_KeepsEveryProperty_ThroughARecord(double opacity)
    {
        var converter = AnnotationRecordConverter.Default;
        var box = new TextBoxItem
        {
            Rect = new RectD(100, 500, 200, 60),
            Text = "Two\nlines",
            FontFamily = "Times New Roman",
            FontSize = 36,
            TextRotationDegrees = 90,
            Alignment = TextAlignmentKind.Center,
            Padding = 9.5,
            TextColor = new ColorRgba(200, 0, 0, 255),
            Style = new OverlayStyle
            {
                StrokeColor = new ColorRgba(0, 0, 200, 255),
                FillColor = new ColorRgba(0, 200, 0, 255),
                StrokeWidth = 3,
                Opacity = opacity,
                Dash = DashStyle.Dash,
            },
        };

        var record = converter.ToRecord(box);
        Assert.Equal(new AnnotationTextLayout("Times New Roman", 36, 90, AnnotationTextAlignment.Center, 9.5), record.TextLayout);
        Assert.Equal((byte)Math.Round(255 * opacity), record.Stroke.A);

        var back = Assert.IsType<TextBoxItem>(converter.FromRecord(record));
        Assert.Equal((box.Rect, box.Text, box.FontFamily, box.FontSize), (back.Rect, back.Text, back.FontFamily, back.FontSize));
        Assert.Equal((box.TextRotationDegrees, box.Alignment, box.Padding, box.TextColor), (back.TextRotationDegrees, back.Alignment, back.Padding, back.TextColor));
        Assert.Equal((box.Style.StrokeColor, box.Style.FillColor, box.Style.StrokeWidth), (back.Style.StrokeColor, back.Style.FillColor, back.Style.StrokeWidth));
        Assert.Equal(DashStyle.Dash, back.Style.Dash);
        Assert.Equal(opacity, back.Style.Opacity, 0.003);

        // A second round changes nothing any more.
        Assert.Equal(record with { BorderDash = null }, converter.ToRecord(back) with { BorderDash = null });
    }

    [Fact]
    public void FreeTextRecord_WithItsOwnBorderColour_DrawsBothColours_AndRoundTripsUnchanged()
    {
        var converter = AnnotationRecordConverter.Default;
        var red = new ColorRgba(255, 0, 0, 255);
        var blue = new ColorRgba(0, 0, 255, 255);
        var record = new AnnotationRecord(Guid.NewGuid(), AnnotationKind.FreeText, 0, new RectD(100, 500, 200, 60), red, ColorRgba.White, 1, "Text box", null, null, null, null, null, false)
        {
            BorderColor = blue,
        };

        var box = Assert.IsType<TextBoxItem>(converter.FromRecord(record));
        Assert.Equal((red, blue), (box.TextColor, box.Style.StrokeColor));

        var primitives = OverlayGeometryBuilder.Default.BuildItem(box, OverlayRenderContext.ForPdfPage(PdfPageGeometry.Letter));
        Assert.Equal(blue, primitives.OfType<PathPrimitive>().Single().Stroke!.Color);
        Assert.Equal(red, primitives.OfType<TextPrimitive>().Single().Runs.Single().Color);

        // An untouched box converts back to the same record, so the PDF engine leaves the foreign annotation as it is; the
        // engine knows that a box that does not say how it is set comes back with the defaults of the canvas.
        Assert.Equal(record with { TextLayout = AnnotationTextLayout.Unspecified }, converter.ToRecord(box));
        Assert.Equal(blue, converter.ToRecord(box with { Text = "Edited" }).BorderColor);

        // Semi-transparent boxes keep both colours too.
        var faded = converter.ToRecord(box with { Style = box.Style with { Opacity = 0.5 } });
        var again = Assert.IsType<TextBoxItem>(converter.FromRecord(faded));
        Assert.Equal((red, blue, ColorRgba.White), (again.TextColor, again.Style.StrokeColor, again.Style.FillColor));
    }

    [Fact]
    public void FreeTextRecord_HasNoBorderColour_WithoutABorderOrInTheTextColour()
    {
        var converter = AnnotationRecordConverter.Default;
        var box = new TextBoxItem { Rect = new RectD(0, 0, 100, 30), Text = "x", TextColor = ColorRgba.Black };

        Assert.Null(converter.ToRecord(box with { Style = OverlayStyle.Default with { StrokeWidth = 0, StrokeColor = ColorRgba.MarkupRed } }).BorderColor);
        Assert.Null(converter.ToRecord(box with { Style = OverlayStyle.Default with { StrokeWidth = 1, StrokeColor = ColorRgba.Black } }).BorderColor);
        Assert.Equal(ColorRgba.MarkupRed, converter.ToRecord(box with { Style = OverlayStyle.Default with { StrokeWidth = 1 } }).BorderColor);

        // A file of an earlier version has no border colour: the border keeps the text colour, as it always did.
        var old = converter.ToRecord(box with { Style = OverlayStyle.Default with { StrokeWidth = 1 } }) with { BorderColor = null };
        Assert.Equal(ColorRgba.Black, Assert.IsType<TextBoxItem>(converter.FromRecord(old)).Style.StrokeColor);
    }
}
