using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Color;

/// <summary>
/// Rasterises the regions of a page that keep their original colours under Dark Appearance — continuous-tone
/// <see cref="PdfImageRegion"/>s and (M2-DESIGN §3 bucket 3) <see cref="ImageContentClass.ChromaticFill"/> vector fills —
/// into a Gray8 mask for one canvas tile (255 = keep). Pure and anti-aliased.
/// </summary>
/// <remarks>
/// <para>Pixel (x, y) covers the square [x, x+1] × [y, y+1] of tile pixel space; every region is mapped by the same
/// page→tile transform.</para>
/// <para><b>Quads</b> (regions without <see cref="PdfImageRegion.Outline"/>) are replaced by their convex hull (quads of
/// affine image matrices are parallelograms, so this only guards against malformed input) and their exact area of
/// intersection with every pixel square is computed analytically (half-plane clipping).</para>
/// <para><b>Outlines</b> are clipped to <see cref="PdfImageRegion.Clip"/> in page space and to the tile, then scan-converted
/// under their <see cref="PdfImageRegion.FillRule"/> (non-zero or even-odd) with 16 samples per pixel row and exact
/// horizontal coverage of each covered span, so coverage is anti-aliased to within 1/32 of a pixel row.</para>
/// <para>A <see cref="PdfImageRegion.Clip"/> also clips quads. Coverage from several regions is summed and saturated at 1,
/// so regions split into abutting strips leave no seams. The mask value is <c>round(coverage × 255)</c>.</para>
/// </remarks>
public static class PhotoMaskRasterizer
{
    /// <summary>
    /// Rasterises the kept regions with <see cref="DarkAppearanceParameters.Default"/> (continuous-tone photos and
    /// chromatic fills).
    /// </summary>
    /// <param name="regions">The page's regions; only those for which <see cref="IsKept"/> holds are drawn.</param>
    /// <param name="pageToTile">Maps page points to tile pixels.</param>
    /// <param name="tileWidth">The tile width in pixels.</param>
    /// <param name="tileHeight">The tile height in pixels.</param>
    /// <returns>A Gray8 mask of the tile size.</returns>
    public static ImageFrameBuffer Rasterize(IEnumerable<PdfImageRegion> regions, Matrix2D pageToTile, int tileWidth, int tileHeight)
        => Rasterize(regions, pageToTile, tileWidth, tileHeight, DarkAppearanceParameters.Default);

    /// <summary>Returns whether a region keeps its original colours (is drawn into the mask) under the given parameters.</summary>
    /// <param name="region">The region.</param>
    /// <param name="parameters">The Dark Appearance parameters.</param>
    /// <returns><see langword="true"/> for continuous-tone photos, and for chromatic fills while
    /// <see cref="DarkAppearanceParameters.PreserveChromaticFills"/> is set.</returns>
    public static bool IsKept(PdfImageRegion region, DarkAppearanceParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(region);
        ArgumentNullException.ThrowIfNull(parameters);
        return region.Class == ImageContentClass.ContinuousTone
            || (region.Class == ImageContentClass.ChromaticFill && parameters.PreserveChromaticFills);
    }

    /// <summary>
    /// Replaces every <see cref="ImageContentClass.ChromaticFill"/> whose outline is a single axis-aligned rectangle in tile
    /// space by the pixel rectangle a renderer that fills such rectangles without anti-aliasing paints — PDFium's rectangle
    /// fast path: the outer pixel rectangle, trimmed by one column (row) on the less covered side (the right or bottom one on
    /// a tie) when it is wider (taller) than the rounded-up width (height); a clip is snapped to its outer pixel rectangle.
    /// A mask rasterised from the result matches such a rendering pixel for pixel, so half-covered edge pixels that the
    /// renderer left as paper (or painted fully) do not show a light (or dark) fringe under Dark Appearance.
    /// </summary>
    /// <param name="regions">The page's regions.</param>
    /// <param name="pageToTile">Maps page points to tile pixels (the transform the regions are rasterised with).</param>
    /// <returns>The regions with snapped rectangles (the same instance when nothing changes); a rectangle whose snapped
    /// area is empty is dropped.</returns>
    public static IReadOnlyList<PdfImageRegion> SnapRectangularFills(IReadOnlyList<PdfImageRegion> regions, Matrix2D pageToTile)
    {
        ArgumentNullException.ThrowIfNull(regions);
        if (!pageToTile.TryInvert(out var tileToPage))
        {
            return regions;
        }

        List<PdfImageRegion>? result = null;
        for (var i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            PdfImageRegion? replacement = region;
            if (region is { Class: ImageContentClass.ChromaticFill, Outline: [{ Count: 4 } ring] } && TryTileRectangle(ring, pageToTile, out var rect))
            {
                replacement = SnapRectangle(region, rect, pageToTile, tileToPage);
            }

            if (result is null && !ReferenceEquals(replacement, region))
            {
                result = new List<PdfImageRegion>(regions.Count);
                for (var k = 0; k < i; k++)
                {
                    result.Add(regions[k]);
                }
            }

            if (result is not null && replacement is not null)
            {
                result.Add(replacement);
            }
        }

        return result ?? regions;
    }

