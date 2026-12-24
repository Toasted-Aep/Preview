using PreviewClone.Core.Geometry;
using PreviewClone.Core.Session;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Handles;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;
using static PreviewClone.Overlay.Tests.TestSupport;

namespace PreviewClone.Overlay.Tests;

public sealed class HitTestAndSceneGraphTests
{
    public static TheoryData<PageRotation> Rotations => new() { PageRotation.None, PageRotation.Rotate90, PageRotation.Rotate180, PageRotation.Rotate270 };

    [Theory]
    [MemberData(nameof(Rotations))]
    public void HitTest_OnRotatedPdfPages_UsesScreenPixelTolerance(PageRotation rotation)
    {
        var mapper = PdfMapper(rotation, zoom: 2);
        var rect = new RectangleItem { Rect = new RectD(100, 200, 150, 80) };
        var graph = PdfGraph(rect);
        var pages = Resolver(mapper);
        var hitTester = new OverlayHitTester();

        // A point on the right edge (document x = 250) and points 4 and 10 screen pixels away from it.
        var onEdge = mapper.ToScreen(new PointD(250, 240));
        var outward = mapper.ToScreen(new PointD(251, 240)) - onEdge;
        outward *= 1 / outward.Length;

        Assert.Same(rect, hitTester.HitTestItem(graph, pages, onEdge));
        Assert.Same(rect, hitTester.HitTestItem(graph, pages, onEdge + (outward * 4)));
        Assert.Null(hitTester.HitTestItem(graph, pages, onEdge + (outward * 10)));
        Assert.Null(hitTester.HitTestItem(graph, pages, mapper.ToScreen(rect.Rect.Center)));

        graph.Selection.Select(rect.Id);
        var handle = hitTester.HitTestHandle(graph, pages, mapper.ToScreen(new PointD(250, 280)) + new PointD(3, -3));
        Assert.NotNull(handle);
        Assert.Equal(HandleRole.BottomRight, handle.Value.Role);
    }

    [Fact]
    public void HitTest_ToleranceIsConfigurableAndFilledShapesHitInside()
    {
        var mapper = ImageMapper();
        var hollow = new RectangleItem { Rect = new RectD(0, 0, 100, 100), Style = OverlayStyle.Default with { StrokeWidth = 1 } };
        var filled = new OvalItem { Rect = new RectD(200, 0, 100, 100), Style = OverlayStyle.Default with { FillColor = Core.Abstractions.Annotations.ColorRgba.White } };
        var graph = ImageGraph(hollow, filled);
        var pages = Resolver(mapper);

        Assert.Same(hollow, new OverlayHitTester(6).HitTestItem(graph, pages, new PointD(104, 50)));
        Assert.Null(new OverlayHitTester(2).HitTestItem(graph, pages, new PointD(104, 50)));
        Assert.Same(filled, new OverlayHitTester().HitTestItem(graph, pages, new PointD(250, 50)));
        Assert.Equal(new[] { hollow.Id }, new OverlayHitTester().HitTestRectangle(graph, pages, new RectD(-10, -10, 50, 50)));
    }

    [Fact]
    public void HitTestItem_ReturnsTopmostOfOverlappingItems()
    {
        var mapper = ImageMapper();
        var fill = OverlayStyle.Default with { FillColor = Core.Abstractions.Annotations.ColorRgba.White };
        var bottom = new RectangleItem { Rect = new RectD(0, 0, 100, 100), Style = fill };
        var top = new RectangleItem { Rect = new RectD(50, 50, 100, 100), Style = fill };
        var graph = ImageGraph(bottom, top);

        Assert.Same(top, new OverlayHitTester().HitTestItem(graph, Resolver(mapper), new PointD(75, 75)));
        graph.SetOrder([top.Id, bottom.Id]);
        Assert.Same(bottom, new OverlayHitTester().HitTestItem(graph, Resolver(mapper), new PointD(75, 75)));
    }

