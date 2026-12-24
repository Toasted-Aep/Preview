using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;
using static PreviewClone.Overlay.Tests.TestSupport;

namespace PreviewClone.Overlay.Tests.Commands;

public sealed class OverlayCommandPagesTests
{
    private static RectangleItem Rect(int page, double x = 0) => new() { Rect = new RectD(x, 0, 10, 10), PageIndex = page };

    [Fact]
    public void Add_Edit_Delete_Reorder_ResolveTheirItemsPage()
    {
        var onOne = Rect(1);
        var alsoOne = Rect(1, 20);
        var onThree = Rect(3);
        var graph = ImageGraph(onOne, alsoOne, onThree);

        Assert.Equal(2, OverlayCommandPages.ResolvePageIndex(new AddOverlayItemsCommand(graph, [Rect(2)]), graph));
        Assert.Equal(1, OverlayCommandPages.ResolvePageIndex(new EditOverlayItemsCommand(graph, OverlayEditKind.Move, [onOne], [onOne with { Rect = new RectD(5, 5, 10, 10) }]), graph));
        Assert.Equal(3, OverlayCommandPages.ResolvePageIndex(new DeleteOverlayItemsCommand(graph, [onThree.Id]), graph));
        Assert.Equal(1, OverlayCommandPages.ResolvePageIndex(new ReorderOverlayItemsCommand(graph, [onOne.Id, alsoOne.Id], ZOrderOperation.BringToFront), graph));
    }

    [Fact]
    public void WrappersAndComposites_AreLookedThrough()
    {
        var item = Rect(2);
        var graph = ImageGraph(item);
        var delete = new DeleteOverlayItemsCommand(graph, [item.Id]);

        Assert.Equal(2, OverlayCommandPages.ResolvePageIndex(new FrameScopedCommand(delete, new ImageViewState(), 2), graph));
        Assert.Equal(2, OverlayCommandPages.ResolvePageIndex(new CompositeCommand("Both", [delete, new AddOverlayItemsCommand(graph, [Rect(2, 30)])]), graph));
    }

    [Fact]
    public void MixedPages_UnknownItemsAndForeignCommands_ResolveToNull()
    {
        var a = Rect(0);
        var b = Rect(1);
        var graph = ImageGraph(a, b);

        Assert.Null(OverlayCommandPages.ResolvePageIndex(new DeleteOverlayItemsCommand(graph, [a.Id, b.Id]), graph));
        Assert.Null(OverlayCommandPages.ResolvePageIndex(new DeleteOverlayItemsCommand(graph, [Guid.NewGuid()]), graph));
        Assert.Null(OverlayCommandPages.ResolvePageIndex(new DelegateCommand("Other", CommandCategory.Raster, () => { }, () => { }), graph));
        Assert.Equal(new[] { a.Id, b.Id }, new ReorderOverlayItemsCommand(graph, [a.Id, b.Id, a.Id], ZOrderOperation.SendToBack).ItemIds);
    }

    [Fact]
    public async Task Paste_OnAMultiFrameImage_LandsOnTheShownFrame()
    {
        var copied = Rect(1, 40);
        var graph = ImageGraph(copied);
        graph.Selection.Select(copied.Id);
        var mapper = ImageMapper();
        var shownFrame = 3;
        var resolver = new DelegatePageResolver(i => i == shownFrame ? new OverlayPageContext(i, null, mapper) : null, _ => new OverlayPageContext(shownFrame, null, mapper));
        var controller = new ToolController(graph, resolver) { CurrentPageIndex = shownFrame };
        var json = controller.Copy();

        var paste = controller.Paste(json)!;
        Assert.Equal(3, OverlayCommandPages.ResolvePageIndex(paste, graph));
        await new UnifiedCommandStack().ExecuteAsync(paste, Ct);

        var pasted = Assert.IsType<RectangleItem>(graph.Items[1]);
        Assert.Equal(3, pasted.PageIndex);
        Assert.Null(pasted.PageId);
        Assert.Equal(1, copied.PageIndex);
    }
}
