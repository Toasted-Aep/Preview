using PreviewClone.Core.Abstractions.Annotations;

namespace PreviewClone.App.Overlay;

/// <summary>The active canvas tool (Markup toolbar, Highlight pill, Selection Mode and Magnify items).</summary>
public enum MarkupTool
{
    /// <summary>No tool: the canvas pans and the overlay only shows existing markup.</summary>
    None,

    /// <summary>PDF text selection.</summary>
    TextSelection,

    /// <summary>Rectangular selection (crop source on PDFs and images).</summary>
    RectangularSelection,

    /// <summary>Elliptical selection (images).</summary>
    EllipticalSelection,

    /// <summary>Lasso selection (images).</summary>
    LassoSelection,

    /// <summary>Smart Lasso edge-snapping selection (images).</summary>
    SmartLasso,

    /// <summary>Instant Alpha colour-tolerance selection (images).</summary>
    InstantAlpha,

    /// <summary>Staged (reversible) redaction boxes.</summary>
    RedactionSelection,

    /// <summary>Single-stroke sketch with shape recognition.</summary>
    Sketch,

    /// <summary>Freehand pen drawing.</summary>
    Draw,

    /// <summary>The shape chosen in <see cref="MarkupToolState.Shape"/>.</summary>
    Shape,

    /// <summary>Highlight mask (dimmed surround spotlight).</summary>
    HighlightMask,

    /// <summary>Stackable circular loupe annotation.</summary>
    Loupe,

    /// <summary>Text box.</summary>
    TextBox,

    /// <summary>Collapsible sticky note.</summary>
    StickyNote,

    /// <summary>Text markup (highlight / underline / strikethrough) with <see cref="MarkupToolState.TextMarkup"/>.</summary>
    TextMarkup,

    /// <summary>Magnify loupe cursor (toolbar palette item).</summary>
    Magnify,
}

/// <summary>Shapes offered by the Markup toolbar's Shapes menu.</summary>
public enum MarkupShape
{
    /// <summary>Straight line.</summary>
    Line,

    /// <summary>Straight arrow.</summary>
    Arrow,

    /// <summary>Curved arrow (green handle bends it).</summary>
    CurvedArrow,

    /// <summary>Rectangle.</summary>
    Rectangle,

    /// <summary>Rounded rectangle (green handle sets the radius).</summary>
    RoundedRectangle,

    /// <summary>Oval.</summary>
    Oval,

    /// <summary>Speech bubble (green handle moves the tail).</summary>
    SpeechBubble,

    /// <summary>Star.</summary>
    Star,

    /// <summary>Polygon (green handles move the vertices).</summary>
    Polygon,
}

/// <summary>The text-markup style applied by the Highlight pill.</summary>
public enum TextMarkupStyle
{
    /// <summary>Highlight.</summary>
    Highlight,

    /// <summary>Underline.</summary>
    Underline,

    /// <summary>Strikethrough.</summary>
    Strikethrough,
}

/// <summary>An immutable snapshot of the markup tool and style the user picked, handed to the overlay presenter.</summary>
/// <param name="Tool">The active tool.</param>
/// <param name="Shape">The shape used by <see cref="MarkupTool.Shape"/>.</param>
/// <param name="StrokeColor">The border / pen colour.</param>
/// <param name="FillColor">The fill colour, or <see langword="null"/> for no fill.</param>
/// <param name="StrokeWidth">The stroke width in DIPs at 100 %.</param>
/// <param name="FontFamily">The text font family.</param>
/// <param name="FontSize">The text size in points.</param>
/// <param name="TextColor">The text colour.</param>
/// <param name="HighlightColor">The text-markup colour.</param>
/// <param name="TextMarkup">The text-markup style.</param>
/// <param name="Author">The author to stamp on new annotations, or <see langword="null"/>.</param>
public sealed record MarkupToolState(
    MarkupTool Tool,
    MarkupShape Shape,
    ColorRgba StrokeColor,
    ColorRgba? FillColor,
    double StrokeWidth,
    string FontFamily,
    double FontSize,
    ColorRgba TextColor,
    ColorRgba HighlightColor,
    TextMarkupStyle TextMarkup,
    string? Author)
{
    /// <summary>Gets the default state (no tool, red 2 px stroke, Segoe UI 14 pt, yellow highlight).</summary>
    public static MarkupToolState Default { get; } = new(
        MarkupTool.None,
        MarkupShape.Rectangle,
        ColorRgba.MarkupRed,
        null,
        2.0,
        "Segoe UI",
        14,
        ColorRgba.Black,
        ColorRgba.HighlightYellow,
        TextMarkupStyle.Highlight,
        null);

    /// <summary>Gets a value indicating whether the tool is a selection tool.</summary>
    public bool IsSelectionTool => Tool is MarkupTool.TextSelection or MarkupTool.RectangularSelection or MarkupTool.EllipticalSelection
        or MarkupTool.LassoSelection or MarkupTool.SmartLasso or MarkupTool.InstantAlpha or MarkupTool.RedactionSelection;
}
