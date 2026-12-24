using System.Text.Json.Serialization;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>The horizontal alignment of text inside a text box or note.</summary>
public enum TextAlignmentKind
{
    /// <summary>Left aligned.</summary>
    Left,

    /// <summary>Centred.</summary>
    Center,

    /// <summary>Right aligned.</summary>
    Right,

    /// <summary>Justified.</summary>
    Justify,
}

/// <summary>
/// A text box. Text wraps inside <see cref="Rect"/> minus <see cref="Padding"/>; the border is the item's
/// <see cref="OverlayItem.Style"/> stroke (width 0 = no border) and the background is its fill.
/// </summary>
public sealed record TextBoxItem : OverlayItem
{
    /// <summary>The default font family.</summary>
    public const string DefaultFontFamily = "Segoe UI";

    /// <summary>The smallest font size in document units.</summary>
    public const double MinFontSize = 1;

    /// <summary>The largest font size in document units.</summary>
    public const double MaxFontSize = 1000;

    private readonly RectD _rect;
    private readonly string _text = string.Empty;
    private readonly string _fontFamily = DefaultFontFamily;
    private readonly double _fontSize = 14;
    private readonly double _padding = 4;
    private readonly int _textRotationDegrees;

    /// <summary>Gets the text box rectangle (always normalised).</summary>
    public RectD Rect
    {
        get => _rect;
        init => _rect = value.Normalize();
    }

    /// <summary>Gets the text (never <see langword="null"/>).</summary>
    public string Text
    {
        get => _text;
        init => _text = value ?? string.Empty;
    }

    /// <summary>Gets the font family name (blank values become <see cref="DefaultFontFamily"/>).</summary>
    public string FontFamily
    {
        get => _fontFamily;
        init => _fontFamily = string.IsNullOrWhiteSpace(value) ? DefaultFontFamily : value.Trim();
    }

    /// <summary>Gets the font size in document units, clamped to [<see cref="MinFontSize"/>, <see cref="MaxFontSize"/>].</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite.</exception>
    public double FontSize
    {
        get => _fontSize;
        init => _fontSize = double.IsFinite(value) ? Math.Clamp(value, MinFontSize, MaxFontSize) : throw new ArgumentOutOfRangeException(nameof(value), value, "The font size must be finite.");
    }

    /// <summary>Gets the text colour.</summary>
    public ColorRgba TextColor { get; init; } = ColorRgba.Black;

    /// <summary>Gets the horizontal text alignment.</summary>
    public TextAlignmentKind Alignment { get; init; } = TextAlignmentKind.Left;

    /// <summary>Gets the inner padding between the border and the text, in document units (not negative).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite.</exception>
    public double Padding
    {
        get => _padding;
        init => _padding = double.IsFinite(value) ? Math.Max(0, value) : throw new ArgumentOutOfRangeException(nameof(value), value, "The padding must be finite.");
    }

    /// <summary>
    /// Gets the clockwise rotation of the text relative to the document's visual "up" (0, 90, 180 or 270). The Text Box
    /// tool sets it so text created on a rotated PDF page reads upright on screen.
    /// </summary>
    public int TextRotationDegrees
    {
        get => _textRotationDegrees;
        init => _textRotationDegrees = NormalizeQuarterTurn(value);
    }

    /// <summary>Gets a value indicating whether the box has a visible border.</summary>
    [JsonIgnore]
    public bool HasBorder => Style.HasStroke;

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.TextBox;

    /// <inheritdoc />
    public override RectD Bounds => Rect;

    /// <inheritdoc />
    public override string DisplayName => "Text Box";

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform) => this with { Rect = MapRect(Rect, transform) };

    /// <summary>Rounds an angle to the nearest multiple of 90 degrees in [0, 360).</summary>
    /// <param name="degrees">The angle.</param>
    /// <returns>0, 90, 180 or 270.</returns>
    internal static int NormalizeQuarterTurn(int degrees)
    {
        var quarter = (int)Math.Round(degrees / 90.0, MidpointRounding.AwayFromZero);
        var normalized = ((quarter % 4) + 4) % 4;
        return normalized * 90;
    }
}
