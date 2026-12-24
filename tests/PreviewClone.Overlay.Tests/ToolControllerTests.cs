using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Handles;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;
using PreviewClone.Overlay.Sketch;
using static PreviewClone.Overlay.Tests.TestSupport;

namespace PreviewClone.Overlay.Tests;

public sealed class ToolControllerTests
{
    [Fact]
    public async Task RectangleTool_DragPreviewsThenCommitsOneUndoableAdd()
    {
        var graph = ImageGraph();
        var controller = Controller(graph, ImageMapper(), OverlayTool.Rectangle);
        var stack = new UnifiedCommandStack();
        var previews = 0;
        controller.PreviewChanged += (_, _) => previews++;

        controller.PointerPressed(PointerInput.At(10, 20));
        controller.PointerMoved(PointerInput.At(60, 50));
        var pending = Assert.IsType<RectangleItem>(controller.Preview.PendingItem);
        Assert.True(graph.IsEmpty);
        var result = controller.PointerReleased(PointerInput.At(110, 70));

        Assert.True(result.Handled);
        Assert.NotNull(result.Command);
        Assert.True(controller.Preview.IsEmpty);
        Assert.True(previews >= 2);
        Near(new RectD(10, 20, 50, 30), pending.Rect);
        await stack.ExecuteAsync(result.Command, Ct);
        var created = Assert.IsType<RectangleItem>(Assert.Single(graph.Items));
        Near(new RectD(10, 20, 100, 50), created.Rect);
        Assert.Equal(new[] { created.Id }, graph.Selection.SelectedIds);
        Assert.Equal(controller.CurrentStyle, created.Style);

        await stack.UndoAsync(Ct);
        Assert.True(graph.IsEmpty);
        await stack.RedoAsync(Ct);
        Assert.Single(graph.Items);
    }

    [Fact]
    public void ShapeTools_ShiftConstrainsToSquareAltDrawsFromCentreClickUsesDefaultSize()
    {
        var graph = ImageGraph();
        var controller = Controller(graph, ImageMapper(), OverlayTool.Oval);

        var square = (OvalItem)((AddOverlayItemsCommand)Drag(controller, new PointD(100, 100), new PointD(150, 120), PointerModifiers.Shift).Command!).Items[0];
        var centred = (OvalItem)((AddOverlayItemsCommand)Drag(controller, new PointD(100, 100), new PointD(130, 120), PointerModifiers.Alt).Command!).Items[0];
        var clicked = (OvalItem)((AddOverlayItemsCommand)Click(controller, new PointD(300, 300)).Command!).Items[0];

        Near(new RectD(100, 100, 50, 50), square.Rect);
        Near(new RectD(70, 80, 60, 40), centred.Rect);
        Near(new RectD(300 - 60, 300 - 40, 120, 80), clicked.Rect);
    }

    [Fact]
    public void LineAndArrowTools_SnapWithShiftAndCurvedArrowBends()
    {
        var graph = ImageGraph();
        var controller = Controller(graph, ImageMapper(), OverlayTool.Line);

        var line = (LineItem)((AddOverlayItemsCommand)Drag(controller, new PointD(0, 0), new PointD(100, 8), PointerModifiers.Shift).Command!).Items[0];
        controller.Tool = OverlayTool.CurvedArrow;
        var curved = (ArrowItem)((AddOverlayItemsCommand)Drag(controller, new PointD(0, 100), new PointD(100, 100)).Command!).Items[0];

        Near(0, line.End.Y);
        Assert.True(curved.IsCurved);
        Assert.True(curved.Midpoint.Y < 100, "The default bend goes towards the top of the screen.");
        Assert.Equal(ArrowHeadStyle.ClosedArrow, curved.EndHead);
    }

