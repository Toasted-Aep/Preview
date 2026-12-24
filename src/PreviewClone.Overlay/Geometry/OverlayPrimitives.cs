using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Handles;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Geometry;

/// <summary>The coordinate space of a set of <see cref="OverlayPrimitive"/>s.</summary>
public enum OverlayDrawingSpace
{
    /// <summary>
    /// Document space (PDF page points or image pixels). Draw with <c>IDocumentCoordinateMapper.DocumentToScreen</c> as
    /// the transform; stroke widths are document units and scale with zoom.
    /// </summary>
    Document,

    /// <summary>Screen pixels relative to the canvas (selection chrome, handles, marquee); sizes are fixed pixels.</summary>
    Screen,
}

/// <summary>How a stroke ends.</summary>
public enum StrokeLineCap
{
    /// <summary>Flat, ending exactly at the endpoint.</summary>
    Flat,

    /// <summary>Rounded.</summary>
    Round,

    /// <summary>Square, extending half the width past the endpoint.</summary>
    Square,
}

/// <summary>How stroke segments join.</summary>
public enum StrokeLineJoin
{
    /// <summary>Mitred.</summary>
    Miter,

    /// <summary>Rounded.</summary>
    Round,

    /// <summary>Bevelled.</summary>
    Bevel,
}

/// <summary>The compositing hint for a primitive.</summary>
public enum OverlayBlendHint
{
    /// <summary>Normal source-over blending.</summary>
    Normal,

    /// <summary>Multiply blending (text highlights, so the text stays legible).</summary>
    Multiply,

    /// <summary>
    /// Screen blending, <c>result = 1 − (1 − destination)·(1 − source·alpha)</c> per sRGB-encoded channel: text highlights on
    /// a page in PDF Dark Appearance (see <see cref="DarkAwareHighlight"/>). It lightens the dark paper into a muted tinted
    /// band and leaves the light text light. A presenter without a screen blend may draw the fill source-over at the
    /// primitive's <see cref="OverlayPrimitive.Opacity"/>; the fill is chosen so that fallback stays legible too.
    /// </summary>
    Screen,
}

/// <summary>The outline of a path primitive.</summary>
/// <param name="Color">The stroke colour.</param>
/// <param name="Width">The stroke width in the drawing's space units.</param>
/// <param name="DashArray">On/off dash lengths in multiples of <paramref name="Width"/> (empty for solid).</param>
/// <param name="LineCap">The line cap.</param>
/// <param name="LineJoin">The line join.</param>
public sealed record OverlayStroke(
    ColorRgba Color,
    double Width,
    IReadOnlyList<double> DashArray,
    StrokeLineCap LineCap = StrokeLineCap.Round,
    StrokeLineJoin LineJoin = StrokeLineJoin.Round);

/// <summary>A renderer-neutral drawing instruction produced by <see cref="OverlayGeometryBuilder"/>.</summary>
public abstract record OverlayPrimitive
{
    /// <summary>Gets the item this primitive belongs to, or <see langword="null"/> for chrome that belongs to no item.</summary>
    public Guid? ItemId { get; init; }

    /// <summary>Gets the opacity multiplier in [0, 1].</summary>
    public double Opacity { get; init; } = 1;

    /// <summary>Gets a value indicating whether the primitive casts a soft drop shadow.</summary>
    public bool HasShadow { get; init; }
}

/// <summary>A filled and/or stroked path.</summary>
/// <param name="Path">The geometry.</param>
public sealed record PathPrimitive(OverlayPath Path) : OverlayPrimitive
{
    /// <summary>Gets the fill colour, or <see langword="null"/> for no fill.</summary>
    public ColorRgba? Fill { get; init; }

    /// <summary>Gets the stroke, or <see langword="null"/> for no outline.</summary>
    public OverlayStroke? Stroke { get; init; }

    /// <summary>Gets the blend hint.</summary>
    public OverlayBlendHint Blend { get; init; } = OverlayBlendHint.Normal;
}

/// <summary>A run of uniformly styled text.</summary>
/// <param name="Text">The text.</param>
/// <param name="FontFamily">The font family.</param>
/// <param name="FontSize">The font size in the text block's local units.</param>
/// <param name="Color">The text colour.</param>
/// <param name="IsBold">Whether the run is bold.</param>
/// <param name="IsItalic">Whether the run is italic.</param>
public sealed record TextRun(string Text, string FontFamily, double FontSize, ColorRgba Color, bool IsBold = false, bool IsItalic = false);

