using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>The kind of text markup.</summary>
public enum TextMarkupKind
{
    /// <summary>A translucent highlight behind the text.</summary>
    Highlight,

    /// <summary>A line under the text.</summary>
    Underline,

    /// <summary>A line through the middle of the text.</summary>
    StrikeOut,
}

/// <summary>
/// A highlight, underline or strike-out over text quads (one rectangle per line fragment, in document units). The colour
/// is the style stroke colour; <see cref="ColorRgba.HighlightPresets"/> are the five toolbar colours. Text markup is
/// anchored to its text, so it can be selected, recoloured and deleted but not moved or resized.
/// </summary>
public sealed record TextMarkupItem : OverlayItem
{
    private readonly IReadOnlyList<RectD> _quads = [];

    /// <summary>Initializes a yellow highlight.</summary>
    public TextMarkupItem()
    {
        Style = OverlayStyle.Default with { StrokeColor = ColorRgba.HighlightYellow, StrokeWidth = 1 };
    }

    /// <summary>Gets the markup kind.</summary>
    public TextMarkupKind MarkupKind { get; init; } = TextMarkupKind.Highlight;

    /// <summary>Gets the text rectangles (normalised immutable copies).</summary>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public IReadOnlyList<RectD> Quads
    {
        get => _quads;
        init => _quads = (value ?? throw new ArgumentNullException(nameof(value))).Select(q => q.Normalize()).ToArray();
    }

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.TextMarkup;

    /// <inheritdoc />
    public override RectD Bounds => Quads.Aggregate(RectD.Empty, (acc, q) => acc.Union(q));

    /// <inheritdoc />
    public override bool IsMovable => false;

    /// <inheritdoc />
    public override bool HasBoundsHandles => false;

    /// <inheritdoc />
    public override string DisplayName => MarkupKind == TextMarkupKind.StrikeOut ? "Strikethrough" : MarkupKind.ToString();

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform)
        => this with { Quads = Quads.Select(q => MapRect(q, transform)).ToArray() };
}
