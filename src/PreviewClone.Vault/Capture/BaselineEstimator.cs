namespace PreviewClone.Vault.Capture;

/// <summary>The writing line of a binarised signature: <c>y = Intercept + Slope · x</c> in pixel coordinates (y-down).</summary>
/// <param name="Intercept">The y at x = 0.</param>
/// <param name="Slope">dy/dx (positive = the line descends to the right).</param>
/// <param name="Support">How many touchdown points support the line (0 = percentile fallback).</param>
internal readonly record struct BaselineFit(double Intercept, double Slope, int Support)
{
    /// <summary>Gets the skew angle in degrees (positive = descends to the right).</summary>
    public double AngleDegrees => Math.Atan(Slope) * 180 / Math.PI;

    /// <summary>Returns the line's y at <paramref name="x"/>.</summary>
    /// <param name="x">The x.</param>
    /// <returns>The y.</returns>
    public double YAt(double x) => Intercept + (Slope * x);
}

/// <summary>
/// Baseline and skew detection: the lowest ink pixel of every column forms the bottom envelope; its local maxima (in y-down
/// coordinates, the "touchdowns" where letters sit on the line) are found with a window proportional to the ink height and
/// a line is fitted robustly through them (exhaustive pair consensus, then least squares on the inliers). Descenders produce
/// isolated touchdowns below the line and are rejected as outliers. With fewer than two touchdowns the baseline falls back to
/// the 85th percentile of the ink rows and no skew.
/// </summary>
internal static class BaselineEstimator
{
    private const double MaxSkewDegrees = 20;

    /// <summary>Estimates the baseline.</summary>
    /// <param name="mask">The ink mask.</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <returns>The fit, or <see langword="null"/> without ink.</returns>
    public static BaselineFit? Estimate(bool[] mask, int width, int height)
    {
        var bottom = new int[width];
        int top = int.MaxValue, lowest = -1;
        for (var x = 0; x < width; x++)
        {
            bottom[x] = -1;
            for (var y = height - 1; y >= 0; y--)
            {
                if (mask[(y * width) + x])
                {
                    bottom[x] = y;
                    lowest = Math.Max(lowest, y);
                    break;
                }
            }

            for (var y = 0; y < height && bottom[x] >= 0; y++)
            {
                if (mask[(y * width) + x])
                {
                    top = Math.Min(top, y);
                    break;
                }
            }
        }

        if (lowest < 0)
        {
            return null;
        }

        var inkHeight = lowest - top + 1;
        var window = Math.Max(3, (int)Math.Round(inkHeight * 0.15));
        var candidates = new List<(double X, double Y)>();
        var x0 = 0;
        while (x0 < width)
        {
            if (bottom[x0] < 0 || !IsLocalLowest(bottom, x0, window))
            {
                x0++;
                continue;
            }

            var x1 = x0;
            while (x1 + 1 < width && bottom[x1 + 1] == bottom[x0])
            {
                x1++;
            }

            // Bottom edge of the lowest pixel (continuous coordinates) at the centre of the plateau.
            candidates.Add((((x0 + x1) / 2.0) + 0.5, bottom[x0] + 1.0));
            x0 = x1 + window;
        }

        if (candidates.Count >= 2)
        {
            var tolerance = Math.Max(1.5, inkHeight * 0.03);
            var maxSlope = Math.Tan(MaxSkewDegrees * Math.PI / 180);
            var best = (Count: 0, AbsSlope: double.MaxValue, Intercept: 0.0, Slope: 0.0);
            for (var i = 0; i < candidates.Count; i++)
            {
                for (var j = i + 1; j < candidates.Count; j++)
                {
                    var (xa, ya) = candidates[i];
                    var (xb, yb) = candidates[j];
                    if (Math.Abs(xb - xa) < window)
                    {
                        continue;
                    }

                    var slope = (yb - ya) / (xb - xa);
                    if (Math.Abs(slope) > maxSlope)
                    {
                        continue;
                    }

                    var intercept = ya - (slope * xa);
                    var count = candidates.Count(c => Math.Abs(c.Y - (intercept + (slope * c.X))) <= tolerance);
                    if (count > best.Count || (count == best.Count && Math.Abs(slope) < best.AbsSlope))
                    {
                        best = (count, Math.Abs(slope), intercept, slope);
                    }
                }
            }

            if (best.Count >= 2)
            {
                var inliers = candidates.Where(c => Math.Abs(c.Y - (best.Intercept + (best.Slope * c.X))) <= tolerance).ToArray();
                var (a, b) = LeastSquares(inliers);
                return Math.Abs(b) <= maxSlope ? new BaselineFit(a, b, inliers.Length) : new BaselineFit(best.Intercept, best.Slope, best.Count);
            }
        }

        var rows = new List<int>();
        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i])
            {
                rows.Add(i / width);
            }
        }

        rows.Sort();
        return new BaselineFit(rows[(int)Math.Round(0.85 * (rows.Count - 1))] + 1.0, 0, 0);
    }

    private static bool IsLocalLowest(int[] bottom, int x, int window)
    {
        for (var k = Math.Max(0, x - window); k <= Math.Min(bottom.Length - 1, x + window); k++)
        {
            if (bottom[k] > bottom[x])
            {
                return false;
            }
        }

        return true;
    }

    private static (double Intercept, double Slope) LeastSquares(IReadOnlyList<(double X, double Y)> points)
    {
        var mx = points.Average(p => p.X);
        var my = points.Average(p => p.Y);
        double sxx = 0, sxy = 0;
        foreach (var (x, y) in points)
        {
            sxx += (x - mx) * (x - mx);
            sxy += (x - mx) * (y - my);
        }

        var slope = sxx > 1e-9 ? sxy / sxx : 0;
        return (my - (slope * mx), slope);
    }
}
