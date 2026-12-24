using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Handles;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Interaction;

/// <summary>
/// Hit testing of markup items and their handles. All tolerances are in <b>screen pixels</b>; positions are converted
/// through each item's page <see cref="IDocumentCoordinateMapper"/>, so results are correct on rotated and zoomed pages.
/// </summary>
public sealed class OverlayHitTester
{
    /// <summary>The default tolerance in screen pixels.</summary>
    public const double DefaultTolerancePixels = 6;

    /// <summary>Initializes the hit tester.</summary>
    /// <param name="tolerancePixels">The pick tolerance in screen pixels.</param>
    public OverlayHitTester(double tolerancePixels = DefaultTolerancePixels)
    {
        TolerancePixels = double.IsFinite(tolerancePixels) && tolerancePixels >= 0
            ? tolerancePixels
            : throw new ArgumentOutOfRangeException(nameof(tolerancePixels), tolerancePixels, "The tolerance must be a non-negative number.");
    }

    /// <summary>Gets the pick tolerance in screen pixels.</summary>
    public double TolerancePixels { get; }

    /// <summary>
    /// Returns the handle of a selected item under <paramref name="screen"/>, preferring the front-most item, then green
    /// parametric handles over blue bounds handles, then the nearest handle.
    /// </summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="pages">The page resolver.</param>
    /// <param name="screen">The point in screen pixels.</param>
    /// <returns>The handle, or <see langword="null"/>.</returns>
    public OverlayHandle? HitTestHandle(OverlaySceneGraph graph, IOverlayPageResolver pages, PointD screen)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(pages);
        foreach (var item in graph.GetSelectedItems().Reverse())
        {
            if (pages.GetPage(item.PageIndex)?.Mapper is not { } mapper)
            {
                continue;
            }

            if (HitTestHandle(item, mapper, screen) is { } handle)
            {
                return handle;
            }
        }