/// <summary>
/// A block of wrapped text. The presenter lays out <see cref="Runs"/> inside the local rectangle
/// <c>(Padding, Padding) - (LayoutSize - Padding)</c> of a y-down local frame and draws it with
/// <see cref="LocalToSpace"/> (times the drawing's own space-to-screen transform), so text always reads upright relative to
/// the item regardless of whether document space is y-up.
/// </summary>
/// <param name="Runs">The text runs in order.</param>
/// <param name="LayoutSize">The size of the local layout box (local units).</param>
/// <param name="LocalToSpace">Maps the y-down local frame to the drawing's space.</param>
public sealed record TextPrimitive(IReadOnlyList<TextRun> Runs, SizeD LayoutSize, Matrix2D LocalToSpace) : OverlayPrimitive
{
    /// <summary>Gets the horizontal alignment.</summary>
    public TextAlignmentKind Alignment { get; init; } = TextAlignmentKind.Left;

    /// <summary>Gets the inner padding in local units.</summary>
    public double Padding { get; init; }

    /// <summary>Gets a value indicating whether text wraps at the layout width.</summary>
    public bool WordWrap { get; init; } = true;

    /// <summary>Gets a value indicating whether text that does not fit is clipped to the layout box.</summary>
    public bool ClipToBounds { get; init; } = true;

    /// <summary>Gets the concatenated text of all runs.</summary>
    public string PlainText => string.Concat(Runs.Select(r => r.Text));
}

/// <summary>
/// Magnified content for a loupe: the presenter draws the content beneath (everything already drawn below this
/// primitive, including lower loupes) scaled by <see cref="Magnification"/> about <see cref="Center"/>, clipped to the
/// circle of <see cref="Radius"/>.
/// </summary>
/// <param name="Center">The loupe centre (drawing space).</param>
/// <param name="Radius">The loupe radius (drawing space).</param>
/// <param name="Magnification">The magnification factor.</param>
public sealed record MagnifierPrimitive(PointD Center, double Radius, double Magnification) : OverlayPrimitive
{
    /// <summary>Gets the radius of the source area that fills the loupe.</summary>
    public double SourceRadius => Radius / Magnification;
}

/// <summary>The glyph shape of a handle.</summary>
public enum HandleGlyphShape
{
    /// <summary>A filled circle (resize and parametric handles).</summary>
    Circle,

    /// <summary>A smaller hollow circle (add-vertex handles on polygon edges).</summary>
    HollowCircle,

    /// <summary>A diamond (curve and dial handles).</summary>
    Diamond,
}

/// <summary>A handle drawn in screen space.</summary>
/// <param name="Position">The centre in screen pixels.</param>
/// <param name="Kind">Blue bounds or green parametric.</param>
/// <param name="Role">What the handle does.</param>
/// <param name="Index">The vertex or edge index for polygon handles (otherwise 0).</param>
/// <param name="Fill">The fill colour.</param>
/// <param name="Outline">The outline colour.</param>
/// <param name="Size">The diameter in screen pixels.</param>
/// <param name="Shape">The glyph shape.</param>
public sealed record HandleGlyph(
    PointD Position,
    HandleKind Kind,
    HandleRole Role,
    int Index,
    ColorRgba Fill,
    ColorRgba Outline,
    double Size,
    HandleGlyphShape Shape) : OverlayPrimitive;

/// <summary>A set of primitives in one coordinate space.</summary>
/// <param name="Space">The coordinate space.</param>
/// <param name="Primitives">The primitives in drawing order.</param>
public sealed record OverlayDrawing(OverlayDrawingSpace Space, IReadOnlyList<OverlayPrimitive> Primitives)
{
    /// <summary>Gets an empty document-space drawing.</summary>
    public static OverlayDrawing EmptyDocument { get; } = new(OverlayDrawingSpace.Document, []);

    /// <summary>Gets an empty screen-space drawing.</summary>
    public static OverlayDrawing EmptyScreen { get; } = new(OverlayDrawingSpace.Screen, []);
}
