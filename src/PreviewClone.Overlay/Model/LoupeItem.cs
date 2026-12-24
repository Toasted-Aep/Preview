using System.Text.Json.Serialization;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>
/// A circular magnifying loupe. Loupes stack: each one magnifies whatever is drawn beneath it, including lower loupes.
/// The blue handles resize the circle (always proportional); the green handle is a dial on the rim that sets
/// <see cref="Magnification"/>.
/// </summary>
public sealed record LoupeItem : OverlayItem
{
    /// <summary>The smallest magnification.</summary>
    public const double MinMagnification = 1;

    /// <summary>The largest magnification.</summary>
    public const double MaxMagnification = 8;

    private readonly double _radius = 50;
    private readonly double _magnification = 2;

    /// <summary>Initializes a loupe with a neutral grey rim and a shadow.</summary>
    public LoupeItem()
    {
        Style = OverlayStyle.Default with
        {
            StrokeColor = new Core.Abstractions.Annotations.ColorRgba(0x8E, 0x8E, 0x93, 255),
            StrokeWidth = 3,
            HasShadow = true,
        };
    }

    /// <summary>Gets the centre of the loupe.</summary>
    public PointD Center { get; init; }

    /// <summary>Gets the radius in document units (positive).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite.</exception>
    public double Radius
    {
        get => _radius;
        init => _radius = double.IsFinite(value) ? Math.Max(1e-3, Math.Abs(value)) : throw new ArgumentOutOfRangeException(nameof(value), value, "The radius must be finite.");
    }

    /// <summary>Gets the magnification, clamped to [<see cref="MinMagnification"/>, <see cref="MaxMagnification"/>].</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite.</exception>
    public double Magnification
    {
        get => _magnification;
        init => _magnification = double.IsFinite(value) ? Math.Clamp(value, MinMagnification, MaxMagnification) : throw new ArgumentOutOfRangeException(nameof(value), value, "The magnification must be finite.");
    }

    /// <summary>Gets the radius of the document area that is magnified (<c>Radius / Magnification</c>).</summary>
    [JsonIgnore]
    public double SourceRadius => Radius / Magnification;

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.Loupe;

    /// <inheritdoc />
    public override RectD Bounds => new(Center.X - Radius, Center.Y - Radius, 2 * Radius, 2 * Radius);

    /// <inheritdoc />
    public override bool KeepsAspectRatio => true;

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform)
    {
        var mapped = MapRect(Bounds, transform);
        return this with { Center = mapped.Center, Radius = Math.Min(mapped.Width, mapped.Height) / 2 };
    }
}
