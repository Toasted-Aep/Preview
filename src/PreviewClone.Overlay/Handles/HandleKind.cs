namespace PreviewClone.Overlay.Handles;

/// <summary>The two handle families of the dual-colour handle UX (SPEC section 4).</summary>
public enum HandleKind
{
    /// <summary>Blue handles: bounding-box resize (eight handles) and move.</summary>
    Bounds,

    /// <summary>
    /// Green handles: parametric edits (line endpoints, arrow curve, corner radius, polygon vertices, speech-bubble tail,
    /// star inner radius, loupe magnification).
    /// </summary>
    Parametric,
}

/// <summary>
/// What a handle edits. Bounds roles use <see cref="Core.Geometry.RectD"/> naming in <b>document</b> space:
/// "Top" is the minimum-Y edge and "Left" the minimum-X edge (on a PDF page, whose y axis points up, the "Top" role is
/// therefore drawn at the visual bottom of an unrotated page). Use <see cref="Interaction.OverlayHitTester.GetHandleCursor"/> for the
/// on-screen resize cursor.
/// </summary>
public enum HandleRole
{
    /// <summary>The item body: dragging moves the item (no glyph).</summary>
    Move,

    /// <summary>The (min X, min Y) corner.</summary>
    TopLeft,

    /// <summary>The min-Y edge midpoint.</summary>
    Top,

    /// <summary>The (max X, min Y) corner.</summary>
    TopRight,

    /// <summary>The max-X edge midpoint.</summary>
    Right,

    /// <summary>The (max X, max Y) corner.</summary>
    BottomRight,

    /// <summary>The max-Y edge midpoint.</summary>
    Bottom,

    /// <summary>The (min X, max Y) corner.</summary>
    BottomLeft,

    /// <summary>The min-X edge midpoint.</summary>
    Left,

    /// <summary>The first endpoint of a line or arrow.</summary>
    LineStart,

    /// <summary>The second endpoint of a line or arrow.</summary>
    LineEnd,

    /// <summary>The curve handle of an arrow (at the curve midpoint).</summary>
    CurveControl,

    /// <summary>The corner radius of a rounded rectangle.</summary>
    CornerRadius,

    /// <summary>A polygon vertex (<see cref="OverlayHandle.Index"/> = vertex index).</summary>
    Vertex,

    /// <summary>An add-vertex handle on a polygon edge midpoint (<see cref="OverlayHandle.Index"/> = edge index).</summary>
    InsertVertex,

    /// <summary>The tip of a speech bubble's tail.</summary>
    TailTip,

    /// <summary>The inner radius of a star.</summary>
    StarInnerRadius,

    /// <summary>The magnification dial of a loupe.</summary>
    LoupeMagnification,
}

/// <summary>The pointer cursor the App should show over a handle or item.</summary>
public enum OverlayCursor
{
    /// <summary>The default arrow.</summary>
    Arrow,

    /// <summary>Four-way move.</summary>
    Move,

    /// <summary>Vertical resize.</summary>
    ResizeNorthSouth,

    /// <summary>Horizontal resize.</summary>
    ResizeEastWest,

    /// <summary>Diagonal resize, top-left to bottom-right.</summary>
    ResizeNorthwestSoutheast,

    /// <summary>Diagonal resize, top-right to bottom-left.</summary>
    ResizeNortheastSouthwest,

    /// <summary>Precise point editing (parametric handles).</summary>
    Crosshair,
}
