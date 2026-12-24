using System.Text.Json.Serialization;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>An axis-aligned rectangle with circular corners. The corner radius is edited with a green handle.</summary>
public sealed record RoundedRectangleItem : OverlayItem
{
    private readonly RectD _rect;
    private readonly double _cornerRadius = 10;

    /// <summary>Gets the rectangle (always normalised).</summary>
    public RectD Rect
    {
        get => _rect;
        init => _rect = value.Normalize();
    }

    /// <summary>Gets the requested corner radius in document units (not negative).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite.</exception>
    public double CornerRadius
    {
        get => _cornerRadius;
        init => _cornerRadius = double.IsFinite(value) ? Math.Max(0, value) : throw new ArgumentOutOfRangeException(nameof(value), value, "The corner radius must be finite.");
    }

    /// <summary>Gets the radius actually drawn: <see cref="CornerRadius"/> limited to half the shorter side.</summary>
    [JsonIgnore]
    public double EffectiveCornerRadius => Math.Min(CornerRadius, Math.Min(Rect.Width, Rect.Height) / 2);

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.RoundedRectangle;

    /// <inheritdoc />
    public override RectD Bounds => Rect;

    /// <inheritdoc />
    public override string DisplayName => "Rounded Rectangle";

    /// <inheritdoc />
    /// <remarks>The requested corner radius is kept (as in Preview); <see cref="EffectiveCornerRadius"/> clamps it.</remarks>
    public override OverlayItem Transform(Matrix2D transform) => this with { Rect = MapRect(Rect, transform) };
}
