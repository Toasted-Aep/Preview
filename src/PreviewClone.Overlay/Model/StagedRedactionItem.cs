using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>
/// A reversible staged redaction, drawn as a hatched black box while editing. The permanent content-stream scrubber that
/// removes the underlying glyphs, paths and pixels is Milestone 2; until then the item is exchanged as a PDF
/// <c>/Redact</c> annotation (or painted black when an image is rasterised on save).
/// </summary>
public sealed record StagedRedactionItem : OverlayItem
{
    private readonly RectD _rect;

    /// <summary>Gets the area to redact (always normalised).</summary>
    public RectD Rect
    {
        get => _rect;
        init => _rect = value.Normalize();
    }

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.StagedRedaction;

    /// <inheritdoc />
    public override RectD Bounds => Rect;

    /// <inheritdoc />
    public override string DisplayName => "Redaction";

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform) => this with { Rect = MapRect(Rect, transform) };
}
