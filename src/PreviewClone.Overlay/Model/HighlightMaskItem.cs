using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>The shape of a highlight-mask spotlight.</summary>
public enum SpotlightShape
{
    /// <summary>A rectangular spotlight.</summary>
    Rectangle,

    /// <summary>An elliptical spotlight.</summary>
    Ellipse,
}

/// <summary>
/// A highlight mask: everything on the page outside the spotlight <see cref="Rect"/> is dimmed with
/// <see cref="DimColor"/> at <see cref="DimOpacity"/>.
/// </summary>
public sealed record HighlightMaskItem : OverlayItem
{
    private readonly RectD _rect;
    private readonly double _dimOpacity = 0.6;

    /// <summary>Gets the spotlight rectangle (always normalised).</summary>
    public RectD Rect
    {
        get => _rect;
        init => _rect = value.Normalize();
    }

    /// <summary>Gets the spotlight shape.</summary>
    public SpotlightShape Shape { get; init; } = SpotlightShape.Rectangle;

    /// <summary>Gets the opacity of the dimming in [0, 1].</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite.</exception>
    public double DimOpacity
    {
        get => _dimOpacity;
        init => _dimOpacity = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : throw new ArgumentOutOfRangeException(nameof(value), value, "The dim opacity must be finite.");
    }

    /// <summary>Gets the dimming colour (its alpha is multiplied by <see cref="DimOpacity"/>).</summary>
    public ColorRgba DimColor { get; init; } = ColorRgba.Black;

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.HighlightMask;

    /// <inheritdoc />
    public override RectD Bounds => Rect;

    /// <inheritdoc />
    public override string DisplayName => "Highlight Mask";

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform) => this with { Rect = MapRect(Rect, transform) };
}
