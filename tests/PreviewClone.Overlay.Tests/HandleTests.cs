using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Handles;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;
using static PreviewClone.Overlay.Tests.TestSupport;

namespace PreviewClone.Overlay.Tests;

public sealed class HandleTests
{
    public static TheoryData<OverlayItemKind, int, HandleRole[]> ExpectedHandles => new()
    {
        { OverlayItemKind.Line, 0, [HandleRole.LineStart, HandleRole.LineEnd] },
        { OverlayItemKind.Arrow, 0, [HandleRole.LineStart, HandleRole.LineEnd, HandleRole.CurveControl] },
        { OverlayItemKind.Rectangle, 8, [] },
        { OverlayItemKind.RoundedRectangle, 8, [HandleRole.CornerRadius] },
        { OverlayItemKind.Oval, 8, [] },
        { OverlayItemKind.SpeechBubble, 8, [HandleRole.TailTip] },
        { OverlayItemKind.Star, 8, [HandleRole.StarInnerRadius] },
        { OverlayItemKind.Polygon, 8, [HandleRole.Vertex, HandleRole.Vertex, HandleRole.Vertex, HandleRole.InsertVertex, HandleRole.InsertVertex, HandleRole.InsertVertex] },
        { OverlayItemKind.Freehand, 8, [] },
        { OverlayItemKind.Sketch, 8, [] },
        { OverlayItemKind.TextBox, 8, [] },
        { OverlayItemKind.StickyNote, 0, [] },
        { OverlayItemKind.Loupe, 8, [HandleRole.LoupeMagnification] },
        { OverlayItemKind.HighlightMask, 8, [] },
        { OverlayItemKind.TextMarkup, 0, [] },
        { OverlayItemKind.StagedRedaction, 8, [] },
    };

    [Theory]
    [MemberData(nameof(ExpectedHandles))]
    public void HandleLayout_EveryItemKind_HasBlueBoundsAndGreenParametricHandles(OverlayItemKind kind, int boundsCount, HandleRole[] parametric)
    {
        var item = AllItemKinds().Single(i => i.Kind == kind);

        var handles = HandleLayout.GetHandles(item);

        var bounds = handles.Where(h => h.Kind == HandleKind.Bounds).ToArray();
        Assert.Equal(boundsCount, bounds.Length);
        Assert.All(bounds, h => Assert.True(h.IsResizeHandle));
        Assert.All(bounds, h => Assert.Equal(OverlayHandle.BoundsColor, h.Color));
        Assert.Equal(parametric, handles.Where(h => h.Kind == HandleKind.Parametric).Select(h => h.Role).ToArray());
        Assert.All(handles.Where(h => h.Kind == HandleKind.Parametric), h => Assert.Equal(OverlayHandle.ParametricColor, h.Color));
        Assert.All(handles, h => Assert.Equal(item.Id, h.ItemId));
        if (boundsCount == 8)
        {
            var r = item.Bounds.Normalize();
            Near(new PointD(r.Right, r.Bottom), bounds.Single(h => h.Role == HandleRole.BottomRight).Position);
            Near(new PointD(r.X, r.Center.Y), bounds.Single(h => h.Role == HandleRole.Left).Position);
        }
    }

    [Fact]
    public void ResizeDrag_FreeCorner_MovesOnlyThatCorner()
    {
        var rect = new RectangleItem { Rect = new RectD(10, 10, 100, 50) };
        var handle = Handle(rect, HandleRole.BottomRight);

        var edited = (RectangleItem)HandleDragMath.ApplyDrag(rect, handle, new PointD(110, 60), new PointD(130, 90), PointerModifiers.None, ImageMapper());

        Near(new RectD(10, 10, 120, 80), edited.Rect);
        Assert.Equal(rect.Id, edited.Id);
    }

    [Fact]
    public void ResizeDrag_ShiftKeepsProportionsAndAltScalesFromCentre()
    {
        var rect = new RectangleItem { Rect = new RectD(10, 10, 100, 50) };

        var proportional = (RectangleItem)HandleDragMath.ApplyDrag(rect, Handle(rect, HandleRole.BottomRight), new PointD(110, 60), new PointD(210, 70), PointerModifiers.Shift, ImageMapper());
        var fromCentre = (RectangleItem)HandleDragMath.ApplyDrag(rect, Handle(rect, HandleRole.Right), new PointD(110, 35), new PointD(120, 35), PointerModifiers.Alt, ImageMapper());

        Near(new RectD(10, 10, 200, 100), proportional.Rect);
        Near(new RectD(0, 10, 120, 50), fromCentre.Rect);
    }

    [Fact]
    public void LineEndpointDrag_ShiftSnapsTo45Degrees()
    {
        var line = new LineItem { Start = new PointD(0, 0), End = new PointD(100, 0) };

        var free = (LineItem)HandleDragMath.ApplyDrag(line, Handle(line, HandleRole.LineEnd), line.End, new PointD(100, 90), PointerModifiers.None, ImageMapper());
        var snapped = (LineItem)HandleDragMath.ApplyDrag(line, Handle(line, HandleRole.LineEnd), line.End, new PointD(100, 90), PointerModifiers.Shift, ImageMapper());
        var start = (LineItem)HandleDragMath.ApplyDrag(line, Handle(line, HandleRole.LineStart), line.Start, new PointD(-20, 5), PointerModifiers.None, ImageMapper());

        Near(new PointD(100, 90), free.End);
        Near(snapped.End.X, snapped.End.Y);
        Assert.True(snapped.End.X > 90);
        Near(new PointD(-20, 5), start.Start);
        Near(line.End, start.End);
    }

