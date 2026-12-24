using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Coordinates;

/// <summary>
/// The geometry of one PDF page in PDF user space (bottom-left origin, y-up, 72 points per inch).
/// </summary>
/// <param name="MediaBox">The <c>/MediaBox</c> in points.</param>
/// <param name="CropBox">The <c>/CropBox</c> in points, or <see langword="null"/> when absent.</param>
/// <param name="Rotation">The <c>/Rotate</c> value (clockwise on display).</param>
public sealed record PdfPageGeometry(RectD MediaBox, RectD? CropBox, PageRotation Rotation)
{
    /// <summary>US Letter (612 × 792 pt).</summary>
    public static PdfPageGeometry Letter { get; } = FromSize(new SizeD(612, 792));

    /// <summary>ISO A4 (595.28 × 841.89 pt).</summary>
    public static PdfPageGeometry A4 { get; } = FromSize(new SizeD(595.2756, 841.8898));

    /// <summary>Creates an unrotated page whose media box starts at the origin.</summary>
    /// <param name="sizePoints">The page size in points.</param>
    /// <param name="rotation">The page rotation.</param>
    /// <returns>The geometry.</returns>
    public static PdfPageGeometry FromSize(SizeD sizePoints, PageRotation rotation = PageRotation.None)
        => new(new RectD(0, 0, sizePoints.Width, sizePoints.Height), null, rotation);

    /// <summary>
    /// Gets the visible page box in user space: <see cref="CropBox"/> ∩ <see cref="MediaBox"/> when a crop box exists
    /// and the intersection is not empty, otherwise the (normalized) <see cref="MediaBox"/> (ISO 32000-1 §14.11.2).
    /// </summary>
    public RectD EffectiveBox
    {
        get
        {
            var media = MediaBox.Normalize();
            if (CropBox is { } crop)
            {
                var intersection = crop.Normalize().Intersect(media);
                if (!intersection.IsEmpty)
                {
                    return intersection;
                }
            }

            return media;
        }
    }

    /// <summary>Gets the size of <see cref="EffectiveBox"/> before rotation.</summary>
    public SizeD UnrotatedSizePoints => EffectiveBox.Size;

    /// <summary>Gets the displayed page size in points (width and height swapped for 90° and 270°).</summary>
    public SizeD DisplaySizePoints
        => Rotation.SwapsDimensions() ? UnrotatedSizePoints.Swap() : UnrotatedSizePoints;

    /// <summary>
    /// Gets the transform from PDF user space to <em>display points</em>: top-left origin, y-down, in points,
    /// covering <c>[0, DisplaySizePoints.Width] × [0, DisplaySizePoints.Height]</c> after the <c>/Rotate</c>
    /// clockwise rotation and the effective-box offset.
    /// </summary>
    public Matrix2D PageToDisplay
    {
        get
        {
            var box = EffectiveBox;

            // Unrotated display: u = x - left, v = top - y  (top = box.Y + box.Height in y-up space).
            var flip = new Matrix2D(1, 0, 0, -1, -box.X, box.Y + box.Height);
            var w = box.Width;
            var h = box.Height;
            var rotate = Rotation switch
            {
                // (u, v) -> (h - v, u)
                PageRotation.Rotate90 => new Matrix2D(0, 1, -1, 0, h, 0),

                // (u, v) -> (w - u, h - v)
                PageRotation.Rotate180 => new Matrix2D(-1, 0, 0, -1, w, h),

                // (u, v) -> (v, w - u)
                PageRotation.Rotate270 => new Matrix2D(0, -1, 1, 0, 0, w),
                _ => Matrix2D.Identity,
            };
            return flip * rotate;
        }
    }

    /// <summary>Gets the transform from display points back to PDF user space.</summary>
    public Matrix2D DisplayToPage => PageToDisplay.Invert();

    /// <summary>Returns a copy with a different rotation.</summary>
    /// <param name="rotation">The new rotation.</param>
    /// <returns>The new geometry.</returns>
    public PdfPageGeometry WithRotation(PageRotation rotation) => this with { Rotation = rotation };

    /// <summary>Returns a copy rotated by an additional number of clockwise quarter turns.</summary>
    /// <param name="quarterTurnsClockwise">The quarter turns to add (negative = counter-clockwise).</param>
    /// <returns>The new geometry.</returns>
    public PdfPageGeometry RotatedBy(int quarterTurnsClockwise) => this with { Rotation = Rotation.Add(quarterTurnsClockwise) };

    /// <summary>Returns a copy with a different crop box (<see langword="null"/> clears it).</summary>
    /// <param name="cropBox">The new crop box in user space points.</param>
    /// <returns>The new geometry.</returns>
    public PdfPageGeometry WithCropBox(RectD? cropBox) => this with { CropBox = cropBox };
}
