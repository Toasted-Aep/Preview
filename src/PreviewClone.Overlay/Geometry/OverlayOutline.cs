using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Geometry;

/// <summary>
/// Builds the geometric outline (centre line, document space) of overlay items. It is the single source of shape
/// geometry used by the drawing builder, hit testing and the annotation converter.
/// </summary>
public static class OverlayOutline
{
    /// <summary>Returns the outline of an item in document space.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The outline path (closed figures for closed shapes; open figures for lines and ink).</returns>
    public static OverlayPath Build(OverlayItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var b = new OverlayPathBuilder();
        switch (item)
        {
            case SketchItem sketch:
                return Build(sketch.GetDisplayedItem());
            case LineItem line:
                b.MoveTo(line.Start).LineTo(line.End);
                break;
            case ArrowItem arrow:
                b.MoveTo(arrow.Start);
                if (arrow.Control is { } control)
                {
                    b.QuadTo(control, arrow.End);
                }
                else
                {
                    b.LineTo(arrow.End);
                }

                break;
            case RectangleItem rect:
                b.AddRectangle(rect.Rect);
                break;
            case RoundedRectangleItem rounded:
                b.AddRoundedRectangle(rounded.Rect, rounded.EffectiveCornerRadius);
                break;
            case OvalItem oval:
                b.AddEllipse(oval.Rect);
                break;
            case SpeechBubbleItem bubble:
                AddSpeechBubble(b, bubble);
                break;
            case StarItem star:
                b.AddPolyline(star.GetVertices(), closed: true);
                break;
            case PolygonItem polygon:
                b.AddPolyline(polygon.Vertices, closed: true);
                break;
            case FreehandItem ink:
                foreach (var stroke in ink.Strokes.Where(s => s.Count > 0))
                {
                    b.MoveTo(stroke[0].Position);
                    if (stroke.Count == 1)
                    {
                        b.LineTo(stroke[0].Position);
                    }

                    for (var i = 1; i < stroke.Count; i++)
                    {
                        b.LineTo(stroke[i].Position);
                    }
                }

                break;
            case TextBoxItem text:
                b.AddRectangle(text.Rect);
                break;
            case StickyNoteItem note:
                b.AddRectangle(note.Rect);
                break;
            case LoupeItem loupe:
                b.AddCircle(loupe.Center, loupe.Radius);
                break;
            case HighlightMaskItem mask:
                if (mask.Shape == SpotlightShape.Ellipse)
                {
                    b.AddEllipse(mask.Rect);
                }
                else
                {
                    b.AddRectangle(mask.Rect);
                }

                break;
            case TextMarkupItem markup:
                foreach (var quad in markup.Quads)
                {
                    b.AddRectangle(quad);
                }

                break;
            case StagedRedactionItem redaction:
                b.AddRectangle(redaction.Rect);
                break;
            case PreservedAnnotationItem preserved:
                AddRecordOutline(b, preserved.Record);
                break;
            case SignatureItem signature:
                AddContours(b, signature.Contours);
                break;
            case FormTextItem formText:
                b.AddRectangle(formText.Rect);
                break;
            default:
                b.AddRectangle(item.Bounds);
                break;
        }

        return b.Build();
    }

    /// <summary>Returns a value indicating whether the item's outline encloses an area that hit testing treats as solid.</summary>
    /// <param name="item">The item.</param>
    /// <returns><see langword="true"/> when a click inside the outline selects the item.</returns>
    public static bool IsSolid(OverlayItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item switch
        {
            SketchItem sketch => IsSolid(sketch.GetDisplayedItem()),
            LineItem or ArrowItem or FreehandItem => false,
            TextBoxItem or StickyNoteItem or LoupeItem or HighlightMaskItem or TextMarkupItem or StagedRedactionItem or PreservedAnnotationItem or SignatureItem or FormTextItem => true,
            _ => item.Style.HasFill,
        };
    }