    [Fact]
    public void CurveControlDrag_BendsArrowThroughPointerAndStraightensNearChord()
    {
        var arrow = new ArrowItem { Start = new PointD(0, 0), End = new PointD(100, 0) };
        var handle = Handle(arrow, HandleRole.CurveControl);

        var bent = (ArrowItem)HandleDragMath.ApplyDrag(arrow, handle, handle.Position, new PointD(50, 30), PointerModifiers.None, ImageMapper());
        var straightened = (ArrowItem)HandleDragMath.ApplyDrag(bent, Handle(bent, HandleRole.CurveControl), bent.Midpoint, new PointD(50, 2), PointerModifiers.None, ImageMapper());

        Assert.True(bent.IsCurved);
        Near(new PointD(50, 30), bent.Midpoint);
        Assert.False(straightened.IsCurved);
    }

    [Fact]
    public void CornerRadiusDrag_FollowsPointerAndClampsToHalfTheShortSide()
    {
        var rounded = new RoundedRectangleItem { Rect = new RectD(0, 0, 100, 60), CornerRadius = 5 };
        var handle = Handle(rounded, HandleRole.CornerRadius);

        var edited = (RoundedRectangleItem)HandleDragMath.ApplyDrag(rounded, handle, handle.Position, new PointD(20, handle.Position.Y), PointerModifiers.None, ImageMapper());
        var clamped = (RoundedRectangleItem)HandleDragMath.ApplyDrag(rounded, handle, handle.Position, new PointD(90, handle.Position.Y), PointerModifiers.None, ImageMapper());

        Near(20, edited.CornerRadius);
        Near(30, clamped.CornerRadius);
    }

    [Fact]
    public void PolygonHandles_MoveVertexAndInsertVertexOnEdge()
    {
        var polygon = new PolygonItem { Vertices = [new PointD(0, 0), new PointD(100, 0), new PointD(50, 80)] };
        var vertex = HandleLayout.GetHandles(polygon).First(h => h.Role == HandleRole.Vertex && h.Index == 2);
        var insert = HandleLayout.GetHandles(polygon).First(h => h.Role == HandleRole.InsertVertex && h.Index == 0);

        var moved = (PolygonItem)HandleDragMath.ApplyDrag(polygon, vertex, vertex.Position, new PointD(50, 100), PointerModifiers.None, ImageMapper());
        var inserted = (PolygonItem)HandleDragMath.ApplyDrag(polygon, insert, insert.Position, new PointD(50, -20), PointerModifiers.None, ImageMapper());

        Near(new PointD(50, 100), moved.Vertices[2]);
        Assert.Equal(4, inserted.Vertices.Count);
        Near(new PointD(50, -20), inserted.Vertices[1]);
        Assert.Equal(3, inserted.RemoveVertex(1).Vertices.Count);
    }

    [Fact]
    public void ParametricHandles_TailTipStarInnerRadiusAndLoupeMagnification()
    {
        var bubble = new SpeechBubbleItem { Rect = new RectD(0, 0, 100, 50), TailTip = new PointD(20, 80) };
        var star = new StarItem { Rect = new RectD(0, 0, 100, 100), InnerRadiusRatio = 0.5 };
        var loupe = new LoupeItem { Center = new PointD(0, 0), Radius = 50, Magnification = 2 };
        var mapper = ImageMapper();

        var tail = (SpeechBubbleItem)HandleDragMath.ApplyDrag(bubble, Handle(bubble, HandleRole.TailTip), bubble.TailTip, new PointD(-30, 90), PointerModifiers.None, mapper);
        var starHandle = Handle(star, HandleRole.StarInnerRadius);
        var c = star.Center;
        var fatter = (StarItem)HandleDragMath.ApplyDrag(star, starHandle, starHandle.Position, c + ((starHandle.Position - c) * 1.4), PointerModifiers.None, mapper);
        var dialHandle = Handle(loupe, HandleRole.LoupeMagnification);
        var targetAngle = HandleLayout.GetLoupeDialAngle(6) * Math.PI / 180;
        var zoomed = (LoupeItem)HandleDragMath.ApplyDrag(loupe, dialHandle, dialHandle.Position, new PointD(Math.Cos(targetAngle) * 50, Math.Sin(targetAngle) * 50), PointerModifiers.None, mapper);

        Near(new PointD(-30, 90), tail.TailTip);
        Near(0.7, fatter.InnerRadiusRatio, 1e-6);
        Near(6, zoomed.Magnification, 1e-6);
        Assert.Equal(loupe.Radius, zoomed.Radius);
    }

    private static OverlayHandle Handle(OverlayItem item, HandleRole role) => HandleLayout.GetHandles(item).First(h => h.Role == role);
}