    [Fact]
    public async Task SelectTool_DragMovesLiveAndCommitsSingleMoveStep()
    {
        var rect = new RectangleItem { Rect = new RectD(10, 10, 100, 50) };
        var graph = ImageGraph(rect);
        var controller = Controller(graph, ImageMapper());
        var stack = new UnifiedCommandStack();

        controller.PointerPressed(PointerInput.At(10, 30));
        controller.PointerMoved(PointerInput.At(30, 40));
        Near(new RectD(30, 20, 100, 50), ((RectangleItem)graph.Items[0]).Rect);
        controller.PointerMoved(PointerInput.At(40, 50));
        var result = controller.PointerReleased(PointerInput.At(50, 60));

        var command = Assert.IsType<EditOverlayItemsCommand>(result.Command);
        Assert.Equal(OverlayEditKind.Move, command.EditKind);
        await stack.ExecuteAsync(command, Ct);
        Assert.Equal(1, stack.UndoCount);
        Near(new RectD(50, 40, 100, 50), ((RectangleItem)graph.Items[0]).Rect);

        await stack.UndoAsync(Ct);
        Near(rect.Rect, ((RectangleItem)graph.Items[0]).Rect);
    }

    [Fact]
    public void Cancel_RestoresItemsEditedByTheGesture()
    {
        var rect = new RectangleItem { Rect = new RectD(10, 10, 100, 50) };
        var graph = ImageGraph(rect);
        graph.Selection.Select(rect.Id);
        var controller = Controller(graph, ImageMapper());

        controller.PointerPressed(PointerInput.At(110, 60));
        controller.PointerMoved(PointerInput.At(200, 200));
        Assert.NotEqual(rect, graph.Items[0]);
        var result = controller.Cancel();

        Assert.True(result.Handled);
        Assert.Same(rect, graph.Items[0]);
        Assert.False(controller.IsGestureActive);
        Assert.False(controller.PointerReleased(PointerInput.At(200, 200)).Handled);
    }

    [Fact]
    public void Marquee_SelectsIntersectingItemsAndShiftClickToggles()
    {
        var a = new RectangleItem { Rect = new RectD(10, 10, 60, 60) };
        var b = new RectangleItem { Rect = new RectD(100, 100, 20, 20) };
        var c = new RectangleItem { Rect = new RectD(300, 300, 20, 20) };
        var graph = ImageGraph(a, b, c);
        var controller = Controller(graph, ImageMapper());

        var result = Drag(controller, new PointD(0, 0), new PointD(150, 150));
        Assert.Null(result.Command);
        Assert.Equal(2, graph.Selection.Count);
        Assert.True(graph.Selection.Contains(a.Id) && graph.Selection.Contains(b.Id) && !graph.Selection.Contains(c.Id));

        Click(controller, new PointD(310, 300), PointerModifiers.Shift);
        Click(controller, new PointD(25, 10), PointerModifiers.Shift);
        Assert.True(graph.Selection.Contains(c.Id) && graph.Selection.Contains(b.Id) && !graph.Selection.Contains(a.Id));

        Click(controller, new PointD(500, 500));
        Assert.True(graph.Selection.IsEmpty);
    }

    [Fact]
    public void DrawTool_RecordsPenPressureAndMouseGetsDefaultPressure()
    {
        var graph = ImageGraph();
        var controller = Controller(graph, ImageMapper(), OverlayTool.Draw);

        controller.PointerPressed(new PointerInput(new PointD(0, 0), Pressure: 0.1, Device: PointerDeviceKind.Pen));
        controller.PointerMoved(new PointerInput(new PointD(10, 0), Pressure: 0.6, Device: PointerDeviceKind.Pen));
        controller.PointerMoved(new PointerInput(new PointD(10.2, 0), Pressure: 0.6, Device: PointerDeviceKind.Pen));
        Assert.IsType<FreehandItem>(controller.Preview.PendingItem);
        var pen = (FreehandItem)((AddOverlayItemsCommand)controller.PointerReleased(new PointerInput(new PointD(20, 5), Pressure: 0.9, Device: PointerDeviceKind.Pen)).Command!).Items[0];
        var mouse = (FreehandItem)((AddOverlayItemsCommand)Drag(controller, new PointD(0, 50), new PointD(40, 60), steps: 3).Command!).Items[0];

        Assert.Equal(new[] { 0.1, 0.6, 0.9 }, pen.Strokes[0].Select(p => p.Pressure).ToArray());
        Assert.All(mouse.Strokes[0], p => Assert.Equal(InkPoint.DefaultPressure, p.Pressure));
        Assert.Null(Click(controller, new PointD(5, 5)).Command);
    }

