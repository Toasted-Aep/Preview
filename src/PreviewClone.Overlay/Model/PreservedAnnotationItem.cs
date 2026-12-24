using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>
/// An imported annotation the overlay has no editable model for (for example a <c>/Stamp</c> or signature). It is kept
/// verbatim so saving never drops it; it can be selected, moved and deleted. Its page index follows the item's
/// <see cref="OverlayItem.PageIndex"/> when exported.
/// </summary>
public sealed record PreservedAnnotationItem : OverlayItem
{
    private readonly AnnotationRecord _record = new(
        Guid.Empty, AnnotationKind.Stamp, 0, RectD.Empty, ColorRgba.Black, null, 0, null, null, null, null, null, null, false);

    /// <summary>Gets the original exchange record (geometry updated by moves).</summary>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public AnnotationRecord Record
    {
        get => _record;
        init => _record = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.PreservedAnnotation;

    /// <inheritdoc />
    public override RectD Bounds => Record.Bounds.Normalize();

    /// <inheritdoc />
    public override bool HasBoundsHandles => false;

    /// <inheritdoc />
    public override string DisplayName => Record.Kind.ToString();

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform) => this with
    {
        Record = Record with
        {
            Bounds = MapRect(Record.Bounds, transform),
            Vertices = Record.Vertices is null ? null : MapPoints(Record.Vertices, transform),
            InkPaths = Record.InkPaths?.Select(path => MapPoints(path, transform)).ToArray(),
            QuadRects = Record.QuadRects?.Select(q => MapRect(q, transform)).ToArray(),
        },
    };
}
