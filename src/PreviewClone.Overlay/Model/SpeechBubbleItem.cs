using System.Text.Json.Serialization;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>
/// A rounded speech bubble whose tail points at <see cref="TailTip"/>. The tail leaves the body edge facing the tip; a
/// tip inside the body hides the tail. The tip is edited with a green handle.
/// </summary>
public sealed record SpeechBubbleItem : OverlayItem
{
    private readonly RectD _rect;
    private readonly double _cornerRadius = 12;
    private readonly double _tailBaseRatio = 0.25;

    /// <summary>Gets the bubble body (always normalised).</summary>
    public RectD Rect
    {
        get => _rect;
        init => _rect = value.Normalize();
    }

    /// <summary>Gets the tip of the tail.</summary>
    public PointD TailTip { get; init; }

    /// <summary>Gets the corner radius of the body in document units (not negative).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite.</exception>
    public double CornerRadius
    {
        get => _cornerRadius;
        init => _cornerRadius = double.IsFinite(value) ? Math.Max(0, value) : throw new ArgumentOutOfRangeException(nameof(value), value, "The corner radius must be finite.");
    }

    /// <summary>Gets the width of the tail where it meets the body, as a fraction of that edge (0.05 to 0.6).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite.</exception>
    public double TailBaseRatio
    {
        get => _tailBaseRatio;
        init => _tailBaseRatio = double.IsFinite(value) ? Math.Clamp(value, 0.05, 0.6) : throw new ArgumentOutOfRangeException(nameof(value), value, "The tail ratio must be finite.");
    }

    /// <summary>Gets the corner radius actually drawn (limited to half the shorter side).</summary>
    [JsonIgnore]
    public double EffectiveCornerRadius => Math.Min(CornerRadius, Math.Min(Rect.Width, Rect.Height) / 2);

    /// <summary>Gets a value indicating whether the tail is drawn (the tip lies outside the body).</summary>
    [JsonIgnore]
    public bool HasTail => !Rect.Contains(TailTip);

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.SpeechBubble;

    /// <inheritdoc />
    public override RectD Bounds => HasTail ? Rect.Union(TailTip) : Rect;

    /// <inheritdoc />
    public override string DisplayName => "Speech Bubble";

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform)
        => this with { Rect = MapRect(Rect, transform), TailTip = transform.Transform(TailTip) };
}