    [Fact]
    public async Task SketchTool_RecognisesShapeKeepsRawStrokeAndTogglesBack()
    {
        var graph = ImageGraph();
        var controller = Controller(graph, ImageMapper(), OverlayTool.Sketch);
        var stroke = Shapes.Rectangle(new RectD(50, 50, 200, 120));

        controller.PointerPressed(new PointerInput(stroke[0].Position));
        foreach (var point in stroke.Skip(1))
        {
            controller.PointerMoved(new PointerInput(point.Position));
        }

        var sketch = (SketchItem)((AddOverlayItemsCommand)controller.PointerReleased(new PointerInput(stroke[^1].Position)).Command!).Items[0];
        graph.Add(sketch);

        Assert.Equal(SketchShapeKind.Rectangle, sketch.RecognizedAs);
        Assert.IsType<RectangleItem>(sketch.GetDisplayedItem());
        Assert.True(sketch.RawStroke.Count > 10);
        await OverlayCommands.ToggleSketchRaw(graph, sketch.Id)!.ExecuteAsync(Ct);
        Assert.IsType<FreehandItem>(((SketchItem)graph.Items[0]).GetDisplayedItem());
    }

    [Fact]
    public async Task TextMarkupTools_RequestQuadsThenCreateMarkupInHighlightColour()
    {
        var mapper = PdfMapper();
        var graph = PdfGraph();
        var controller = Controller(graph, mapper, OverlayTool.Highlight);
        controller.HighlightColor = ColorRgba.HighlightGreen;

        var result = Drag(controller, mapper.ToScreen(new PointD(72, 700)), mapper.ToScreen(new PointD(300, 688)));

        Assert.Equal(ToolRequestKind.ResolveTextMarkup, result.Request);
        Assert.Equal(TextMarkupKind.Highlight, result.MarkupKind);
        Near(RectD.FromLTRB(72, 688, 300, 700), result.DocumentRect!.Value);
        var command = controller.CreateTextMarkup(result.PageIndex!.Value, [new RectD(72, 688, 228, 12)], result.MarkupKind!.Value);
        await command!.ExecuteAsync(Ct);
        var markup = Assert.IsType<TextMarkupItem>(Assert.Single(graph.Items));
        Assert.Equal(ColorRgba.HighlightGreen, markup.Style.StrokeColor);
        Assert.Null(controller.CreateTextMarkup(0, [], TextMarkupKind.Underline));

        var imageController = Controller(ImageGraph(), ImageMapper(), OverlayTool.Underline);
        Assert.False(imageController.PointerPressed(PointerInput.At(5, 5)).Handled);
    }

    [Theory]
    [InlineData(PageRotation.None, 0)]
    [InlineData(PageRotation.Rotate90, 270)]
    [InlineData(PageRotation.Rotate180, 180)]
    [InlineData(PageRotation.Rotate270, 90)]
    public void TextBoxTool_ClickRequestsTextEditAndKeepsTextUprightOnRotatedPages(PageRotation rotation, int expectedTextRotation)
    {
        var controller = Controller(PdfGraph(), PdfMapper(rotation), OverlayTool.TextBox);

        var result = Click(controller, new PointD(200, 200));

        var box = (TextBoxItem)((AddOverlayItemsCommand)result.Command!).Items[0];
        Assert.Equal(ToolRequestKind.BeginTextEdit, result.Request);
        Assert.Equal(box.Id, result.ItemId);
        Assert.Equal(expectedTextRotation, box.TextRotationDegrees);
    }

    [Fact]
    public async Task NoteTool_StampsAuthorAndDoubleClickEditsExistingText()
    {
        var time = new ManualTimeProvider();
        var graph = ImageGraph();
        var controller = Controller(graph, ImageMapper(), OverlayTool.Note, time);
        controller.Author = "Ada";

        var result = Click(controller, new PointD(100, 100));
        await result.Command!.ExecuteAsync(Ct);
        var note = Assert.IsType<StickyNoteItem>(Assert.Single(graph.Items));
        controller.Tool = OverlayTool.Select;
        Click(controller, new PointD(100, 100));
        var edit = controller.PointerPressed(new PointerInput(new PointD(100, 100), ClickCount: 2));
        controller.PointerReleased(new PointerInput(new PointD(100, 100), ClickCount: 2));

        Assert.Equal(ToolRequestKind.BeginTextEdit, result.Request);
        Assert.Equal("Ada", note.Author);
        Assert.Equal(time.GetUtcNow(), note.Created);
        Near(new PointD(100, 100), note.Rect.Center);
        Assert.Equal(ToolRequestKind.BeginTextEdit, edit.Request);
        Assert.Equal(note.Id, edit.ItemId);
        await controller.CommitText(note.Id, "Reviewed")!.ExecuteAsync(Ct);
        Assert.Equal("Reviewed", ((StickyNoteItem)graph.Items[0]).Contents);
    }

