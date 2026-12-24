using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Handles;

/// <summary>A handle of one markup item, positioned in document space.</summary>
/// <param name="ItemId">The item the handle belongs to.</param>
/// <param name="Kind">Blue bounds or green parametric.</param>
/// <param name="Role">What the handle edits.</param>
/// <param name="Index">The vertex index (<see cref="HandleRole.Vertex"/>) or edge index (<see cref="HandleRole.InsertVertex"/>); otherwise 0.</param>
/// <param name="Position">The handle centre in document units.</param>
public readonly record struct OverlayHandle(Guid ItemId, HandleKind Kind, HandleRole Role, int Index, PointD Position)
{
    /// <summary>The colour of bounds handles (system blue).</summary>
    public static readonly ColorRgba BoundsColor = new(0x0A, 0x84, 0xFF, 255);

    /// <summary>The colour of parametric handles (system green).</summary>
    public static readonly ColorRgba ParametricColor = new(0x30, 0xD1, 0x58, 255);

    /// <summary>Gets the handle colour: blue for <see cref="HandleKind.Bounds"/>, green for <see cref="HandleKind.Parametric"/>.</summary>
    public ColorRgba Color => Kind == HandleKind.Bounds ? BoundsColor : ParametricColor;

    /// <summary>Gets a value indicating whether a glyph is drawn (the move "handle" is the item body).</summary>
    public bool HasGlyph => Role != HandleRole.Move;

    /// <summary>Gets a value indicating whether this is one of the eight bounds resize handles.</summary>
    public bool IsResizeHandle => Role is >= HandleRole.TopLeft and <= HandleRole.Left;

    /// <summary>Gets a value indicating whether this is a bounds corner handle.</summary>
    public bool IsCorner => Role is HandleRole.TopLeft or HandleRole.TopRight or HandleRole.BottomRight or HandleRole.BottomLeft;
}