        return null;
    }

    /// <summary>Returns the handle of one item under <paramref name="screen"/>.</summary>
    /// <param name="item">The item.</param>
    /// <param name="mapper">The item's page mapper.</param>
    /// <param name="screen">The point in screen pixels.</param>
    /// <returns>The handle, or <see langword="null"/>.</returns>
    public OverlayHandle? HitTestHandle(OverlayItem item, IDocumentCoordinateMapper mapper, PointD screen)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(mapper);
        OverlayHandle? best = null;
        var bestScore = double.MaxValue;
        foreach (var handle in HandleLayout.GetHandles(item))
        {
            var distance = mapper.ToScreen(handle.Position).DistanceTo(screen);
            if (distance > TolerancePixels)
            {
                continue;
            }

            // Parametric (green) handles win ties with bounds (blue) handles; insert-vertex handles lose only to real vertices.
            var score = distance + (handle.Kind == HandleKind.Bounds ? 0.5 : 0) + (handle.Role == HandleRole.InsertVertex ? 0.25 : 0);
            if (score < bestScore)
            {
                bestScore = score;
                best = handle;
            }
        }

        return best;
    }

    /// <summary>Returns the front-most item under <paramref name="screen"/>.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="pages">The page resolver.</param>
    /// <param name="screen">The point in screen pixels.</param>
    /// <returns>The item, or <see langword="null"/>.</returns>
    public OverlayItem? HitTestItem(OverlaySceneGraph graph, IOverlayPageResolver pages, PointD screen)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(pages);
        for (var i = graph.Items.Count - 1; i >= 0; i--)
        {
            var item = graph.Items[i];
            if (pages.GetPage(item.PageIndex)?.Mapper is { } mapper && HitTest(item, mapper, screen, graph.IsYAxisUp))
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>Returns a value indicating whether <paramref name="screen"/> hits an item's outline or solid area.</summary>
    /// <param name="item">The item.</param>
    /// <param name="mapper">The item's page mapper.</param>
    /// <param name="screen">The point in screen pixels.</param>
    /// <param name="isYAxisUp">Whether document space is y-up (affects the sticky-note popup placement).</param>
    /// <returns>Whether the item is hit.</returns>
    public bool HitTest(OverlayItem item, IDocumentCoordinateMapper mapper, PointD screen, bool isYAxisUp = false)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(mapper);
        var doc = mapper.ToDocument(screen);
        var tolerance = mapper.ScreenToDocumentLength(TolerancePixels) + (item.Style.HasStroke ? item.Style.StrokeWidth / 2 : 0);
        if (!item.Bounds.Normalize().Inflate(tolerance * 4 + 1e-9).Contains(doc) && item is not StickyNoteItem { IsExpanded: true })
        {
            return false;
        }

        if (item is StickyNoteItem { IsExpanded: true } note && OverlayOutline.GetNotePopupRect(note, isYAxisUp).Contains(doc))
        {
            return true;
        }

        var figures = OverlayOutline.Build(item).Flatten(Math.Max(1e-3, tolerance / 4));
        var solid = OverlayOutline.IsSolid(item);
        foreach (var figure in figures)
        {
            var points = figure.Points;
            var count = figure.IsClosed ? points.Count : points.Count - 1;
            if (points.Count == 1 && points[0].DistanceTo(doc) <= tolerance)
            {
                return true;
            }

            for (var i = 0; i < count; i++)
            {
                if (DistanceToSegment(doc, points[i], points[(i + 1) % points.Count]) <= tolerance)
                {
                    return true;
                }
            }

            if (solid && figure.IsClosed && Contains(points, doc))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns the items whose screen bounds intersect a screen rectangle (marquee selection).</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="pages">The page resolver.</param>
    /// <param name="screenRect">The rectangle in screen pixels.</param>
    /// <returns>The identifiers in z-order.</returns>
    public IReadOnlyList<Guid> HitTestRectangle(OverlaySceneGraph graph, IOverlayPageResolver pages, RectD screenRect)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(pages);
        var marquee = screenRect.Normalize();
        var result = new List<Guid>();
        foreach (var item in graph.Items)
        {
            if (pages.GetPage(item.PageIndex)?.Mapper is not { } mapper)
            {
                continue;
            }

            // Inflate so that zero-extent items (horizontal lines) can still intersect.
            var bounds = mapper.ToScreen(item.Bounds.Normalize()).Normalize().Inflate(0.5);
            if (bounds.IntersectsWith(marquee))
            {
                result.Add(item.Id);
            }
        }

        return result;
    }

    /// <summary>Returns the cursor for hovering over a handle (resize cursors follow the handle's on-screen direction).</summary>
    /// <param name="item">The item the handle belongs to.</param>
    /// <param name="handle">The handle.</param>
    /// <param name="mapper">The item's page mapper.</param>
    /// <returns>The cursor.</returns>
    public static OverlayCursor GetHandleCursor(OverlayItem item, OverlayHandle handle, IDocumentCoordinateMapper mapper)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(mapper);
        if (!handle.IsResizeHandle)
        {
            return handle.Role == HandleRole.Move ? OverlayCursor.Move : OverlayCursor.Crosshair;
        }

        var d = mapper.ToScreen(handle.Position) - mapper.ToScreen(item.Bounds.Normalize().Center);
        var angle = Math.Atan2(d.Y, d.X) * 180 / Math.PI;
        var octant = (int)Math.Round(((angle % 180) + 180) % 180 / 45) % 4;
        return octant switch
        {
            0 => OverlayCursor.ResizeEastWest,
            1 => OverlayCursor.ResizeNorthwestSoutheast,
            2 => OverlayCursor.ResizeNorthSouth,
            _ => OverlayCursor.ResizeNortheastSouthwest,
        };
    }

    private static double DistanceToSegment(PointD p, PointD a, PointD b)
    {
        var ab = b - a;
        var lengthSquared = (ab.X * ab.X) + (ab.Y * ab.Y);
        if (lengthSquared < 1e-24)
        {
            return p.DistanceTo(a);
        }

        var t = Math.Clamp((((p.X - a.X) * ab.X) + ((p.Y - a.Y) * ab.Y)) / lengthSquared, 0, 1);
        return p.DistanceTo(new PointD(a.X + (ab.X * t), a.Y + (ab.Y * t)));
    }

    private static bool Contains(IReadOnlyList<PointD> polygon, PointD p)
    {
        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var a = polygon[i];
            var b = polygon[j];
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < ((b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y)) + a.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }
}
