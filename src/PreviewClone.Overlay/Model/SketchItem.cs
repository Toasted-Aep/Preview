using System.Text.Json.Serialization;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Sketch;

namespace PreviewClone.Overlay.Model;

/// <summary>
/// The result of the Sketch tool: the recognised, regularised <see cref="Shape"/> plus the retained
/// <see cref="RawStroke"/>, so the user can toggle back to the raw stroke (<see cref="ShowRaw"/>) at any time. The
/// sketch's own <see cref="OverlayItem.Style"/> is used for whichever representation is displayed.
/// </summary>
public sealed record SketchItem : OverlayItem
{
    private readonly IReadOnlyList<InkPoint> _rawStroke = [];
    private readonly OverlayItem? _shape;
    private readonly double _confidence;

    /// <summary>Gets the raw stroke as drawn (immutable copy).</summary>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public IReadOnlyList<InkPoint> RawStroke
    {
        get => _rawStroke;
        init => _rawStroke = (value ?? throw new ArgumentNullException(nameof(value))).ToArray();
    }

    /// <summary>Gets what the recogniser classified the stroke as.</summary>
    public SketchShapeKind RecognizedAs { get; init; } = SketchShapeKind.Freehand;

    /// <summary>Gets the recogniser confidence in [0, 1].</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite.</exception>
    public double Confidence
    {
        get => _confidence;
        init => _confidence = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : throw new ArgumentOutOfRangeException(nameof(value), value, "The confidence must be finite.");
    }

    /// <summary>
    /// Gets the recognised shape (a line, arrow, rectangle, oval, polygon, star or smoothed freehand item), or
    /// <see langword="null"/> when the stroke was not recognised.
    /// </summary>
    /// <exception cref="ArgumentException">The shape is itself a <see cref="SketchItem"/>.</exception>
    public OverlayItem? Shape
    {
        get => _shape;
        init => _shape = value is SketchItem ? throw new ArgumentException("A sketch cannot contain another sketch.", nameof(value)) : value;
    }

    /// <summary>Gets a value indicating whether the raw stroke is displayed instead of the recognised shape.</summary>
    public bool ShowRaw { get; init; }

    /// <summary>Gets a value indicating whether the raw stroke is what is displayed (toggled, or nothing recognised).</summary>
    [JsonIgnore]
    public bool IsShowingRaw => ShowRaw || Shape is null;

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.Sketch;

    /// <inheritdoc />
    public override RectD Bounds => GetDisplayedItem().Bounds;

    /// <inheritdoc />
    public override bool HasBoundsHandles => GetDisplayedItem().HasBoundsHandles;

    /// <inheritdoc />
    public override bool KeepsAspectRatio => GetDisplayedItem().KeepsAspectRatio;

    /// <inheritdoc />
    public override string DisplayName => "Sketch";

    /// <summary>
    /// Returns the representation currently displayed, carrying this sketch's identity, page, style and metadata: the
    /// recognised shape, or a <see cref="FreehandItem"/> of the raw stroke.
    /// </summary>
    /// <returns>The displayed item.</returns>
    public OverlayItem GetDisplayedItem()
    {
        OverlayItem inner = IsShowingRaw ? new FreehandItem { Strokes = [RawStroke] } : Shape!;
        return inner with
        {
            Id = Id,
            PageIndex = PageIndex,
            PageId = PageId,
            Style = Style,
            Comment = Comment,
            Author = Author,
            Modified = Modified,
        };
    }

    /// <summary>
    /// Returns a copy whose displayed representation is replaced by <paramref name="displayed"/> (after a handle edit on
    /// the displayed item). Editing the recognised shape keeps the raw stroke; editing the raw stroke replaces it.
    /// </summary>
    /// <param name="displayed">The edited displayed item (as returned by <see cref="GetDisplayedItem"/>, then edited).</param>
    /// <returns>The updated sketch.</returns>
    public SketchItem WithDisplayedItem(OverlayItem displayed)
    {
        ArgumentNullException.ThrowIfNull(displayed);
        if (IsShowingRaw)
        {
            return displayed is FreehandItem { Strokes.Count: > 0 } ink
                ? this with { RawStroke = ink.Strokes[0], Style = ink.Style }
                : this;
        }

        return this with { Shape = displayed, Style = displayed.Style };
    }

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform) => this with
    {
        RawStroke = MapInk(RawStroke, transform),
        Shape = Shape?.Transform(transform),
    };

    /// <inheritdoc />
    public override OverlayItem WithNewIdentity() => this with { Id = Guid.NewGuid(), Shape = Shape?.WithNewIdentity() };
}
