using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Handles;

/// <summary>Options for a bounds resize.</summary>
/// <param name="Proportional">Keep the aspect ratio (Shift, or items that always keep it).</param>
/// <param name="FromCenter">Resize symmetrically about the centre (Alt).</param>
/// <param name="MinExtent">The smallest width/height a resize may produce, in document units.</param>
public readonly record struct ResizeOptions(bool Proportional = false, bool FromCenter = false, double MinExtent = 1);

/// <summary>
/// Pure drag maths for every handle. All inputs and outputs are in document space; when a mapper is supplied, angle and
/// axis constraints are evaluated on screen so they look right on rotated PDF pages and rotated canvases.
/// </summary>
public static class HandleDragMath
{
    /// <summary>The screen distance (pixels) within which a dragged arrow curve handle snaps back to a straight arrow.</summary>
    public const double StraightenSnapPixels = 4;

    /// <summary>
    /// Returns the affine transform that resizes <paramref name="original"/> by dragging the bounds handle
    /// <paramref name="role"/> to <paramref name="pointer"/>. Dragging past the opposite edge flips the item (negative
    /// scale).
    /// </summary>
    /// <param name="original">The item bounds when the drag started.</param>
    /// <param name="role">A bounds resize role.</param>
    /// <param name="pointer">The pointer in document units.</param>
    /// <param name="options">The constraints.</param>
    /// <returns>The transform mapping the original geometry to the resized geometry.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="role"/> is not a resize role.</exception>
    public static Matrix2D GetResizeTransform(RectD original, HandleRole role, PointD pointer, ResizeOptions options = default)
    {
        var (dirX, dirY) = role switch
        {
            HandleRole.TopLeft => (-1, -1),
            HandleRole.Top => (0, -1),
            HandleRole.TopRight => (1, -1),
            HandleRole.Right => (1, 0),
            HandleRole.BottomRight => (1, 1),
            HandleRole.Bottom => (0, 1),
            HandleRole.BottomLeft => (-1, 1),
            HandleRole.Left => (-1, 0),
            _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Not a resize handle."),
        };

        var r = original.Normalize();
        var minExtent = options.MinExtent > 0 ? options.MinExtent : 1e-6;
        var (sx, ax, degenerateX) = AxisScale(dirX, r.Left, r.Right, pointer.X, options.FromCenter, minExtent);
        var (sy, ay, degenerateY) = AxisScale(dirY, r.Top, r.Bottom, pointer.Y, options.FromCenter, minExtent);

        if (options.Proportional)
        {
            if (dirX != 0 && dirY != 0)
            {
                var magnitude = degenerateX ? Math.Abs(sy) : degenerateY ? Math.Abs(sx) : Math.Max(Math.Abs(sx), Math.Abs(sy));
                sx = Math.CopySign(magnitude, sx);
                sy = Math.CopySign(magnitude, sy);
            }
            else if (dirX != 0)
            {
                sy = Math.Abs(sx);
                ay = r.Center.Y;
                degenerateY = false;
            }
            else
            {
                sx = Math.Abs(sy);
                ax = r.Center.X;
                degenerateX = false;
            }
        }

        // A degenerate axis (zero extent, e.g. a horizontal stroke) cannot scale: translate it to follow the pointer.
        var tx = degenerateX ? pointer.X - (dirX > 0 ? r.Right : r.Left) : ax - (sx * ax);
        var ty = degenerateY ? pointer.Y - (dirY > 0 ? r.Bottom : r.Top) : ay - (sy * ay);
        if (degenerateX)
        {
            sx = 1;
        }

        if (degenerateY)
        {
            sy = 1;
        }

        return new Matrix2D(sx, 0, 0, sy, tx, ty);
    }