    /// <summary>Rasterises the regions kept under <paramref name="parameters"/> (see <see cref="IsKept"/>).</summary>
    /// <param name="regions">The page's regions.</param>
    /// <param name="pageToTile">Maps page points to tile pixels.</param>
    /// <param name="tileWidth">The tile width in pixels.</param>
    /// <param name="tileHeight">The tile height in pixels.</param>
    /// <param name="parameters">The Dark Appearance parameters (<see cref="DarkAppearanceParameters.PreserveChromaticFills"/>).</param>
    /// <returns>A Gray8 mask of the tile size.</returns>
    public static ImageFrameBuffer Rasterize(IEnumerable<PdfImageRegion> regions, Matrix2D pageToTile, int tileWidth, int tileHeight, DarkAppearanceParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileHeight);
        var coverage = new float[tileWidth * tileHeight];
        var tile = new RectD(-1, -1, tileWidth + 2, tileHeight + 2);
        foreach (var region in regions)
        {
            if (region is null || !IsKept(region, parameters) || !Touches(region, pageToTile, tile))
            {
                continue;
            }

            if (region.Outline is { } outline)
            {
                var rings = new List<IReadOnlyList<PointD>>(outline.Count);
                foreach (var ring in outline)
                {
                    IReadOnlyList<PointD> clipped = region.Clip is { } clip ? PolygonFill.ClipRing(ring, clip) : ring;
                    if (clipped.Count < 3)
                    {
                        continue;
                    }

                    var mapped = new PointD[clipped.Count];
                    for (var i = 0; i < mapped.Length; i++)
                    {
                        mapped[i] = pageToTile.Transform(clipped[i]);
                    }

                    // Clipping to the tile (plus a pixel of margin) keeps the winding inside it and bounds the work.
                    var visible = PolygonFill.ClipRing(mapped, tile);
                    if (visible.Count >= 3)
                    {
                        rings.Add(visible);
                    }
                }

                PolygonFill.Accumulate(rings, region.FillRule, coverage, tileWidth, tileHeight);
                continue;
            }

            IReadOnlyList<PointD> quad = region.Clip is { } quadClip ? PolygonFill.ClipRing(region.Quad, quadClip) : region.Quad;
            if (quad.Count < 3)
            {
                continue;
            }

            var points = new PointD[quad.Count];
            for (var i = 0; i < points.Length; i++)
            {
                points[i] = pageToTile.Transform(quad[i]);
            }

            AccumulatePolygon(ConvexHull(points), coverage, tileWidth, tileHeight);
        }

        var mask = ImageFrameBuffer.Create(tileWidth, tileHeight, PixelFormatKind.Gray8);
        for (var y = 0; y < tileHeight; y++)
        {
            var row = mask.GetRow(y);
            for (var x = 0; x < tileWidth; x++)
            {
                row[x] = (byte)Math.Round(Math.Min(1f, coverage[(y * tileWidth) + x]) * 255.0, MidpointRounding.AwayFromZero);
            }
        }

