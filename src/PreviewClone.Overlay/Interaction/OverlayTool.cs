using PreviewClone.Core.Documents;

namespace PreviewClone.Overlay.Interaction;

/// <summary>The markup toolset (SPEC §4 Markup, §5 image markup).</summary>
public enum OverlayTool
{
    /// <summary>Select, move and edit existing markup (the default).</summary>
    Select,

    /// <summary>PDF text selection. Hosted by the App (the controller ignores pointer input).</summary>
    TextSelection,

    /// <summary>Rectangular selection (crop/copy region). Hosted by the App (the controller ignores pointer input).</summary>
    RectangularSelection,

    /// <summary>Staged (reversible, hatched) redaction boxes. PDF only; the permanent scrubber is Milestone 2.</summary>
    Redaction,

    /// <summary>Single-stroke sketch with geometric shape snapping.</summary>
    Sketch,

    /// <summary>Pressure-sensitive freehand ink.</summary>
    Draw,

    /// <summary>Straight line.</summary>
    Line,

    /// <summary>Straight arrow.</summary>
    Arrow,

    /// <summary>Curved arrow (created with a bend; the green handle adjusts it).</summary>
    CurvedArrow,

    /// <summary>Rectangle.</summary>
    Rectangle,

    /// <summary>Rounded rectangle.</summary>
    RoundedRectangle,

    /// <summary>Oval.</summary>
    Oval,

    /// <summary>Speech bubble.</summary>
    SpeechBubble,

    /// <summary>Star.</summary>
    Star,

    /// <summary>Polygon (hexagon by default; vertices are editable).</summary>
    Polygon,

    /// <summary>Highlight mask (dimmed surround spotlight).</summary>
    HighlightMask,

    /// <summary>Circular magnifying loupe (stackable).</summary>
    Loupe,

    /// <summary>Text box.</summary>
    TextBox,

    /// <summary>Sticky note. PDF only.</summary>
    Note,

    /// <summary>Text highlight. PDF only.</summary>
    Highlight,

    /// <summary>Text underline. PDF only.</summary>
    Underline,

    /// <summary>Text strike-through. PDF only.</summary>
    StrikeOut,
}

/// <summary>Classification helpers for <see cref="OverlayTool"/>.</summary>
public static class OverlayToolExtensions
{
    /// <summary>Returns a value indicating whether the App hosts the tool itself (the controller ignores it).</summary>
    /// <param name="tool">The tool.</param>
    /// <returns><see langword="true"/> for text and rectangular selection.</returns>
    public static bool IsHostedByApp(this OverlayTool tool) => tool is OverlayTool.TextSelection or OverlayTool.RectangularSelection;

    /// <summary>Returns a value indicating whether the tool creates a shape by dragging a rectangle or a line.</summary>
    /// <param name="tool">The tool.</param>
    /// <returns><see langword="true"/> for the shape, mask, loupe, text box, note and redaction tools.</returns>
    public static bool IsCreationTool(this OverlayTool tool) => tool is >= OverlayTool.Line and <= OverlayTool.Note or OverlayTool.Redaction;

    /// <summary>Returns a value indicating whether the tool records an ink stroke.</summary>
    /// <param name="tool">The tool.</param>
    /// <returns><see langword="true"/> for Draw and Sketch.</returns>
    public static bool IsInkTool(this OverlayTool tool) => tool is OverlayTool.Draw or OverlayTool.Sketch;

    /// <summary>Returns a value indicating whether the tool marks up PDF text.</summary>
    /// <param name="tool">The tool.</param>
    /// <returns><see langword="true"/> for highlight, underline and strike-through.</returns>
    public static bool IsTextMarkupTool(this OverlayTool tool) => tool is OverlayTool.Highlight or OverlayTool.Underline or OverlayTool.StrikeOut;

    /// <summary>Returns a value indicating whether the tool is available for a document kind.</summary>
    /// <param name="tool">The tool.</param>
    /// <param name="kind">The document kind.</param>
    /// <returns><see langword="false"/> for PDF-only tools on images and for every tool on 3D scenes.</returns>
    public static bool IsAvailableFor(this OverlayTool tool, DocumentKind kind) => kind switch
    {
        DocumentKind.Pdf => true,
        DocumentKind.Image => !tool.IsTextMarkupTool() && tool is not OverlayTool.Redaction and not OverlayTool.Note and not OverlayTool.TextSelection,
        _ => false,
    };
}
