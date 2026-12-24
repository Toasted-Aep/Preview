using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>An axis-aligned rectangle (in document space).</summary>
public sealed record RectangleItem : OverlayItem
{
    private readonly RectD _rect;

    /// <summary>Gets the rectangle (always normalised).</summary>
    public RectD Rect
    {
        get => _rect;
        init => _rect = value.Normalize();
    }

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.Rectangle;

    /// <inheritdoc />
    public override RectD Bounds => Rect;

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform) => this with { Rect = MapRect(Rect, transform) };
}