        return mask;
    }

    /// <summary>Returns the exact area of a convex polygon inside the pixel square at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    /// <param name="convex">A convex polygon in either winding.</param>
    /// <param name="x">The pixel column.</param>
    /// <param name="y">The pixel row.</param>
    /// <returns>The covered area in [0, 1].</returns>
    internal static double PixelCoverage(IReadOnlyList<PointD> convex, int x, int y)
    {
        List<PointD> poly = [new(x, y), new(x + 1, y), new(x + 1, y + 1), new(x, y + 1)];
        var orientation = Math.Sign(SignedArea(convex));
        if (orientation == 0)
        {
            return 0;
        }

        for (var i = 0; i < convex.Count && poly.Count > 0; i++)
        {
            poly = ClipHalfPlane(poly, convex[i], convex[(i + 1) % convex.Count], orientation);
        }

        return poly.Count < 3 ? 0 : Math.Abs(SignedArea(poly));
    }

    // Whether the region's page bounds (outline or quad, cut by its clip) map onto the tile: regions elsewhere on the page are
    // skipped before any per-vertex work, so a tile costs only what touches it.
    private static bool Touches(PdfImageRegion region, Matrix2D pageToTile, RectD tile)
    {
        RectD bounds;
        if (region.Outline is { } outline)
        {
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            foreach (var ring in outline)
            {
                foreach (var p in ring)
                {
                    if (double.IsFinite(p.X) && double.IsFinite(p.Y))
                    {
                        minX = Math.Min(minX, p.X);
                        minY = Math.Min(minY, p.Y);
                        maxX = Math.Max(maxX, p.X);
                        maxY = Math.Max(maxY, p.Y);
                    }
                }
            }

            if (!(maxX >= minX) || !(maxY >= minY))
            {
                return false;
            }

            bounds = RectD.FromLTRB(minX, minY, maxX, maxY);
        }
        else
        {
            bounds = RectD.BoundingBox(region.Quad.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y)));
        }

        if (region.Clip is { } clip)
        {
            bounds = bounds.Intersect(clip);
            if (bounds.IsEmpty)
            {
                return false;
            }
        }

        var mapped = RectD.BoundingBox(
        [
            pageToTile.Transform(bounds.TopLeft),
            pageToTile.Transform(bounds.TopRight),
            pageToTile.Transform(bounds.BottomRight),
            pageToTile.Transform(bounds.BottomLeft),
        ]);

        // Degenerate (zero-width or zero-height) bounds cover nothing; IntersectsWith is strict on both axes.
        return mapped.IntersectsWith(tile);
    }

    // Whether a 4-point ring maps to an axis-aligned rectangle in tile space; returns its tile-space bounds.
    private static bool TryTileRectangle(IReadOnlyList<PointD> ring, Matrix2D pageToTile, out RectD rect)
    {
        rect = RectD.Empty;
        var p = new PointD[4];
        for (var i = 0; i < 4; i++)
        {
            p[i] = pageToTile.Transform(ring[i]);
            if (!double.IsFinite(p[i].X) || !double.IsFinite(p[i].Y))
            {
                return false;
            }
        }

        var bounds = RectD.BoundingBox(p);
        if (!(bounds.Width > 0) || !(bounds.Height > 0))
        {
            return false;
        }

        var eps = 1e-7 * Math.Max(1, Math.Max(Math.Max(Math.Abs(bounds.Left), Math.Abs(bounds.Right)), Math.Max(Math.Abs(bounds.Top), Math.Abs(bounds.Bottom))));
        for (var i = 0; i < 4; i++)
        {
            var a = p[i];
            var b = p[(i + 1) % 4];
            var onCornerX = Math.Abs(a.X - bounds.Left) <= eps || Math.Abs(a.X - bounds.Right) <= eps;
            var onCornerY = Math.Abs(a.Y - bounds.Top) <= eps || Math.Abs(a.Y - bounds.Bottom) <= eps;
            if (!onCornerX || !onCornerY || (Math.Abs(a.X - b.X) > eps && Math.Abs(a.Y - b.Y) > eps))
            {
                return false;
            }
        }

        // Four corners joined by axis-aligned edges enclose the whole box unless the ring doubles back on itself.
        if (Math.Abs(SignedArea(p)) < bounds.Width * bounds.Height * (1 - 1e-6))
        {
            return false;
        }

        rect = bounds;
        return true;
    }

    private static PdfImageRegion? SnapRectangle(PdfImageRegion region, RectD rect, Matrix2D pageToTile, Matrix2D tileToPage)
    {
        var left = Math.Floor(rect.Left);
        var right = Math.Ceiling(rect.Right);
        var top = Math.Floor(rect.Top);
        var bottom = Math.Ceiling(rect.Bottom);
        if (right - left >= Math.Ceiling(rect.Width) + 1)
        {
            if (rect.Left - left > right - rect.Right)
            {
                left++;
            }
            else
            {
                right--;
            }
        }

        if (bottom - top >= Math.Ceiling(rect.Height) + 1)
        {
            if (rect.Top - top > bottom - rect.Bottom)
            {
                top++;
            }
            else
            {
                bottom--;
            }
        }

        var snapped = RectD.FromLTRB(left, top, right, bottom);
        if (region.Clip is { } clip)
        {
            var c = RectD.BoundingBox(
            [
                pageToTile.Transform(clip.TopLeft),
                pageToTile.Transform(clip.TopRight),
                pageToTile.Transform(clip.BottomRight),
                pageToTile.Transform(clip.BottomLeft),
            ]);
            snapped = snapped.Intersect(RectD.FromLTRB(Math.Floor(c.Left), Math.Floor(c.Top), Math.Ceiling(c.Right), Math.Ceiling(c.Bottom)));
        }

        if (snapped.IsEmpty)
        {
            return null;
        }

        PointD[] corners =
        [
            tileToPage.Transform(snapped.TopLeft),
            tileToPage.Transform(snapped.TopRight),
            tileToPage.Transform(snapped.BottomRight),
            tileToPage.Transform(snapped.BottomLeft),
        ];
        return PdfImageRegion.FromOutline(region.PageIndex, [corners], region.FillRule, null, region.Class);
    }

    private static void AccumulatePolygon(IReadOnlyList<PointD> hull, float[] coverage, int width, int height)
    {
        if (hull.Count < 3)
        {
            return;
        }

        var orientation = Math.Sign(SignedArea(hull));
        if (orientation == 0)
        {
            return;
        }

        var x0 = Math.Max(0, (int)Math.Floor(hull.Min(p => p.X)));
        var y0 = Math.Max(0, (int)Math.Floor(hull.Min(p => p.Y)));
        var x1 = Math.Min(width - 1, (int)Math.Ceiling(hull.Max(p => p.X)) - 1);
        var y1 = Math.Min(height - 1, (int)Math.Ceiling(hull.Max(p => p.Y)) - 1);
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                double c;
                switch (Classify(hull, orientation, x, y))
                {
                    case 1:
                        c = 1;
                        break;
                    case -1:
                        continue;
                    default:
                        c = PixelCoverage(hull, x, y);
                        break;
                }

                coverage[(y * width) + x] += (float)c;
            }
        }
    }

    // 1 = square fully inside, -1 = fully outside one edge, 0 = straddles.
    private static int Classify(IReadOnlyList<PointD> hull, int orientation, int x, int y)
    {
        var inside = true;
        for (var i = 0; i < hull.Count; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Count];
            var outsideCorners = 0;
            for (var k = 0; k < 4; k++)
            {
                var px = x + (k is 1 or 2 ? 1 : 0);
                var py = y + (k >= 2 ? 1 : 0);
                if (orientation * Cross(a, b, new PointD(px, py)) < 0)
                {
                    outsideCorners++;
                }
            }

            if (outsideCorners == 4)
            {
                return -1;
            }

            if (outsideCorners > 0)
            {
                inside = false;
            }
        }

        return inside ? 1 : 0;
    }

    private static List<PointD> ClipHalfPlane(List<PointD> poly, PointD a, PointD b, int orientation)
    {
        var result = new List<PointD>(poly.Count + 2);
        for (var i = 0; i < poly.Count; i++)
        {
            var p = poly[i];
            var q = poly[(i + 1) % poly.Count];
            var dp = orientation * Cross(a, b, p);
            var dq = orientation * Cross(a, b, q);
            if (dp >= 0)
            {
                result.Add(p);
            }

            if ((dp >= 0) != (dq >= 0))
            {
                var t = dp / (dp - dq);
                result.Add(new PointD(p.X + ((q.X - p.X) * t), p.Y + ((q.Y - p.Y) * t)));
            }
        }

        return result;
    }

    private static double Cross(PointD a, PointD b, PointD p) => ((b.X - a.X) * (p.Y - a.Y)) - ((b.Y - a.Y) * (p.X - a.X));

    private static double SignedArea(IReadOnlyList<PointD> poly)
    {
        var sum = 0.0;
        for (var i = 0; i < poly.Count; i++)
        {
            var p = poly[i];
            var q = poly[(i + 1) % poly.Count];
            sum += (p.X * q.Y) - (q.X * p.Y);
        }

        return 0.5 * sum;
    }

    // Andrew's monotone chain; returns the hull counter-clockwise (in a y-up frame) without collinear points.
    private static List<PointD> ConvexHull(PointD[] points)
    {
        var sorted = points.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y))
            .Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        if (sorted.Length < 3)
        {
            return [.. sorted];
        }

        var hull = new PointD[sorted.Length * 2];
        var k = 0;
        foreach (var p in sorted)
        {
            while (k >= 2 && Cross(hull[k - 2], hull[k - 1], p) <= 0)
            {
                k--;
            }

            hull[k++] = p;
        }

        for (int i = sorted.Length - 2, lower = k + 1; i >= 0; i--)
        {
            var p = sorted[i];
            while (k >= lower && Cross(hull[k - 2], hull[k - 1], p) <= 0)
            {
                k--;
            }

            hull[k++] = p;
        }

        return [.. hull.Take(k - 1)];
    }
}