    [Fact]
    public async Task PolygonVertexHandles_AltClickRemovesAndClickOnEdgeMidpointInserts()
    {
        var polygon = new PolygonItem { Vertices = [new PointD(0, 0), new PointD(100, 0), new PointD(100, 100), new PointD(0, 100)] };
        var graph = ImageGraph(polygon);
        graph.Selection.Select(polygon.Id);
        var controller = Controller(graph, ImageMapper(), OverlayTool.Select);

        var remove = Click(controller, new PointD(100, 100), PointerModifiers.Alt);
        await remove.Command!.ExecuteAsync(Ct);
        Assert.Equal(3, ((PolygonItem)graph.Items[0]).Vertices.Count);
        Assert.Null(controller.RemoveVertex(polygon.Id, 0));

        var insert = Click(controller, new PointD(50, 0));
        await insert.Command!.ExecuteAsync(Ct);
        Assert.Equal(4, ((PolygonItem)graph.Items[0]).Vertices.Count);
    }

    [Theory]
    [InlineData(PageRotation.None)]
    [InlineData(PageRotation.Rotate90)]
    [InlineData(PageRotation.Rotate180)]
    [InlineData(PageRotation.Rotate270)]
    public void ResizeHandleDrag_OnRotatedPage_FollowsThePointerOnScreen(PageRotation rotation)
    {
        var mapper = PdfMapper(rotation);
        var rect = new RectangleItem { Rect = new RectD(100, 200, 150, 80) };
        var graph = PdfGraph(rect);
        graph.Selection.Select(rect.Id);
        var controller = Controller(graph, mapper);
        var before = mapper.ToScreen(rect.Rect).Normalize();
        var corner = new PointD(before.Right, before.Bottom);

        var result = Drag(controller, corner, corner + new PointD(20, 30));

        var after = mapper.ToScreen(((RectangleItem)graph.Items[0]).Rect).Normalize();
        Near(new RectD(before.X, before.Y, before.Width + 20, before.Height + 30), after, 1e-6);
        Assert.Equal(OverlayEditKind.Resize, Assert.IsType<EditOverlayItemsCommand>(result.Command).EditKind);
    }

    [Fact]
    public void HostedToolsAndEmptySelectPassEventsToTheApp()
    {
        var graph = ImageGraph();
        var controller = Controller(graph, ImageMapper(), OverlayTool.TextSelection);

        Assert.False(controller.PointerPressed(PointerInput.At(10, 10)).Handled);
        controller.Tool = OverlayTool.Select;
        Assert.False(controller.PointerPressed(PointerInput.At(10, 10)).Handled);
        Assert.False(controller.IsGestureActive);
        Assert.True(OverlayTool.TextSelection.IsHostedByApp());
        Assert.False(OverlayTool.Highlight.IsAvailableFor(Core.Documents.DocumentKind.Image));
        Assert.True(OverlayTool.Loupe.IsAvailableFor(Core.Documents.DocumentKind.Image));
    }

    [Fact]
    public void GetCursor_ReflectsHandlesItemsAndTool()
    {
        var rect = new RectangleItem { Rect = new RectD(10, 10, 100, 50), Style = OverlayStyle.Default with { FillColor = ColorRgba.White } };
        var graph = ImageGraph(rect);
        graph.Selection.Select(rect.Id);
        var controller = Controller(graph, ImageMapper());

        Assert.Equal(OverlayCursor.ResizeNorthwestSoutheast, controller.GetCursor(new PointD(110, 60)));
        Assert.Equal(OverlayCursor.ResizeEastWest, controller.GetCursor(new PointD(110, 35)));
        Assert.Equal(OverlayCursor.Move, controller.GetCursor(new PointD(50, 30)));
        Assert.Equal(OverlayCursor.Arrow, controller.GetCursor(new PointD(400, 400)));
        controller.Tool = OverlayTool.Star;
        Assert.Equal(OverlayCursor.Crosshair, controller.GetCursor(new PointD(400, 400)));
    }
}