    /// <summary>Appends closed cubic Bézier contours (one figure each) to a path builder.</summary>
    /// <param name="builder">The builder.</param>
    /// <param name="contours">The contours.</param>
    public static void AddContours(OverlayPathBuilder builder, IEnumerable<BezierContour> contours)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(contours);
        foreach (var contour in contours)
        {
            builder.MoveTo(contour.Segments[0].P0);
            foreach (var segment in contour.Segments)
            {
                builder.CubicTo(segment.P1, segment.P2, segment.P3);
            }

            builder.Close();
        }
    }

    /// <summary>The gap between a sticky note's icon and its open popup, in document units.</summary>
    public const double NotePopupGap = 4;

    /// <summary>
    /// Returns the rectangle of a sticky note's open popup: beside the icon on its right, top edges aligned (the visual
    /// top is the larger y on y-up PDF pages).
    /// </summary>
    /// <param name="note">The note.</param>
    /// <param name="isYAxisUp">Whether document space is y-up (PDF).</param>
    /// <returns>The popup rectangle in document units.</returns>
    public static RectD GetNotePopupRect(StickyNoteItem note, bool isYAxisUp)
    {
        ArgumentNullException.ThrowIfNull(note);
        var size = note.PopupSize;
        var y = isYAxisUp ? note.Rect.Bottom - size.Height : note.Rect.Top;
        return new RectD(note.Rect.Right + NotePopupGap, y, size.Width, size.Height);
    }

    private static void AddSpeechBubble(OverlayPathBuilder b, SpeechBubbleItem bubble)
    {
        var r = bubble.Rect;
        var cr = bubble.EffectiveCornerRadius;
        if (!bubble.HasTail || r.Width <= 0 || r.Height <= 0)
        {
            b.AddRoundedRectangle(r, cr);
            return;
        }

        var tip = bubble.TailTip;
        var c = r.Center;
        var nx = (tip.X - c.X) / (r.Width / 2);
        var ny = (tip.Y - c.Y) / (r.Height / 2);

        // Edge 0 = Top (min Y), 1 = Right, 2 = Bottom (max Y), 3 = Left — the traversal order of AddRoundedRectangle.
        var edge = Math.Abs(ny) >= Math.Abs(nx) ? (ny < 0 ? 0 : 2) : (nx > 0 ? 1 : 3);
        var horizontal = edge is 0 or 2;
        var edgeMin = (horizontal ? r.Left : r.Top) + cr;
        var edgeMax = (horizontal ? r.Right : r.Bottom) - cr;
        var halfBase = Math.Min(bubble.TailBaseRatio * (horizontal ? r.Width : r.Height) / 2, Math.Max(0, (edgeMax - edgeMin) / 2));
        var along = Math.Clamp(horizontal ? tip.X : tip.Y, edgeMin + halfBase, edgeMax - halfBase);
        var lo = along - halfBase;
        var hi = along + halfBase;

        void Tail(PointD first, PointD second)
        {
            b.LineTo(first).LineTo(tip).LineTo(second);
        }

        b.MoveTo(new PointD(r.Left + cr, r.Top));
        if (edge == 0)
        {
            Tail(new PointD(lo, r.Top), new PointD(hi, r.Top));
        }

        b.LineTo(new PointD(r.Right - cr, r.Top));
        Corner(b, new PointD(r.Right, r.Top + cr), cr);
        if (edge == 1)
        {
            Tail(new PointD(r.Right, lo), new PointD(r.Right, hi));
        }

        b.LineTo(new PointD(r.Right, r.Bottom - cr));
        Corner(b, new PointD(r.Right - cr, r.Bottom), cr);
        if (edge == 2)
        {
            Tail(new PointD(hi, r.Bottom), new PointD(lo, r.Bottom));
        }

        b.LineTo(new PointD(r.Left + cr, r.Bottom));
        Corner(b, new PointD(r.Left, r.Bottom - cr), cr);
        if (edge == 3)
        {
            Tail(new PointD(r.Left, hi), new PointD(r.Left, lo));
        }

        b.LineTo(new PointD(r.Left, r.Top + cr));
        Corner(b, new PointD(r.Left + cr, r.Top), cr);
        b.Close();
    }

    private static void Corner(OverlayPathBuilder b, PointD to, double radius)
    {
        if (radius > 1e-9)
        {
            b.ArcTo(to, radius, radius, 0, false, true);
        }
        else
        {
            b.LineTo(to);
        }
    }

    private static void AddRecordOutline(OverlayPathBuilder b, AnnotationRecord record)
    {
        if (record.InkPaths is { Count: > 0 } paths)
        {
            foreach (var path in paths.Where(p => p.Count > 0))
            {
                b.AddPolyline(path, closed: false);
            }
        }
        else if (record.Vertices is { Count: >= 2 } vertices)
        {
            b.AddPolyline(vertices, closed: record.Kind == AnnotationKind.Polygon);
        }
        else if (record.QuadRects is { Count: > 0 } quads)
        {
            foreach (var quad in quads)
            {
                b.AddRectangle(quad);
            }
        }
        else
        {
            b.AddRectangle(record.Bounds);
        }
    }
}