    /// <summary>
    /// Returns the translation for moving by the drag from <paramref name="startDocument"/> to
    /// <paramref name="currentDocument"/>; with <paramref name="constrainAxis"/> (Shift) the move is limited to the
    /// dominant screen axis.
    /// </summary>
    /// <param name="startDocument">The pointer at drag start (document units).</param>
    /// <param name="currentDocument">The current pointer (document units).</param>
    /// <param name="constrainAxis">Whether to constrain to a horizontal or vertical screen move.</param>
    /// <param name="mapper">The mapper used to evaluate the constraint on screen (optional).</param>
    /// <returns>The document-space offset.</returns>
    public static PointD GetMoveDelta(PointD startDocument, PointD currentDocument, bool constrainAxis, IDocumentCoordinateMapper? mapper)
    {
        if (!constrainAxis)
        {
            return currentDocument - startDocument;
        }

        var toScreen = mapper?.DocumentToScreen ?? Matrix2D.Identity;
        var a = toScreen.Transform(startDocument);
        var b = toScreen.Transform(currentDocument);
        var d = b - a;
        var constrained = Math.Abs(d.X) >= Math.Abs(d.Y) ? new PointD(a.X + d.X, a.Y) : new PointD(a.X, a.Y + d.Y);
        var end = mapper is null ? constrained : mapper.ToDocument(constrained);
        return end - startDocument;
    }

    /// <summary>
    /// Applies a handle drag to <paramref name="original"/> (the item as it was when the drag started) and returns the
    /// edited item. The result is computed from the original every time, so repeated calls during a drag never
    /// accumulate error.
    /// </summary>
    /// <param name="original">The item at drag start.</param>
    /// <param name="handle">The dragged handle (from <see cref="HandleLayout.GetHandles"/>), or a <see cref="HandleRole.Move"/> handle.</param>
    /// <param name="startDocument">The pointer at drag start (document units).</param>
    /// <param name="currentDocument">The current pointer (document units).</param>
    /// <param name="modifiers">The modifiers (Shift = proportional / 45-degree / axis constraint, Alt = from centre).</param>
    /// <param name="mapper">The page mapper, used for screen-space constraints; optional.</param>
    /// <returns>The edited item (same identifier).</returns>
    public static OverlayItem ApplyDrag(
        OverlayItem original,
        OverlayHandle handle,
        PointD startDocument,
        PointD currentDocument,
        PointerModifiers modifiers,
        IDocumentCoordinateMapper? mapper)
    {
        ArgumentNullException.ThrowIfNull(original);
        var shift = (modifiers & PointerModifiers.Shift) != 0;
        var alt = (modifiers & PointerModifiers.Alt) != 0;

        if (handle.Role == HandleRole.Move)
        {
            if (!original.IsMovable)
            {
                return original;
            }

            var delta = GetMoveDelta(startDocument, currentDocument, shift, mapper);
            return original.Translate(delta.X, delta.Y);
        }

        // The pointer may grab a handle slightly off-centre: keep that offset so the handle does not jump.
        var target = currentDocument - startDocument + handle.Position;

        if (handle.IsResizeHandle)
        {
            var transform = GetResizeTransform(
                original.Bounds,
                handle.Role,
                target,
                new ResizeOptions(shift || original.KeepsAspectRatio, alt, MinimumExtent(mapper)));
            return original.Transform(transform);
        }

        if (original is SketchItem sketch)
        {
            var displayed = sketch.GetDisplayedItem();
            var edited = ApplyParametric(displayed, handle, target, shift, mapper);
            return sketch.WithDisplayedItem(edited);
        }

        return ApplyParametric(original, handle, target, shift, mapper);
    }

