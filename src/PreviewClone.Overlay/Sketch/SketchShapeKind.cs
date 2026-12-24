namespace PreviewClone.Overlay.Sketch;

/// <summary>The shape a Sketch stroke was recognised as.</summary>
public enum SketchShapeKind
{
    /// <summary>Not recognised: the raw stroke is kept as freehand ink.</summary>
    Freehand,

    /// <summary>A straight line.</summary>
    Line,

    /// <summary>A straight arrow (shaft plus a head drawn at the tip).</summary>
    Arrow,

    /// <summary>A rectangle (possibly rotated).</summary>
    Rectangle,

    /// <summary>A rectangle with (nearly) equal sides.</summary>
    Square,

    /// <summary>An ellipse (possibly rotated).</summary>
    Ellipse,

    /// <summary>An ellipse with (nearly) equal axes.</summary>
    Circle,

    /// <summary>A triangle.</summary>
    Triangle,

    /// <summary>A closed polygon with five to eight corners.</summary>
    Polygon,

    /// <summary>A star (outlined star or single-stroke pentagram).</summary>
    Star,
}
