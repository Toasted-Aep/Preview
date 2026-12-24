using System.Text.Json.Serialization;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>The concrete type of an <see cref="OverlayItem"/>.</summary>
public enum OverlayItemKind
{
    /// <summary>A straight line (<see cref="LineItem"/>).</summary>
    Line,

    /// <summary>A straight or curved arrow (<see cref="ArrowItem"/>).</summary>
    Arrow,

    /// <summary>A rectangle (<see cref="RectangleItem"/>).</summary>
    Rectangle,

    /// <summary>A rounded rectangle (<see cref="RoundedRectangleItem"/>).</summary>
    RoundedRectangle,

    /// <summary>An ellipse (<see cref="OvalItem"/>).</summary>
    Oval,

    /// <summary>A speech bubble with a tail (<see cref="SpeechBubbleItem"/>).</summary>
    SpeechBubble,

    /// <summary>A star (<see cref="StarItem"/>).</summary>
    Star,

    /// <summary>A closed polygon (<see cref="PolygonItem"/>).</summary>
    Polygon,

    /// <summary>Pressure-sensitive freehand ink from the Draw tool (<see cref="FreehandItem"/>).</summary>
    Freehand,

    /// <summary>A Sketch-tool stroke with its recognised shape (<see cref="SketchItem"/>).</summary>
    Sketch,

    /// <summary>A text box (<see cref="TextBoxItem"/>).</summary>
    TextBox,

    /// <summary>A collapsible sticky note (<see cref="StickyNoteItem"/>).</summary>
    StickyNote,

    /// <summary>A circular magnifying loupe (<see cref="LoupeItem"/>).</summary>
    Loupe,

    /// <summary>A highlight mask that dims everything outside a spotlight (<see cref="HighlightMaskItem"/>).</summary>
    HighlightMask,

    /// <summary>A text highlight, underline or strike-out (<see cref="TextMarkupItem"/>).</summary>
    TextMarkup,

    /// <summary>A reversible, hatched staged redaction (<see cref="StagedRedactionItem"/>).</summary>
    StagedRedaction,

    /// <summary>An imported annotation the overlay cannot edit, kept verbatim (<see cref="PreservedAnnotationItem"/>).</summary>
    PreservedAnnotation,

    /// <summary>A placed visual signature from the Signature Vault (<see cref="SignatureItem"/>, M3).</summary>
    Signature,

    /// <summary>A value typed into a flat form field (<see cref="FormTextItem"/>, M3).</summary>
    FormText,
}

/// <summary>
/// The immutable base of every vector markup item. Items live in <b>document space</b>: PDF user space of their page
/// (points, bottom-left origin, y-up) or image pixels (top-left origin, y-down). Edits produce new instances with
/// <c>with</c> expressions; the <see cref="Id"/> is stable across edits and is the identity used by the scene graph,
/// selection, commands and annotation exchange.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(LineItem), "line")]
[JsonDerivedType(typeof(ArrowItem), "arrow")]
[JsonDerivedType(typeof(RectangleItem), "rectangle")]
[JsonDerivedType(typeof(RoundedRectangleItem), "roundedRectangle")]
[JsonDerivedType(typeof(OvalItem), "oval")]
[JsonDerivedType(typeof(SpeechBubbleItem), "speechBubble")]
[JsonDerivedType(typeof(StarItem), "star")]
[JsonDerivedType(typeof(PolygonItem), "polygon")]
[JsonDerivedType(typeof(FreehandItem), "freehand")]
[JsonDerivedType(typeof(SketchItem), "sketch")]
[JsonDerivedType(typeof(TextBoxItem), "textBox")]
[JsonDerivedType(typeof(StickyNoteItem), "stickyNote")]
[JsonDerivedType(typeof(LoupeItem), "loupe")]
[JsonDerivedType(typeof(HighlightMaskItem), "highlightMask")]
[JsonDerivedType(typeof(TextMarkupItem), "textMarkup")]
[JsonDerivedType(typeof(StagedRedactionItem), "stagedRedaction")]
[JsonDerivedType(typeof(PreservedAnnotationItem), "preservedAnnotation")]
[JsonDerivedType(typeof(SignatureItem), "signature")]
[JsonDerivedType(typeof(FormTextItem), "formText")]
public abstract record OverlayItem
{
    private readonly int _pageIndex;

