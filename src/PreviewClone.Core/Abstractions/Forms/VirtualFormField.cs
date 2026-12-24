using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Forms;

/// <summary>Where a <see cref="VirtualFormField"/> came from.</summary>
public enum VirtualFormFieldOrigin
{
    /// <summary>Found by flat-form detection.</summary>
    Detected,

    /// <summary>Added by the user (double-click).</summary>
    Manual,
}

/// <summary>
/// A field on a flat (non-AcroForm) page or image: detected or added manually. Bounds are in <b>document space</b> (PDF
/// page points, y-up, for PDFs; image pixels for images). Typing into it creates a <c>FormTextItem</c> overlay item.
/// </summary>
/// <param name="Id">The field id.</param>
/// <param name="PageIndex">The page or frame index.</param>
/// <param name="Bounds">The field rectangle in document space.</param>
/// <param name="Kind">The field kind.</param>
/// <param name="CombCells">The comb cell count (≥ 2 for <see cref="DetectedFormFieldKind.Comb"/>, otherwise 0).</param>
/// <param name="Value">The typed value, or <see langword="null"/>.</param>
public sealed record VirtualFormField(Guid Id, int PageIndex, RectD Bounds, DetectedFormFieldKind Kind, int CombCells = 0, string? Value = null)
{
    /// <summary>Gets the page index (validated non-negative).</summary>
    public int PageIndex { get; init; } = PageIndex >= 0 ? PageIndex : throw new ArgumentOutOfRangeException(nameof(PageIndex), PageIndex, "The page index must not be negative.");

    /// <summary>Gets the bounds (validated non-empty, normalised).</summary>
    public RectD Bounds { get; init; } = !Bounds.Normalize().IsEmpty ? Bounds.Normalize() : throw new ArgumentException("The field bounds must not be empty.", nameof(Bounds));

    /// <summary>Gets the kind (validated defined).</summary>
    public DetectedFormFieldKind Kind { get; init; } = Enum.IsDefined(Kind) ? Kind : throw new ArgumentOutOfRangeException(nameof(Kind), Kind, "Unknown field kind.");

    /// <summary>Gets the comb cell count (validated: ≥ 2 for combs, 0 otherwise).</summary>
    public int CombCells { get; init; } = (Kind == DetectedFormFieldKind.Comb ? CombCells >= 2 : CombCells == 0)
        ? CombCells
        : throw new ArgumentOutOfRangeException(nameof(CombCells), CombCells, "Comb fields need at least two cells; other kinds none.");

    /// <summary>Gets the label used for AutoFill, or <see langword="null"/>.</summary>
    public string? Label { get; init; }

    /// <summary>Gets where the field came from.</summary>
    public VirtualFormFieldOrigin Origin { get; init; } = VirtualFormFieldOrigin.Detected;

    /// <summary>Gets the detection confidence in [0, 1] (1 for manual fields).</summary>
    public double Confidence { get; init; } = 1;

    /// <summary>Returns the comb cell rectangles left to right (the whole bounds for non-comb fields).</summary>
    /// <returns>The cells.</returns>
    public IReadOnlyList<RectD> GetCombCells()
    {
        if (Kind != DetectedFormFieldKind.Comb)
        {
            return [Bounds];
        }

        var width = Bounds.Width / CombCells;
        return Enumerable.Range(0, CombCells).Select(i => new RectD(Bounds.X + (i * width), Bounds.Y, width, Bounds.Height)).ToArray();
    }

    /// <summary>Creates a field from a detection made on a page render, mapping its pixel bounds to document space.</summary>
    /// <param name="detected">The detection (pixel bounds).</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="pixelsToDocument">The render-pixel → document transform (e.g. <c>OcrGeometry.PagePixelsToPoints</c>).</param>
    /// <param name="id">The id to use, or <see langword="null"/> for a new one.</param>
    /// <returns>The field.</returns>
    public static VirtualFormField FromDetected(DetectedFormField detected, int pageIndex, Matrix2D pixelsToDocument, Guid? id = null)
    {
        ArgumentNullException.ThrowIfNull(detected);
        return new VirtualFormField(id ?? Guid.NewGuid(), pageIndex, pixelsToDocument.TransformBounds(detected.Bounds), detected.Kind, detected.CombCells)
        {
            Label = detected.NearbyLabel,
            Origin = VirtualFormFieldOrigin.Detected,
            Confidence = detected.Confidence,
        };
    }
}
