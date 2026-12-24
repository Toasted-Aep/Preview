using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>A straight line segment. Its endpoints are edited with green parametric handles.</summary>
public sealed record LineItem : OverlayItem
{
    /// <summary>Gets the first endpoint.</summary>
    public PointD Start { get; init; }

    /// <summary>Gets the second endpoint.</summary>
    public PointD End { get; init; }

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.Line;

    /// <inheritdoc />
    public override RectD Bounds => RectD.FromPoints(Start, End);

    /// <inheritdoc />
    public override bool HasBoundsHandles => false;

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform)
        => this with { Start = transform.Transform(Start), End = transform.Transform(End) };
}
