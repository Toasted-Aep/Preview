using PreviewClone.Core.Color;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>
/// One region of a PDF page found by <see cref="IPdfDocumentHandle.GetImageRegionsAsync"/> (form XObjects are recursed
/// into) for Dark Appearance: either an image object with its rotated outline and content class, or — with class
/// <see cref="ImageContentClass.ChromaticFill"/> — a chromatic filled vector path with its exact <see cref="Outline"/>,
/// <see cref="FillRule"/> and <see cref="Clip"/> bounds (M2-DESIGN §3 bucket 3).
/// </summary>
/// <param name="PageIndex">The zero-based page index.</param>
/// <param name="Quad">The four corners of the image's unit square mapped by its matrix, in PDF page points (user space,
/// bottom-left origin), in order (0,0), (1,0), (1,1), (0,1) of image space. For an outline region (see
/// <see cref="FromOutline"/>) it is the four corners of <paramref name="Bounds"/>.</param>
/// <param name="Bounds">The axis-aligned bounds of <paramref name="Quad"/> in page points.</param>
/// <param name="Class">The content class from <see cref="ImageContentClassifier"/>, or
/// <see cref="ImageContentClass.ChromaticFill"/> for a vector fill.</param>
public sealed record PdfImageRegion(int PageIndex, IReadOnlyList<PointD> Quad, RectD Bounds, ImageContentClass Class)
{
    /// <summary>Gets the zero-based page index.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int PageIndex { get; init; } = PageIndex >= 0
        ? PageIndex
        : throw new ArgumentOutOfRangeException(nameof(PageIndex), PageIndex, "Page index must not be negative.");

    /// <summary>Gets the four corners in page points.</summary>
    /// <exception cref="ArgumentException">The list is null or does not hold exactly four points.</exception>
    public IReadOnlyList<PointD> Quad { get; init; } = Quad is { Count: 4 }
        ? Quad
        : throw new ArgumentException("An image region quad must have exactly four points.", nameof(Quad));

    /// <summary>
    /// Gets the exact outline of the region as closed polygons (rings) in page points, or <see langword="null"/> when the
    /// region is its <see cref="Quad"/>. Each ring is implicitly closed (the last point connects to the first); rings with
    /// fewer than three points cover nothing. Curved paths are flattened (the PDF engine keeps the error ≤ 0.25 pt).
    /// </summary>
    /// <exception cref="ArgumentException">A ring is <see langword="null"/>.</exception>
    public IReadOnlyList<IReadOnlyList<PointD>>? Outline
    {
        get;
        init => field = value is null || value.All(ring => ring is not null)
            ? value
            : throw new ArgumentException("An outline must not contain null rings.", nameof(Outline));
    }

    /// <summary>Gets the rule that decides which points <see cref="Outline"/> covers (ignored for quads).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="PdfFillRule"/>.</exception>
    public PdfFillRule FillRule
    {
        get;
        init => field = Enum.IsDefined(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(FillRule), value, "Unknown fill rule.");
    }

    /// <summary>
    /// Gets the axis-aligned clip bounds in page points (from the object's clip path and enclosing form bounding boxes), or
    /// <see langword="null"/> when the region is not clipped. Nothing outside it belongs to the region.
    /// </summary>
    public RectD? Clip { get; init; }

    /// <summary>Gets a value indicating whether the image keeps its original colours under Dark Appearance.</summary>
    public bool IsPhoto => Class == ImageContentClass.ContinuousTone;

    /// <summary>
    /// Gets a value indicating whether the region keeps its original colours under the default Dark Appearance parameters:
    /// a continuous-tone photo or a chromatic vector fill (see <see cref="PhotoMaskRasterizer.IsKept"/> for other
    /// parameters).
    /// </summary>
    public bool KeepsOriginalColors => Class is ImageContentClass.ContinuousTone or ImageContentClass.ChromaticFill;

    /// <summary>Creates a region from a quad, computing <see cref="Bounds"/>.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="quad">The four corners in page points.</param>
    /// <param name="contentClass">The content class.</param>
    /// <returns>The region.</returns>
    public static PdfImageRegion FromQuad(int pageIndex, IReadOnlyList<PointD> quad, ImageContentClass contentClass)
    {
        ArgumentNullException.ThrowIfNull(quad);
        if (quad.Count != 4)
        {
            throw new ArgumentException("An image region quad must have exactly four points.", nameof(quad));
        }

        var minX = quad.Min(p => p.X);
        var minY = quad.Min(p => p.Y);
        var maxX = quad.Max(p => p.X);
        var maxY = quad.Max(p => p.Y);
        return new PdfImageRegion(pageIndex, quad.ToArray(), RectD.FromLTRB(minX, minY, maxX, maxY), contentClass);
    }

    /// <summary>
    /// Creates an outline region (by default a <see cref="ImageContentClass.ChromaticFill"/>). The rings are copied;
    /// <see cref="Bounds"/> is the bounding box of their points, intersected with <paramref name="clip"/> when given (it is
    /// <see cref="RectD.Empty"/> when they do not overlap), and <see cref="Quad"/> holds the corners of
    /// <see cref="Bounds"/>.
    /// </summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="outline">The closed rings in page points.</param>
    /// <param name="fillRule">The fill rule of the rings.</param>
    /// <param name="clip">The clip bounds in page points, or <see langword="null"/>.</param>
    /// <param name="contentClass">The content class.</param>
    /// <returns>The region.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="outline"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A ring is <see langword="null"/>, or no ring has three or more finite points.</exception>
    public static PdfImageRegion FromOutline(
        int pageIndex,
        IReadOnlyList<IReadOnlyList<PointD>> outline,
        PdfFillRule fillRule,
        RectD? clip = null,
        ImageContentClass contentClass = ImageContentClass.ChromaticFill)
    {
        ArgumentNullException.ThrowIfNull(outline);
        var rings = new IReadOnlyList<PointD>[outline.Count];
        var bounds = RectD.Empty;
        var any = false;
        for (var i = 0; i < outline.Count; i++)
        {
            var ring = outline[i] ?? throw new ArgumentException("An outline must not contain null rings.", nameof(outline));
            rings[i] = ring.ToArray();
            if (ring.Count < 3)
            {
                continue;
            }

            foreach (var p in ring)
            {
                if (!double.IsFinite(p.X) || !double.IsFinite(p.Y))
                {
                    continue;
                }

                bounds = any ? bounds.Union(p) : new RectD(p.X, p.Y, 0, 0);
                any = true;
            }
        }

        if (!any)
        {
            throw new ArgumentException("An outline needs at least one ring with three or more finite points.", nameof(outline));
        }

        if (clip is { } c)
        {
            bounds = bounds.Intersect(c);
        }

        PointD[] quad = [bounds.TopLeft, new(bounds.Right, bounds.Top), bounds.BottomRight, new(bounds.Left, bounds.Bottom)];
        return new PdfImageRegion(pageIndex, quad, bounds, contentClass) { Outline = rings, FillRule = fillRule, Clip = clip };
    }
}