    [Fact]
    public void SceneGraph_RaisesChangeKindsAndBumpsRevision()
    {
        var graph = ImageGraph();
        var events = new List<OverlayChangedEventArgs>();
        graph.OverlayChanged += (_, e) => events.Add(e);
        var rect = new RectangleItem { Rect = new RectD(0, 0, 10, 10) };

        graph.Add(rect);
        graph.Replace(rect.Translate(5, 5));
        graph.Add(new OvalItem { Rect = new RectD(0, 0, 5, 5) });
        graph.SetOrder(graph.Items.Select(i => i.Id).Reverse().ToArray());
        graph.Remove(rect.Id);

        Assert.Equal(
            [OverlayChangeKind.Added, OverlayChangeKind.Modified, OverlayChangeKind.Added, OverlayChangeKind.Reordered, OverlayChangeKind.Removed],
            events.Select(e => e.Kind).ToArray());
        Assert.Equal(new[] { rect.Id }, events[1].ItemIds);
        Assert.True(events.Select(e => e.Revision).SequenceEqual(events.Select(e => e.Revision).Order()));
        Assert.Equal(events[^1].Revision, graph.Revision);
    }

    [Fact]
    public void Selection_ToggleSelectAllPerPageAndPruneOnRemove()
    {
        var a = new RectangleItem { Rect = new RectD(0, 0, 10, 10), PageIndex = 0 };
        var b = new RectangleItem { Rect = new RectD(0, 0, 10, 10), PageIndex = 1 };
        var c = new RectangleItem { Rect = new RectD(0, 0, 10, 10), PageIndex = 1 };
        var graph = PdfGraph(a, b, c);
        var changes = 0;
        graph.Selection.SelectionChanged += (_, _) => changes++;

        graph.Selection.Select(a.Id);
        graph.Selection.Select(b.Id, SelectionModifier.Toggle);
        Assert.True(graph.Selection.IsMultiSelection);
        Assert.Equal(b.Id, graph.Selection.PrimaryId);

        graph.Selection.SelectAll(pageIndex: 1);
        Assert.Equal(new[] { b.Id, c.Id }.Order(), graph.Selection.SelectedIds.Order());

        graph.Remove(b.Id);
        Assert.Equal(new[] { c.Id }, graph.Selection.SelectedIds);
        Assert.True(changes >= 4);
    }

    [Fact]
    public void ZOrder_ComputeOrderMovesSelectionAsABlock()
    {
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        var moving = new HashSet<Guid> { ids[1] };

        Assert.Equal(new[] { ids[0], ids[2], ids[3], ids[1] }, ReorderOverlayItemsCommand.ComputeOrder(ids, moving, ZOrderOperation.BringToFront));
        Assert.Equal(new[] { ids[1], ids[0], ids[2], ids[3] }, ReorderOverlayItemsCommand.ComputeOrder(ids, moving, ZOrderOperation.SendToBack));
        Assert.Equal(new[] { ids[0], ids[2], ids[1], ids[3] }, ReorderOverlayItemsCommand.ComputeOrder(ids, moving, ZOrderOperation.BringForward));
        Assert.Equal(new[] { ids[1], ids[0], ids[2], ids[3] }, ReorderOverlayItemsCommand.ComputeOrder(ids, moving, ZOrderOperation.SendBackward));
    }

    [Fact]
    public void SyncPageIndices_FollowsPageIdsAfterReorder()
    {
        var pageA = Guid.NewGuid();
        var pageB = Guid.NewGuid();
        var onA = new RectangleItem { Rect = new RectD(0, 0, 10, 10), PageIndex = 0, PageId = pageA };
        var onB = new RectangleItem { Rect = new RectD(0, 0, 10, 10), PageIndex = 1, PageId = pageB };
        var graph = PdfGraph(onA, onB);

        var orphans = graph.SyncPageIndices(id => id == pageA ? 1 : null);

        Assert.Equal(1, graph.Find(onA.Id)!.PageIndex);
        Assert.Equal(new[] { onB.Id }, orphans);
    }
}
