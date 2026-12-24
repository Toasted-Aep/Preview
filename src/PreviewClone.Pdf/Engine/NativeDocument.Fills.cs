using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Redaction;

namespace PreviewClone.Pdf.Engine;

/// <summary>
/// Chromatic vector fills for Dark Appearance (M2-DESIGN §3 bucket 3): filled path objects whose fill colour is chromatic
/// and whose page-space area is within the qualifying share of the page are reported as
/// <see cref="ImageContentClass.ChromaticFill"/> regions with their exact outline, fill rule and clip bounds.
/// </summary>
/// <remarks>
/// The thresholds are <see cref="DarkAppearanceParameters.Default"/>'s (see <see cref="ChromaticFillClassifier"/>). The fill
/// colour is PDFium's resolved RGB (any colour space converted to RGB) with the constant fill alpha; soft masks and blend
/// modes are not considered. Shadings and pattern fills are not preserved: PDFium resolves a shading pattern to white and a
/// coloured tiling pattern to neutral grey, so they never pass the chroma test (documented gap). Text clipping paths are not
/// read (only path clips bound a fill).
/// <para><b>Limits</b> (documented in M2-DESIGN §3): an outline with more than <see cref="MaxFillOutlinePoints"/> flattened
/// vertices is skipped (it keeps inverting). A page with more than <see cref="MaxChromaticFillsPerPage"/> qualifying fills, or
/// with more than <see cref="MaxChromaticFillPointsPerPage"/> outline vertices in total, keeps none of them: the whole page
/// falls back to the two-bucket mapping (photos still keep their colours), which bounds the inspection, the cached regions and
/// the per-tile mask work, and avoids a page where only some of its fills keep their colours.</para>
/// </remarks>
internal sealed unsafe partial class NativeDocument
{
    /// <summary>The maximum deviation of a flattened fill outline from the true curve, in points (design: ≤ 0.25 pt).</summary>
    public const double FillFlatteningTolerance = 0.25;

    /// <summary>The largest flattened outline (vertex count) a chromatic fill may have.</summary>
    public const int MaxFillOutlinePoints = 20_000;

    /// <summary>The most chromatic fills a page may keep; a page with more keeps none (two-bucket fallback).</summary>
    public const int MaxChromaticFillsPerPage = 2_000;

    /// <summary>The most outline vertices the chromatic fills of one page may have in total; beyond it the page keeps none.</summary>
    public const int MaxChromaticFillPointsPerPage = 200_000;

    /// <summary>
    /// Returns the chromatic-fill region of a path object, or <see langword="null"/> when it is not filled, not chromatic,
    /// too transparent, too small or too large.
    /// </summary>
    /// <param name="path">The path object.</param>
    /// <param name="parent">Maps the path's containing stream space (page or form content) to page space.</param>
    /// <param name="inheritedClip">The page-space clip of the enclosing form objects, or <see langword="null"/>.</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="pageArea">The page area in square points.</param>
    /// <returns>The region, or <see langword="null"/>.</returns>
    internal static PdfImageRegion? ReadChromaticFill(nint path, Matrix2D parent, RectD? inheritedClip, int pageIndex, double pageArea)
    {
        int fillMode, stroke;
        if (PdfiumNative.FPDFPath_GetDrawMode(path, &fillMode, &stroke) == 0 || fillMode == PdfiumConstants.FillModeNone)
        {
            return null;
        }

        uint r, g, b, a;
        if (PdfiumNative.FPDFPageObj_GetFillColor(path, &r, &g, &b, &a) == 0)
        {
            return null;
        }

        var parameters = DarkAppearanceParameters.Default;
        var fill = new ColorRgba(ToByte(r), ToByte(g), ToByte(b), ToByte(a));
        if (!ChromaticFillClassifier.IsChromatic(fill, parameters))
        {
            return null;
        }

        var pathToPage = NativeDocument.GetObjectMatrix(path) * parent;
        if (!(Math.Abs(pathToPage.Determinant) > 1e-12))
        {
            return null;
        }

        // Cheap upper bounds before reading segments: the object's bounds (stroke included) mapped to the page — first alone
        // (tiny chromatic marks, common by the thousand on maps and charts, never read their clip path), then clipped.
        var minArea = parameters.ChromaticFillMinAreaFraction * pageArea;
        var bounds = ReadPageBounds(path, parent);
        if (bounds is { } objectBounds && objectBounds.Width * objectBounds.Height < minArea)
        {
            return null;
        }

        var clip = IntersectClips(inheritedClip, ReadClipBounds(path, parent));
        if (bounds is { } unclipped && clip is { } c)
        {
            var visible = unclipped.Intersect(c);
            if (visible.Width * visible.Height < minArea)
            {
                return null;
            }
        }

        var outline = ReadFillOutline(path, pathToPage);
        if (outline is null)
        {
            return null;
        }

        var rule = fillMode == PdfiumConstants.FillModeAlternate ? PdfFillRule.EvenOdd : PdfFillRule.NonZero;
        var area = ChromaticFillClassifier.FillArea(outline, rule, clip);
        return ChromaticFillClassifier.IsAreaInRange(area, pageArea, parameters)
            ? PdfImageRegion.FromOutline(pageIndex, outline, rule, clip)
            : null;
    }

