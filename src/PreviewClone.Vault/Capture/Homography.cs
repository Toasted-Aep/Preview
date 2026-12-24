using PreviewClone.Core.Geometry;

namespace PreviewClone.Vault.Capture;

/// <summary>A planar projective transform (3 × 3, row-major, <c>h33</c> normalised to 1 where possible).</summary>
internal readonly struct Homography
{
    private readonly double[] m;

    private Homography(double[] m) => this.m = m;

    /// <summary>Gets the identity.</summary>
    public static Homography Identity => new([1, 0, 0, 0, 1, 0, 0, 0, 1]);

    /// <summary>Gets the matrix element at row <paramref name="r"/>, column <paramref name="c"/>.</summary>
    /// <param name="r">The row.</param>
    /// <param name="c">The column.</param>
    public double this[int r, int c] => m[(r * 3) + c];

    /// <summary>Solves the homography that maps four source points onto four destination points (direct linear transform).</summary>
    /// <param name="source">Four source points.</param>
    /// <param name="destination">Four destination points.</param>
    /// <returns>The homography.</returns>
    /// <exception cref="ArgumentException">The points are degenerate (three collinear).</exception>
    public static Homography FromPoints(IReadOnlyList<PointD> source, IReadOnlyList<PointD> destination)
    {
        if (source.Count != 4 || destination.Count != 4)
        {
            throw new ArgumentException("A homography needs exactly four point pairs.");
        }

        var a = new double[8, 9];
        for (var i = 0; i < 4; i++)
        {
            var (x, y) = (source[i].X, source[i].Y);
            var (u, v) = (destination[i].X, destination[i].Y);
            double[] r0 = [x, y, 1, 0, 0, 0, -u * x, -u * y, u];
            double[] r1 = [0, 0, 0, x, y, 1, -v * x, -v * y, v];
            for (var c = 0; c < 9; c++)
            {
                a[2 * i, c] = r0[c];
                a[(2 * i) + 1, c] = r1[c];
            }
        }

        // Gaussian elimination with partial pivoting on the augmented 8 × 9 system.
        for (var col = 0; col < 8; col++)
        {
            var pivot = col;
            for (var r = col + 1; r < 8; r++)
            {
                if (Math.Abs(a[r, col]) > Math.Abs(a[pivot, col]))
                {
                    pivot = r;
                }
            }

            if (Math.Abs(a[pivot, col]) < 1e-12)
            {
                throw new ArgumentException("The points are degenerate.");
            }

            if (pivot != col)
            {
                for (var c = 0; c < 9; c++)
                {
                    (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
                }
            }

            for (var r = 0; r < 8; r++)
            {
                if (r == col)
                {
                    continue;
                }

                var factor = a[r, col] / a[col, col];
                if (factor == 0)
                {
                    continue;
                }

                for (var c = col; c < 9; c++)
                {
                    a[r, c] -= factor * a[col, c];
                }
            }
        }

        var h = new double[9];
        for (var i = 0; i < 8; i++)
        {
            h[i] = a[i, 8] / a[i, i];
        }

        h[8] = 1;
        return new Homography(h);
    }

    /// <summary>Maps a point.</summary>
    /// <param name="p">The point.</param>
    /// <returns>The mapped point (non-finite at the line at infinity).</returns>
    public PointD Transform(PointD p)
    {
        var w = (m[6] * p.X) + (m[7] * p.Y) + m[8];
        return new PointD(((m[0] * p.X) + (m[1] * p.Y) + m[2]) / w, ((m[3] * p.X) + (m[4] * p.Y) + m[5]) / w);
    }

    /// <summary>Returns the inverse transform.</summary>
    /// <returns>The inverse.</returns>
    /// <exception cref="InvalidOperationException">The matrix is singular.</exception>
    public Homography Invert()
    {
        var (a, b, c, d, e, f, g, h, i) = (m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8]);
        var det = (a * ((e * i) - (f * h))) - (b * ((d * i) - (f * g))) + (c * ((d * h) - (e * g)));
        if (Math.Abs(det) < 1e-18)
        {
            throw new InvalidOperationException("The homography is singular.");
        }

        double[] inv =
        [
            ((e * i) - (f * h)) / det, ((c * h) - (b * i)) / det, ((b * f) - (c * e)) / det,
            ((f * g) - (d * i)) / det, ((a * i) - (c * g)) / det, ((c * d) - (a * f)) / det,
            ((d * h) - (e * g)) / det, ((b * g) - (a * h)) / det, ((a * e) - (b * d)) / det,
        ];
        var s = Math.Abs(inv[8]) > 1e-12 ? inv[8] : 1;
        for (var k = 0; k < 9; k++)
        {
            inv[k] /= s;
        }

        return new Homography(inv);
    }

    /// <summary>
    /// Resamples <paramref name="source"/> into a <paramref name="width"/> × <paramref name="height"/> image: every destination
    /// pixel centre is mapped through this (destination → source) transform and sampled bilinearly.
    /// </summary>
    /// <param name="source">The source image.</param>
    /// <param name="width">The output width.</param>
    /// <param name="height">The output height.</param>
    /// <returns>The warped image.</returns>
    public GrayImage Warp(GrayImage source, int width, int height)
    {
        var result = new GrayImage(width, height);
        var self = this;
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var p = self.Transform(new PointD(x + 0.5, y + 0.5));
                result.Data[(y * width) + x] = p.IsFinite ? source.Sample(p.X, p.Y) : 1f;
            }
        });
        return result;
    }
}