    private static OverlayItem ApplyParametric(OverlayItem item, OverlayHandle handle, PointD target, bool shift, IDocumentCoordinateMapper? mapper)
    {
        switch (item, handle.Role)
        {
            case (LineItem line, HandleRole.LineStart):
                return line with { Start = shift ? mapper.SnapAngle(line.End, target) : target };
            case (LineItem line, HandleRole.LineEnd):
                return line with { End = shift ? mapper.SnapAngle(line.Start, target) : target };
            case (ArrowItem arrow, HandleRole.LineStart):
                return arrow with { Start = shift ? mapper.SnapAngle(arrow.End, target) : target };
            case (ArrowItem arrow, HandleRole.LineEnd):
                return arrow with { End = shift ? mapper.SnapAngle(arrow.Start, target) : target };
            case (ArrowItem arrow, HandleRole.CurveControl):
                return DragCurve(arrow, target, shift, mapper);
            case (RoundedRectangleItem rounded, HandleRole.CornerRadius):
                var radius = Math.Clamp(target.X - rounded.Rect.Left, 0, Math.Min(rounded.Rect.Width, rounded.Rect.Height) / 2);
                return rounded with { CornerRadius = radius };
            case (SpeechBubbleItem bubble, HandleRole.TailTip):
                return bubble with { TailTip = shift ? mapper.SnapAngle(bubble.Rect.Center, target) : target };
            case (StarItem star, HandleRole.StarInnerRadius):
                return DragStarInnerRadius(star, target);
            case (PolygonItem polygon, HandleRole.Vertex) when handle.Index < polygon.Vertices.Count:
                var vertex = target;
                if (shift && polygon.Vertices.Count > 1)
                {
                    var previous = polygon.Vertices[(handle.Index - 1 + polygon.Vertices.Count) % polygon.Vertices.Count];
                    vertex = mapper.SnapAngle(previous, target);
                }

                return polygon.MoveVertex(handle.Index, vertex);
            case (PolygonItem polygon, HandleRole.InsertVertex) when handle.Index < polygon.Vertices.Count:
                return polygon.InsertVertex(handle.Index, target);
            case (LoupeItem loupe, HandleRole.LoupeMagnification):
                var d = target - loupe.Center;
                if (d.Length < 1e-12)
                {
                    return loupe;
                }

                var angle = Math.Atan2(d.Y, d.X) * 180 / Math.PI;
                return loupe with { Magnification = HandleLayout.GetMagnificationForDialAngle(angle) };
            default:
                return item;
        }
    }

    private static ArrowItem DragCurve(ArrowItem arrow, PointD target, bool shift, IDocumentCoordinateMapper? mapper)
    {
        var chordMid = new PointD((arrow.Start.X + arrow.End.X) / 2, (arrow.Start.Y + arrow.End.Y) / 2);
        var midpoint = target;
        if (shift)
        {
            // Symmetric bend: keep the curve midpoint on the chord's perpendicular bisector.
            var chord = arrow.End - arrow.Start;
            var length = chord.Length;
            if (length > 1e-12)
            {
                var normal = new PointD(-chord.Y / length, chord.X / length);
                var offset = target - chordMid;
                var along = (offset.X * normal.X) + (offset.Y * normal.Y);
                midpoint = chordMid + (normal * along);
            }
        }

        var toScreen = mapper?.DocumentToScreen ?? Matrix2D.Identity;
        if (toScreen.Transform(midpoint).DistanceTo(toScreen.Transform(chordMid)) <= StraightenSnapPixels)
        {
            return arrow with { Control = null };
        }

        return arrow with { Control = ArrowItem.ControlForMidpoint(arrow.Start, arrow.End, midpoint) };
    }

    private static StarItem DragStarInnerRadius(StarItem star, PointD target)
    {
        var rx = star.Rect.Width / 2;
        var ry = star.Rect.Height / 2;
        if (rx <= 0 || ry <= 0)
        {
            return star;
        }

        var c = star.Center;
        var ux = (target.X - c.X) / rx;
        var uy = (target.Y - c.Y) / ry;
        return star with { InnerRadiusRatio = Math.Sqrt((ux * ux) + (uy * uy)) };
    }

    private static double MinimumExtent(IDocumentCoordinateMapper? mapper)
        => mapper is null ? 1 : Math.Max(1e-6, mapper.ScreenToDocumentLength(1));

    private static (double Scale, double Anchor, bool Degenerate) AxisScale(int direction, double min, double max, double pointer, bool fromCenter, double minExtent)
    {
        if (direction == 0)
        {
            return (1, min, false);
        }

        var moving = direction > 0 ? max : min;
        var anchor = fromCenter ? (min + max) / 2 : direction > 0 ? min : max;
        var originalExtent = moving - anchor;
        if (Math.Abs(originalExtent) < 1e-12)
        {
            return (1, anchor, true);
        }

        var newExtent = pointer - anchor;
        if (Math.Abs(newExtent) < minExtent)
        {
            newExtent = Math.CopySign(minExtent, newExtent == 0 ? originalExtent : newExtent);
        }

        return (newExtent / originalExtent, anchor, false);
    }
}
