using System.Text.Json.Serialization;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>
/// A value typed into a flat (non-AcroForm) form field (M3 Forms): borderless single-line text fitted to the field. Comb
/// fields place one character per cell, centred. Without an explicit <see cref="FontSize"/> the size auto-fits the field
/// height (and, for long text, its width). On PDF save the item becomes a borderless <c>/FreeText</c> with the
/// <see cref="AnnotationPrivateMarkers.FormText"/> marker; in images it is burned into the pixels.
/// </summary>
public sealed record FormTextItem : OverlayItem
{
    /// <summary>The default font family (metric-compatible with the Helvetica the PDF appearance uses).</summary>
    public const string DefaultFontFamily = "Arial";

    /// <summary>The inner padding between the field edge and the text, in document units (matches the PDF appearance).</summary>
    public const double Padding = 2;

    /// <summary>The smallest automatic font size, in document units.</summary>
    public const double MinAutoFontSize = 4;

    /// <summary>The line height as a multiple of the font size used for fitting.</summary>
    public const double LineHeightFactor = 1.15;

    /// <summary>The average advance width of a character as a multiple of the font size (Helvetica/Arial text).</summary>
    public const double AverageCharWidthFactor = 0.55;

    /// <summary>The widest advance width as a multiple of the font size (capital W), used to fit comb cells.</summary>
    public const double MaxCharWidthFactor = 0.95;

    /// <summary>
    /// The mark typed into a detected checkbox. A plain "X" is used because it renders identically with the standard PDF
    /// Helvetica in every viewer (a check-mark glyph is missing from the standard fonts).
    /// </summary>
    public const string CheckboxMark = "X";

    private readonly RectD _rect;
    private readonly string _text = string.Empty;
    private readonly double? _fontSize;
    private readonly int _combCells;
    private readonly string _fontFamily = DefaultFontFamily;

    /// <summary>Gets the field rectangle in document units.</summary>
    public RectD Rect
    {
        get => _rect;
        init => _rect = double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Width) && double.IsFinite(value.Height)
            ? value.Normalize()
            : throw new ArgumentException("The field rectangle must be finite.", nameof(value));
    }

    /// <summary>Gets the typed value (line breaks are removed for comb fields).</summary>
    public string Text
    {
        get => _text;
        init => _text = value ?? string.Empty;
    }

    /// <summary>Gets the explicit font size in document units, or <see langword="null"/> to auto-fit the field.</summary>
    public double? FontSize
    {
        get => _fontSize;
        init => _fontSize = value is null || (double.IsFinite(value.Value) && value.Value > 0)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "The font size must be positive and finite.");
    }

    /// <summary>Gets the font family used on screen and for burn-in.</summary>
    public string FontFamily
    {
        get => _fontFamily;
        init => _fontFamily = string.IsNullOrWhiteSpace(value) ? DefaultFontFamily : value.Trim();
    }

    /// <summary>Gets the text colour.</summary>
    public ColorRgba TextColor { get; init; } = ColorRgba.Black;

    /// <summary>Gets the number of comb cells (one character per cell), 0 for a normal field.</summary>
    public int CombCells
    {
        get => _combCells;
        init => _combCells = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "The comb cell count must not be negative.");
    }

    /// <summary>Gets the <see cref="VirtualFormField.Id"/> of the field the value was typed into, or <see langword="null"/>.</summary>
    public Guid? FieldId { get; init; }

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.FormText;

    /// <inheritdoc />
    public override RectD Bounds => Rect;

    /// <inheritdoc />
    public override string DisplayName => "Form Text";

    /// <summary>Gets the text as it is laid out (line breaks removed for comb fields).</summary>
    [JsonIgnore]
    public string DisplayText => CombCells > 0 ? Text.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal) : Text;

    /// <summary>Gets the font size used for drawing: <see cref="FontSize"/> or the auto-fitted size.</summary>
    [JsonIgnore]
    public double EffectiveFontSize => FontSize ?? GetAutoFontSize(Rect, DisplayText, CombCells);

    /// <summary>Gets a value indicating whether the font size auto-fits the field.</summary>
    [JsonIgnore]
    public bool IsAutoSized => FontSize is null;

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform)
    {
        if (transform.IsIdentity)
        {
            return this;
        }

        // An explicit size scales with the geometry (like the page content around it); an automatic size refits.
        var rect = MapRect(Rect, transform);
        double? size = FontSize is { } explicitSize && Rect.Height > 0 ? explicitSize * (rect.Height / Rect.Height) : FontSize;
        return this with { Rect = rect, FontSize = size is { } s && double.IsFinite(s) && s > 0 ? s : FontSize };
    }

    /// <summary>
    /// Returns the automatic font size of a field: the size whose line height fills the field height (minus padding), reduced
    /// so that the text fits the width (each comb cell must hold its widest character; normal text uses an average advance).
    /// </summary>
    /// <param name="rect">The field rectangle.</param>
    /// <param name="text">The text.</param>
    /// <param name="combCells">The comb cell count, 0 for none.</param>
    /// <returns>The size in document units (at least <see cref="MinAutoFontSize"/>).</returns>
    public static double GetAutoFontSize(RectD rect, string? text, int combCells)
    {
        rect = rect.Normalize();
        text ??= string.Empty;
        var lines = combCells > 0 ? 1 : Math.Max(1, text.Split('\n').Length);
        var size = Math.Max(0, rect.Height - (2 * Padding)) / lines / LineHeightFactor;
        if (combCells > 0)
        {
            size = Math.Min(size, rect.Width / combCells / MaxCharWidthFactor);
        }
        else
        {
            var longest = text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n').Max(l => l.Length);
            if (longest > 0)
            {
                size = Math.Min(size, Math.Max(0, rect.Width - (2 * Padding)) / (longest * AverageCharWidthFactor));
            }
        }

        return Math.Max(MinAutoFontSize, size);
    }

    /// <summary>Returns the rectangle of comb cell <paramref name="index"/> (equal-width slices of the field, left to right).</summary>
    /// <param name="index">The zero-based cell index.</param>
    /// <returns>The cell rectangle.</returns>
    /// <exception cref="InvalidOperationException">The item is not a comb field.</exception>
    public RectD GetCombCell(int index)
    {
        if (CombCells <= 0)
        {
            throw new InvalidOperationException("The field is not a comb field.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, CombCells);
        var cell = Rect.Width / CombCells;
        return new RectD(Rect.X + (index * cell), Rect.Y, cell, Rect.Height);
    }

    /// <summary>Creates an item for a virtual (detected or manual) form field.</summary>
    /// <param name="field">The field (document space).</param>
    /// <param name="text">The value; for a checkbox, <see langword="null"/> types <see cref="CheckboxMark"/>.</param>
    /// <param name="textColor">The text colour, or <see langword="null"/> for black.</param>
    /// <returns>The item on the field's page.</returns>
    public static FormTextItem FromField(VirtualFormField field, string? text, ColorRgba? textColor = null)
    {
        ArgumentNullException.ThrowIfNull(field);
        var isCheckbox = field.Kind == DetectedFormFieldKind.Checkbox;
        return new FormTextItem
        {
            PageIndex = field.PageIndex,
            Rect = field.Bounds,
            Text = text ?? (isCheckbox ? CheckboxMark : string.Empty),
            CombCells = field.Kind == DetectedFormFieldKind.Comb ? field.CombCells : 0,
            FieldId = field.Id,
            TextColor = textColor ?? ColorRgba.Black,
        };
    }
}
