using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>An axis-aligned ellipse inscribed in <see cref="Rect"/>.</summary>
public sealed record OvalItem : OverlayItem
{
    private readonly RectD _rect;

    /// <summary>Gets the bounding rectangle of the ellipse (always normalised).</summary>
    public RectD Rect
    {
        get => _rect;
        init => _rect = value.Normalize();
    }

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.Oval;

    /// <inheritdoc />
    public override RectD Bounds => Rect;

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform) => this with { Rect = MapRect(Rect, transform) };
}
