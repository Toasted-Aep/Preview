using PreviewClone.Core.Abstractions.Annotations;

namespace PreviewClone.Overlay.Model;

/// <summary>The dash pattern of a markup stroke.</summary>
public enum DashStyle
{
    /// <summary>A continuous line.</summary>
    Solid,

    /// <summary>Long dashes (3 × stroke width on, 2 × off).</summary>
    Dash,

    /// <summary>Dots (1 × stroke width on, 1.5 × off, round caps).</summary>
    Dot,

    /// <summary>Alternating dash and dot.</summary>
    DashDot,
}

/// <summary>
/// The visual style shared by every markup item: stroke colour, width and dash, optional fill, opacity and a drop shadow
/// flag. Widths are in document units (PDF points or image pixels), so strokes scale with zoom.
/// </summary>
public sealed record OverlayStyle
{
    /// <summary>The largest accepted stroke width in document units.</summary>
    public const double MaxStrokeWidth = 1000;

    private readonly double _strokeWidth = 2;
    private readonly double _opacity = 1;

    /// <summary>Gets the default markup style (2-unit markup-red solid stroke, no fill, opaque, no shadow).</summary>
    public static OverlayStyle Default { get; } = new();

    /// <summary>Gets the stroke (outline, line or text-markup) colour.</summary>
    public ColorRgba StrokeColor { get; init; } = ColorRgba.MarkupRed;

    /// <summary>Gets the stroke width in document units, clamped to [0, <see cref="MaxStrokeWidth"/>].</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a finite number.</exception>
    public double StrokeWidth
    {
        get => _strokeWidth;
        init => _strokeWidth = double.IsFinite(value)
            ? Math.Clamp(value, 0, MaxStrokeWidth)
            : throw new ArgumentOutOfRangeException(nameof(value), value, "The stroke width must be finite.");
    }

    /// <summary>Gets the dash pattern.</summary>
    public DashStyle Dash { get; init; } = DashStyle.Solid;

    /// <summary>Gets the fill colour, or <see langword="null"/> for an unfilled shape.</summary>
    public ColorRgba? FillColor { get; init; }

    /// <summary>Gets the item opacity in [0, 1] (applied on top of the colours' own alpha).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a finite number.</exception>
    public double Opacity
    {
        get => _opacity;
        init => _opacity = double.IsFinite(value)
            ? Math.Clamp(value, 0, 1)
            : throw new ArgumentOutOfRangeException(nameof(value), value, "The opacity must be finite.");
    }

    /// <summary>Gets a value indicating whether the item casts a soft drop shadow.</summary>
    public bool HasShadow { get; init; }

    /// <summary>Gets a value indicating whether the outline is drawn (non-zero width and non-transparent colour).</summary>
    public bool HasStroke => StrokeWidth > 0 && StrokeColor.A > 0;

    /// <summary>Gets a value indicating whether the interior is filled with a visible colour.</summary>
    public bool HasFill => FillColor is { A: > 0 };

    /// <summary>Returns the dash pattern as on/off lengths in multiples of the stroke width (empty for solid).</summary>
    /// <returns>The dash array.</returns>
    public IReadOnlyList<double> GetDashArray() => Dash switch
    {
        DashStyle.Dash => [3, 2],
        DashStyle.Dot => [1, 1.5],
        DashStyle.DashDot => [3, 1.5, 1, 1.5],
        _ => [],
    };
}
