using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;
using PreviewClone.Overlay.Serialization;
using static PreviewClone.Overlay.Tests.TestSupport;

namespace PreviewClone.Overlay.Tests;

public sealed class CommandTests
{
    [Fact]
    public async Task KeyboardNudges_MergeWithinWindowIntoOneUndoStep()
    {
        var time = new ManualTimeProvider();
        var rect = new RectangleItem { Rect = new RectD(10, 10, 20, 20) };
        var graph = ImageGraph(rect);
        graph.Selection.Select(rect.Id);
        var controller = Controller(graph, ImageMapper(zoom: 2), time: time);
        var stack = new UnifiedCommandStack();

        await stack.ExecuteAsync(controller.Nudge(2, 0)!, Ct);
        time.Advance(TimeSpan.FromMilliseconds(200));
        await stack.ExecuteAsync(controller.Nudge(2, 0)!, Ct);
        time.Advance(TimeSpan.FromMilliseconds(200));
        await stack.ExecuteAsync(controller.Nudge(0, 4)!, Ct);

        Assert.Equal(1, stack.UndoCount);
        Near(new RectD(12, 12, 20, 20), ((RectangleItem)graph.Items[0]).Rect);

        time.Advance(TimeSpan.FromSeconds(5));
        await stack.ExecuteAsync(controller.Nudge(-2, 0)!, Ct);
        Assert.Equal(2, stack.UndoCount);

        await stack.UndoAsync(Ct);
        await stack.UndoAsync(Ct);
        Near(rect.Rect, ((RectangleItem)graph.Items[0]).Rect);
    }

    [Fact]
    public async Task GestureEdits_WithSameGestureIdMergeAndDifferentKindsDoNot()
    {
        var rect = new RectangleItem { Rect = new RectD(0, 0, 10, 10) };
        var graph = ImageGraph(rect);
        var stack = new UnifiedCommandStack();
        var gesture = Guid.NewGuid();

        await stack.ExecuteAsync(OverlayCommands.SetStyle(graph, [rect.Id], s => s with { StrokeWidth = 4 }, gesture)!, Ct);
        await stack.ExecuteAsync(OverlayCommands.SetStyle(graph, [rect.Id], s => s with { StrokeWidth = 6 }, gesture)!, Ct);
        await stack.ExecuteAsync(OverlayCommands.Move(graph, [rect.Id], 5, 0, gesture)!, Ct);

        Assert.Equal(2, stack.UndoCount);
        await stack.UndoAsync(Ct);
        Assert.Equal(6, graph.Items[0].Style.StrokeWidth);
        await stack.UndoAsync(Ct);
        Assert.Equal(rect.Style.StrokeWidth, graph.Items[0].Style.StrokeWidth);
        Assert.Null(OverlayCommands.SetStyle(graph, [rect.Id], s => s));
    }

    [Fact]
    public async Task DeleteZOrderTextAndStyleCommands_UndoAndRedo()
    {
        var a = new RectangleItem { Rect = new RectD(0, 0, 10, 10) };
        var b = new TextBoxItem { Rect = new RectD(0, 0, 50, 20), Text = "One" };
        var c = new OvalItem { Rect = new RectD(0, 0, 10, 10) };
        var graph = ImageGraph(a, b, c);
        var stack = new UnifiedCommandStack();

        await stack.ExecuteAsync(OverlayCommands.Delete(graph, [b.Id])!, Ct);
        Assert.Equal(new[] { a.Id, c.Id }, graph.Items.Select(i => i.Id).ToArray());
        await stack.UndoAsync(Ct);
        Assert.Equal(new[] { a.Id, b.Id, c.Id }, graph.Items.Select(i => i.Id).ToArray());

        await stack.ExecuteAsync(OverlayCommands.ChangeZOrder(graph, [a.Id], ZOrderOperation.BringToFront)!, Ct);
        Assert.Equal(new[] { b.Id, c.Id, a.Id }, graph.Items.Select(i => i.Id).ToArray());
        Assert.Null(OverlayCommands.ChangeZOrder(graph, [a.Id], ZOrderOperation.BringToFront));

        await stack.ExecuteAsync(OverlayCommands.SetText(graph, b.Id, "Two")!, Ct);
        await stack.ExecuteAsync(OverlayCommands.SetStyle(graph, [c.Id], s => s with { FillColor = ColorRgba.White })!, Ct);
        Assert.Equal("Two", ((TextBoxItem)graph.Find(b.Id)!).Text);

        while (await stack.UndoAsync(Ct))
        {
        }

        Assert.Equal(new[] { a.Id, b.Id, c.Id }, graph.Items.Select(i => i.Id).ToArray());
        Assert.Equal("One", ((TextBoxItem)graph.Find(b.Id)!).Text);
        Assert.Null(graph.Find(c.Id)!.Style.FillColor);

        while (await stack.RedoAsync(Ct))
        {
        }

        Assert.Equal(new[] { b.Id, c.Id, a.Id }, graph.Items.Select(i => i.Id).ToArray());
        Assert.Equal("Two", ((TextBoxItem)graph.Find(b.Id)!).Text);
        Assert.Equal(ColorRgba.White, graph.Find(c.Id)!.Style.FillColor);
    }

    [Fact]
    public async Task CopyPaste_AssignsNewIdentitiesAndOffsetsDownRightOnScreen()
    {
        var mapper = PdfMapper();
        var pageId = Guid.NewGuid();
        var rect = new RectangleItem { Rect = new RectD(100, 100, 50, 50), PageIndex = 0, PageId = pageId };
        var graph = PdfGraph(rect);
        graph.Selection.Select(rect.Id);
        var controller = new ToolController(graph, Resolver(mapper, pageId));
        var stack = new UnifiedCommandStack();

        var json = controller.Copy();
        await stack.ExecuteAsync(controller.Paste(json)!, Ct);
        await stack.ExecuteAsync(controller.Paste(json)!, Ct);

        Assert.Equal(3, graph.Count);
        var first = (RectangleItem)graph.Items[1];
        var second = (RectangleItem)graph.Items[2];
        var step = OverlayItemSerializer.DefaultPasteOffsetPixels;
        Assert.NotEqual(rect.Id, first.Id);
        Assert.NotEqual(first.Id, second.Id);
        Near(new RectD(100 + step, 100 - step, 50, 50), first.Rect);
        Near(new RectD(100 + (2 * step), 100 - (2 * step), 50, 50), second.Rect);
        Assert.Equal(pageId, second.PageId);
        Assert.Equal(new[] { second.Id }, graph.Selection.SelectedIds);
        Assert.Null(controller.Paste("{ not json"));
        Assert.Null(OverlayCommands.Paste(ImageGraph(), json, default));
    }
}
