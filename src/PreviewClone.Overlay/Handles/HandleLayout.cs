using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Handles;

/// <summary>
/// Lays out the handles of markup items in document space. Parametric (green) handles come first in the returned list,
/// so they win ties during hit testing.
/// </summary>
/// <remarks>
/// <list type="table">
/// <item><term>Line</term><description>green start/end.</description></item>
/// <item><term>Arrow</term><description>green start/end + curve handle at the curve midpoint.</description></item>
/// <item><term>Rectangle, oval, text box, freehand, highlight mask, redaction</term><description>eight blue.</description></item>
/// <item><term>Rounded rectangle</term><description>eight blue + green corner radius.</description></item>
/// <item><term>Speech bubble</term><description>eight blue + green tail tip.</description></item>
/// <item><term>Star</term><description>eight blue + green inner radius.</description></item>
/// <item><term>Polygon</term><description>eight blue + green vertices + green add-vertex handles on edge midpoints.</description></item>
/// <item><term>Loupe</term><description>eight blue (proportional) + green magnification dial on the rim.</description></item>
/// <item><term>Sketch</term><description>the handles of the displayed representation.</description></item>
/// <item><term>Sticky note, preserved annotation</term><description>none (move only).</description></item>
/// <item><term>Text markup</term><description>none (anchored to text).</description></item>
/// </list>
/// </remarks>
public static class HandleLayout
{
    /// <summary>The start angle of the loupe magnification dial, in degrees (document space, +X towards +Y).</summary>
    public const double LoupeDialStartDegrees = 0;

    /// <summary>The sweep of the loupe magnification dial from minimum to maximum magnification, in degrees.</summary>
    public const double LoupeDialSweepDegrees = 270;

    private static readonly HandleRole[] BoundsRoles =
    [
        HandleRole.TopLeft, HandleRole.Top, HandleRole.TopRight, HandleRole.Right,
        HandleRole.BottomRight, HandleRole.Bottom, HandleRole.BottomLeft, HandleRole.Left,
    ];

    /// <summary>Returns the glyph handles of an item (the body move handle is not included).</summary>
    /// <param name="item">The item.</param>
    /// <returns>The handles, parametric first.</returns>
    public static IReadOnlyList<OverlayHandle> GetHandles(OverlayItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is SketchItem sketch)
        {
            return GetHandles(sketch.GetDisplayedItem());
        }

        var handles = new List<OverlayHandle>();
        AddParametricHandles(item, handles);
        if (item.HasBoundsHandles)
        {
            AddBoundsHandles(item.Id, item.Bounds, handles);
        }

