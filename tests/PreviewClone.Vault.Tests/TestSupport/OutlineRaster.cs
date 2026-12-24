using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Vault.Tests.TestSupport;

/// <summary>Rasterises filled contours (non-zero winding) and compares them with the synthetic ground truth.</summary>
internal static class OutlineRaster
{
    /// <summary>Fills contours into a mask; pixel (x, y) is inside when its centre / scale (after <paramref name="offset"/>) is.</summary>
    public static bool[] Fill(IReadOnlyList<BezierContour> contours, int width, int height, double scale, PointD offset)
    {
        var edges = new List<(PointD A, PointD B)>();
        foreach (var contour in contours)
        {
            var pts = contour.Flatten(0.0005);
            for (var i = 0; i < pts.Count; i++)
            {
                var a = (pts[i] - offset) * scale;
                var b = (pts[(i + 1) % pts.Count] - offset) * scale;
                if (a.Y != b.Y)
                {
                    edges.Add((a, b));
                }
            }
        }

        var mask = new bool[width * height];
        var crossings = new List<(double X, int Winding)>();
        for (var y = 0; y < height; y++)
        {
            var sy = y + 0.5;
            crossings.Clear();
            foreach (var (a, b) in edges)
            {
                if ((a.Y <= sy && b.Y > sy) || (b.Y <= sy && a.Y > sy))
                {
                    var x = a.X + ((sy - a.Y) / (b.Y - a.Y) * (b.X - a.X));
                    crossings.Add((x, b.Y > a.Y ? 1 : -1));
                }
            }

            crossings.Sort((p, q) => p.X.CompareTo(q.X));
            var winding = 0;
            for (var k = 0; k < crossings.Count - 1; k++)
            {
                winding += crossings[k].Winding;
                if (winding == 0)
                {
                    continue;
                }

                var x0 = Math.Max(0, (int)Math.Ceiling(crossings[k].X - 0.5));
                var x1 = Math.Min(width - 1, (int)Math.Floor(crossings[k + 1].X - 0.5));
                for (var x = x0; x <= x1; x++)
                {
                    mask[(y * width) + x] = true;
                }
            }
        }

        return mask;
    }

    /// <summary>
    /// IoU between a captured signature and the ground truth, both normalised to their own ink box (top-left at the origin,
    /// height 1), rasterised at <paramref name="resolution"/> pixels per unit.
    /// </summary>
    public static double IoU(VectorSignature captured, SyntheticSignature truth, int resolution = 400)
    {
        var gtBox = truth.InkBounds;
        var aspect = Math.Max(captured.Bounds.Width / captured.Bounds.Height, gtBox.Width / gtBox.Height);
        var width = (int)Math.Ceiling(aspect * resolution) + 8;
        var height = resolution + 8;
        var got = Fill(captured.Outlines, width, height, resolution / captured.Bounds.Height, captured.Bounds.TopLeft);
        var expected = new float[width * height];
        var toFrame = Matrix2D.CreateScale(gtBox.Height / resolution) * Matrix2D.CreateTranslation(gtBox.Left, gtBox.Top);
        truth.Rasterize(expected, width, height, toFrame, gtBox.Height / resolution);
        int inter = 0, union = 0;
        for (var i = 0; i < got.Length; i++)
        {
            var e = expected[i] >= 0.5f;
            inter += got[i] && e ? 1 : 0;
            union += got[i] || e ? 1 : 0;
        }

        return union == 0 ? 0 : inter / (double)union;
    }
}