    /// <summary>Gets the stable item identifier (a new GUID unless set).</summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Gets the zero-based page index (PDF) or frame index (image) the item belongs to.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int PageIndex
    {
        get => _pageIndex;
        init => _pageIndex = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "The page index must not be negative.");
    }

    /// <summary>
    /// Gets the owning <see cref="Core.Documents.PdfPageRef.Id"/> for PDF items (survives page reordering), or
    /// <see langword="null"/> for image items and items whose page is not known yet.
    /// </summary>
    public Guid? PageId { get; init; }

    /// <summary>Gets the shared visual style.</summary>
    public OverlayStyle Style { get; init; } = OverlayStyle.Default;

    /// <summary>Gets the optional comment (exchanged as the annotation <c>/Contents</c> for non-text kinds).</summary>
    public string? Comment { get; init; }

    /// <summary>Gets the author name (annotation <c>/T</c>), or <see langword="null"/>.</summary>
    public string? Author { get; init; }

    /// <summary>Gets the last modification time, or <see langword="null"/> when unknown.</summary>
    public DateTimeOffset? Modified { get; init; }

    /// <summary>Gets the concrete kind.</summary>
    [JsonIgnore]
    public abstract OverlayItemKind Kind { get; }

    /// <summary>
    /// Gets the geometric bounds in document units (the outline's centre line; stroke width and arrow heads are not
    /// included).
    /// </summary>
    [JsonIgnore]
    public abstract RectD Bounds { get; }

    /// <summary>Gets a value indicating whether the item can be moved by dragging (text markup is anchored to text).</summary>
    [JsonIgnore]
    public virtual bool IsMovable => true;

    /// <summary>Gets a value indicating whether the item shows the eight blue bounds resize handles.</summary>
    [JsonIgnore]
    public virtual bool HasBoundsHandles => true;

    /// <summary>Gets a value indicating whether bounds resizing always keeps the aspect ratio (as if Shift were held).</summary>
    [JsonIgnore]
    public virtual bool KeepsAspectRatio => false;

    /// <summary>Gets the user-facing name of the item kind ("Rectangle", "Arrow", ...), used in undo descriptions.</summary>
    [JsonIgnore]
    public virtual string DisplayName => Kind.ToString();

    /// <summary>
    /// Returns a copy whose geometry is mapped through <paramref name="transform"/> (move, resize, flip). Stroke widths,
    /// font sizes and other non-geometric values are kept.
    /// </summary>
    /// <param name="transform">An affine transform in document space.</param>
    /// <returns>The transformed item (same <see cref="Id"/>).</returns>
    public abstract OverlayItem Transform(Matrix2D transform);

    /// <summary>Returns a copy moved by (<paramref name="dx"/>, <paramref name="dy"/>) document units.</summary>
    /// <param name="dx">The horizontal offset.</param>
    /// <param name="dy">The vertical offset.</param>
    /// <returns>The moved item.</returns>
    public OverlayItem Translate(double dx, double dy) => Transform(Matrix2D.CreateTranslation(dx, dy));

    /// <summary>
    /// Returns a deep copy with a new <see cref="Id"/> (and new identifiers for nested items), used by paste and
    /// duplicate.
    /// </summary>
    /// <returns>The copy.</returns>
    public virtual OverlayItem WithNewIdentity() => this with { Id = Guid.NewGuid() };

    /// <summary>Maps a rectangle through an affine transform (axis-aligned bounds of the result).</summary>
    /// <param name="rect">The rectangle.</param>
    /// <param name="transform">The transform.</param>
    /// <returns>The transformed bounds.</returns>
    protected static RectD MapRect(RectD rect, Matrix2D transform) => transform.TransformBounds(rect.Normalize());

    /// <summary>Maps every point of a list.</summary>
    /// <param name="points">The points.</param>
    /// <param name="transform">The transform.</param>
    /// <returns>The transformed points.</returns>
    protected static IReadOnlyList<PointD> MapPoints(IReadOnlyList<PointD> points, Matrix2D transform)
    {
        var result = new PointD[points.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = transform.Transform(points[i]);
        }

        return result;
    }

    /// <summary>Maps every ink point of a list (pressure is kept).</summary>
    /// <param name="points">The points.</param>
    /// <param name="transform">The transform.</param>
    /// <returns>The transformed points.</returns>
    protected static IReadOnlyList<InkPoint> MapInk(IReadOnlyList<InkPoint> points, Matrix2D transform)
    {
        var result = new InkPoint[points.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = points[i].Transform(transform);
        }

        return result;
    }
}