        return handles;
    }

    /// <summary>Returns the document-space position of a bounds role on a rectangle.</summary>
    /// <param name="bounds">The rectangle.</param>
    /// <param name="role">A bounds role (or <see cref="HandleRole.Move"/> for the centre).</param>
    /// <returns>The position.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="role"/> is not a bounds role.</exception>
    public static PointD GetBoundsHandlePosition(RectD bounds, HandleRole role)
    {
        var r = bounds.Normalize();
        var c = r.Center;
        return role switch
        {
            HandleRole.TopLeft => r.TopLeft,
            HandleRole.Top => new PointD(c.X, r.Top),
            HandleRole.TopRight => r.TopRight,
            HandleRole.Right => new PointD(r.Right, c.Y),
            HandleRole.BottomRight => r.BottomRight,
            HandleRole.Bottom => new PointD(c.X, r.Bottom),
            HandleRole.BottomLeft => r.BottomLeft,
            HandleRole.Left => new PointD(r.Left, c.Y),
            HandleRole.Move => c,
            _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Not a bounds handle role."),
        };
    }

    /// <summary>Returns the dial angle (degrees) at which the loupe magnification handle sits.</summary>
    /// <param name="magnification">The magnification.</param>
    /// <returns>The angle in document space.</returns>
    public static double GetLoupeDialAngle(double magnification)
    {
        var fraction = (Math.Clamp(magnification, LoupeItem.MinMagnification, LoupeItem.MaxMagnification) - LoupeItem.MinMagnification)
                       / (LoupeItem.MaxMagnification - LoupeItem.MinMagnification);
        return LoupeDialStartDegrees + (fraction * LoupeDialSweepDegrees);
    }

    /// <summary>
    /// Returns the magnification for a dial angle. Angles in the dial's dead zone snap to the nearer end.
    /// </summary>
    /// <param name="angleDegrees">The angle of the pointer around the loupe centre (document space).</param>
    /// <returns>The magnification.</returns>
    public static double GetMagnificationForDialAngle(double angleDegrees)
    {
        var relative = (angleDegrees - LoupeDialStartDegrees) % 360;
        if (relative < 0)
        {
            relative += 360;
        }

        double fraction;
        if (relative <= LoupeDialSweepDegrees)
        {
            fraction = relative / LoupeDialSweepDegrees;
        }
        else
        {
            var deadZoneMiddle = LoupeDialSweepDegrees + ((360 - LoupeDialSweepDegrees) / 2);
            fraction = relative >= deadZoneMiddle ? 0 : 1;
        }

        return LoupeItem.MinMagnification + (fraction * (LoupeItem.MaxMagnification - LoupeItem.MinMagnification));
    }

    /// <summary>Returns the document position of the loupe magnification handle.</summary>
    /// <param name="loupe">The loupe.</param>
    /// <returns>The position on the rim.</returns>
    public static PointD GetLoupeDialPosition(LoupeItem loupe)
    {
        ArgumentNullException.ThrowIfNull(loupe);
        var angle = GetLoupeDialAngle(loupe.Magnification) * Math.PI / 180;
        return new PointD(loupe.Center.X + (loupe.Radius * Math.Cos(angle)), loupe.Center.Y + (loupe.Radius * Math.Sin(angle)));
    }

    /// <summary>Returns the document position of a rounded rectangle's corner-radius handle.</summary>
    /// <param name="item">The rounded rectangle.</param>
    /// <returns>The position on the min-Y edge, the effective radius away from the min-X corner.</returns>
    public static PointD GetCornerRadiusPosition(RoundedRectangleItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new PointD(item.Rect.Left + item.EffectiveCornerRadius, item.Rect.Top);
    }

    private static void AddParametricHandles(OverlayItem item, List<OverlayHandle> handles)
    {
        var id = item.Id;
        switch (item)
        {
            case LineItem line:
                handles.Add(new OverlayHandle(id, HandleKind.Parametric, HandleRole.LineStart, 0, line.Start));
                handles.Add(new OverlayHandle(id, HandleKind.Parametric, HandleRole.LineEnd, 0, line.End));
                break;
            case ArrowItem arrow:
                handles.Add(new OverlayHandle(id, HandleKind.Parametric, HandleRole.LineStart, 0, arrow.Start));
                handles.Add(new OverlayHandle(id, HandleKind.Parametric, HandleRole.LineEnd, 0, arrow.End));
                handles.Add(new OverlayHandle(id, HandleKind.Parametric, HandleRole.CurveControl, 0, arrow.Midpoint));
                break;
            case RoundedRectangleItem rounded:
                handles.Add(new OverlayHandle(id, HandleKind.Parametric, HandleRole.CornerRadius, 0, GetCornerRadiusPosition(rounded)));
                break;
            case SpeechBubbleItem bubble:
                handles.Add(new OverlayHandle(id, HandleKind.Parametric, HandleRole.TailTip, 0, bubble.TailTip));
                break;
            case StarItem star:
                handles.Add(new OverlayHandle(id, HandleKind.Parametric, HandleRole.StarInnerRadius, 0, star.FirstInnerVertex));
                break;
            case PolygonItem polygon:
                var vertices = polygon.Vertices;
                for (var i = 0; i < vertices.Count; i++)
                {
                    handles.Add(new OverlayHandle(id, HandleKind.Parametric, HandleRole.Vertex, i, vertices[i]));
                }

                if (vertices.Count >= 2)
                {
                    for (var i = 0; i < vertices.Count; i++)
                    {
                        var a = vertices[i];
                        var b = vertices[(i + 1) % vertices.Count];
                        handles.Add(new OverlayHandle(id, HandleKind.Parametric, HandleRole.InsertVertex, i, new PointD((a.X + b.X) / 2, (a.Y + b.Y) / 2)));
                    }
                }

                break;
            case LoupeItem loupe:
                handles.Add(new OverlayHandle(id, HandleKind.Parametric, HandleRole.LoupeMagnification, 0, GetLoupeDialPosition(loupe)));
                break;
        }
    }

    private static void AddBoundsHandles(Guid id, RectD bounds, List<OverlayHandle> handles)
    {
        foreach (var role in BoundsRoles)
        {
            handles.Add(new OverlayHandle(id, HandleKind.Bounds, role, 0, GetBoundsHandlePosition(bounds, role)));
        }
    }
}