    /// <summary>
    /// Reads a path's subpaths as closed rings in page space, Béziers flattened within
    /// <see cref="FillFlatteningTolerance"/>; consecutive duplicate vertices are dropped.
    /// </summary>
    /// <param name="path">The path object.</param>
    /// <param name="pathToPage">Maps path space to page space.</param>
    /// <returns>The rings, or <see langword="null"/> when none has three vertices or the outline is too large.</returns>
    internal static List<IReadOnlyList<PointD>>? ReadFillOutline(nint path, Matrix2D pathToPage)
    {
        var rings = new List<IReadOnlyList<PointD>>();
        var total = 0;
        foreach (var subpath in RedactionGeometry.Flatten(PageRedactor.ReadSegments(path, pathToPage), FillFlatteningTolerance))
        {
            var ring = new List<PointD>(subpath.Points.Count);
            foreach (var p in subpath.Points)
            {
                if (double.IsFinite(p.X) && double.IsFinite(p.Y) && (ring.Count == 0 || !ring[^1].IsNear(p, 1e-9)))
                {
                    ring.Add(p);
                }
            }

            if (ring.Count > 1 && ring[0].IsNear(ring[^1], 1e-9))
            {
                ring.RemoveAt(ring.Count - 1);
            }

            if (ring.Count < 3)
            {
                continue;
            }

            total += ring.Count;
            if (total > MaxFillOutlinePoints)
            {
                return null;
            }

            rings.Add(ring);
        }

        return rings.Count == 0 ? null : rings;
    }

    /// <summary>
    /// Returns the page-space bounds of an object's own clip path (the intersection of the bounds of each clip subpath; for a
    /// form child this includes its form's /BBox), or <see langword="null"/> when the object is not clipped. PDFium drops a
    /// rectangular clip that fully contains its object, so a missing clip never hides a cut.
    /// </summary>
    /// <param name="pageObject">The page object.</param>
    /// <param name="parent">Maps the object's containing stream space to page space (clip paths live in that space).</param>
    /// <returns>The clip bounds (<see cref="RectD.Empty"/> when the clip hides everything), or <see langword="null"/>.</returns>
    internal static RectD? ReadClipBounds(nint pageObject, Matrix2D parent)
    {
        var clip = PdfiumNative.FPDFPageObj_GetClipPath(pageObject);
        if (clip == 0)
        {
            return null;
        }

        var paths = PdfiumNative.FPDFClipPath_CountPaths(clip);
        RectD? result = null;
        var points = new List<PointD>();
        for (var p = 0; p < paths; p++)
        {
            points.Clear();
            var segments = PdfiumNative.FPDFClipPath_CountPathSegments(clip, p);
            for (var s = 0; s < segments; s++)
            {
                var segment = PdfiumNative.FPDFClipPath_GetPathSegment(clip, p, s);
                float x, y;
                if (segment != 0 && PdfiumNative.FPDFPathSegment_GetPoint(segment, &x, &y) != 0 && float.IsFinite(x) && float.IsFinite(y))
                {
                    points.Add(parent.Transform(new PointD(x, y)));
                }
            }

            if (points.Count == 0)
            {
                continue;
            }

            var bounds = RectD.BoundingBox(points);
            result = result is { } current ? current.Intersect(bounds) : bounds;
        }

        return result;
    }

    private static RectD? ReadPageBounds(nint pageObject, Matrix2D parent)
    {
        float left, bottom, right, top;
        if (PdfiumNative.FPDFPageObj_GetBounds(pageObject, &left, &bottom, &right, &top) == 0)
        {
            return null;
        }

        return RectD.BoundingBox(
        [
            parent.Transform(new PointD(left, bottom)),
            parent.Transform(new PointD(right, bottom)),
            parent.Transform(new PointD(right, top)),
            parent.Transform(new PointD(left, top)),
        ]);
    }

    private static byte ToByte(uint value) => (byte)Math.Min(value, 255u);

    /// <summary>Counts the chromatic fills of one page against <see cref="MaxChromaticFillsPerPage"/> and <see cref="MaxChromaticFillPointsPerPage"/>.</summary>
    internal sealed class ChromaticFillBudget
    {
        private int _fills;
        private long _points;

        /// <summary>Gets a value indicating whether the page exceeded a limit (its fills are then all dropped).</summary>
        public bool Exceeded { get; private set; }

        /// <summary>Counts a qualifying fill.</summary>
        /// <param name="fill">The fill region.</param>
        /// <returns><see langword="false"/> once a limit is exceeded.</returns>
        public bool TryAdd(PdfImageRegion fill)
        {
            if (Exceeded)
            {
                return false;
            }

            _fills++;
            foreach (var ring in fill.Outline ?? [])
            {
                _points += ring.Count;
            }

            Exceeded = _fills > MaxChromaticFillsPerPage || _points > MaxChromaticFillPointsPerPage;
            return !Exceeded;
        }
    }
}
