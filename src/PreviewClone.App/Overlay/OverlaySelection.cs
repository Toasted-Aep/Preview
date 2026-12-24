using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Overlay;

/// <summary>A canvas selection in document coordinates.</summary>
/// <param name="PageIndex">The PDF page index (0 for images).</param>
/// <param name="Bounds">
/// The bounds: PDF user-space points (bottom-left origin) for PDFs, EXIF-normalised pixels (top-left origin) for
/// images.
/// </param>
/// <param name="Kind">The selection tool that produced it.</param>
/// <param name="Mask">The exact mask for non-rectangular image selections, or <see langword="null"/>.</param>
public sealed record OverlaySelection(int PageIndex, RectD Bounds, SelectionKind Kind, SelectionMask? Mask = null)
{
    /// <summary>Gets a value indicating whether the selection has a non-empty area.</summary>
    public bool HasArea => Bounds.Width > 0 && Bounds.Height > 0;
}
