namespace PreviewClone.Vision.Segmentation;

/// <summary>
/// A full-covariance RGB Gaussian mixture (GrabCut colour model): deterministic k-means++ initialisation and hard-assignment
/// re-learning. Colours are in 0–255 units.
/// </summary>
internal sealed class GaussianMixtureModel
{
    /// <summary>The number of components used by the segmenter (M3-DESIGN §2: 5).</summary>
    public const int DefaultComponents = 5;

    private const double CovarianceRegularization = 0.01;

    private readonly int _k;
    private readonly double[] _weights;
    private readonly double[] _means;    // k × 3
    private readonly double[] _inverse;  // k × 9
    private readonly double[] _logNorm;  // log(weight) − ½·log((2π)³·det)

    private GaussianMixtureModel(int k)
    {
        _k = k;
        _weights = new double[k];
        _means = new double[k * 3];
        _inverse = new double[k * 9];
        _logNorm = new double[k];
    }

    /// <summary>Gets the component count.</summary>
    public int ComponentCount => _k;

    /// <summary>Fits a mixture to samples with k-means++ initialisation (seeded, deterministic) followed by hard assignment.</summary>
    /// <param name="samples">Interleaved RGB samples (count × 3).</param>
    /// <param name="count">The number of samples.</param>
    /// <param name="components">The number of components.</param>
    /// <param name="seed">The random seed.</param>
    /// <returns>The mixture.</returns>
    public static GaussianMixtureModel Fit(float[] samples, int count, int components = DefaultComponents, int seed = 12345)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (count <= 0)
        {
            throw new ArgumentException("At least one sample is required.", nameof(count));
        }

        var k = Math.Max(1, Math.Min(components, count));
        var centers = KMeansPlusPlus(samples, count, k, new Random(seed));
        var assignment = new int[count];
        for (var iteration = 0; iteration < 6; iteration++)
        {
            AssignNearest(samples, count, centers, assignment);
            var sums = new double[k * 3];
            var counts = new int[k];
            for (var n = 0; n < count; n++)
            {
                var c = assignment[n];
                counts[c]++;
                sums[c * 3] += samples[n * 3];
                sums[(c * 3) + 1] += samples[(n * 3) + 1];
                sums[(c * 3) + 2] += samples[(n * 3) + 2];
            }

            for (var c = 0; c < k; c++)
            {
                if (counts[c] > 0)
                {
                    centers[c * 3] = sums[c * 3] / counts[c];
                    centers[(c * 3) + 1] = sums[(c * 3) + 1] / counts[c];
                    centers[(c * 3) + 2] = sums[(c * 3) + 2] / counts[c];
                }
            }
        }

        AssignNearest(samples, count, centers, assignment);
        var model = new GaussianMixtureModel(k);
        model.Learn(samples, assignment, count);
        return model;
    }

    /// <summary>Re-estimates weights, means and covariances from hard component assignments.</summary>
    /// <param name="samples">Interleaved RGB samples.</param>
    /// <param name="assignment">The component of each sample.</param>
    /// <param name="count">The number of samples.</param>
    public void Learn(float[] samples, int[] assignment, int count)
    {
        var sums = new double[_k * 3];
        var products = new double[_k * 9];
        var counts = new int[_k];
        for (var n = 0; n < count; n++)
        {
            var c = assignment[n];
            double r = samples[n * 3], g = samples[(n * 3) + 1], b = samples[(n * 3) + 2];
            counts[c]++;
            sums[c * 3] += r;
            sums[(c * 3) + 1] += g;
            sums[(c * 3) + 2] += b;
            var p = c * 9;
            products[p] += r * r;
            products[p + 1] += r * g;
            products[p + 2] += r * b;
            products[p + 4] += g * g;
            products[p + 5] += g * b;
            products[p + 8] += b * b;
        }

        for (var c = 0; c < _k; c++)
        {
            if (counts[c] == 0)
            {
                _weights[c] = 0;
                _logNorm[c] = double.NegativeInfinity;
                continue;
            }

            double nC = counts[c];
            _weights[c] = nC / count;
            var mr = sums[c * 3] / nC;
            var mg = sums[(c * 3) + 1] / nC;
            var mb = sums[(c * 3) + 2] / nC;
            _means[c * 3] = mr;
            _means[(c * 3) + 1] = mg;
            _means[(c * 3) + 2] = mb;
            var p = c * 9;
            var crr = (products[p] / nC) - (mr * mr) + CovarianceRegularization;
            var crg = (products[p + 1] / nC) - (mr * mg);
            var crb = (products[p + 2] / nC) - (mr * mb);
            var cgg = (products[p + 4] / nC) - (mg * mg) + CovarianceRegularization;
            var cgb = (products[p + 5] / nC) - (mg * mb);
            var cbb = (products[p + 8] / nC) - (mb * mb) + CovarianceRegularization;
            var det = (crr * ((cgg * cbb) - (cgb * cgb))) - (crg * ((crg * cbb) - (cgb * crb))) + (crb * ((crg * cgb) - (cgg * crb)));
            if (det <= 1e-12)
            {
                // Degenerate (e.g. a flat colour): fall back to an isotropic covariance.
                crr = cgg = cbb = Math.Max(1.0, (crr + cgg + cbb) / 3);
                crg = crb = cgb = 0;
                det = crr * cgg * cbb;
            }

            var inv = _inverse.AsSpan(p, 9);
            inv[0] = ((cgg * cbb) - (cgb * cgb)) / det;
            inv[1] = -((crg * cbb) - (cgb * crb)) / det;
            inv[2] = ((crg * cgb) - (cgg * crb)) / det;
            inv[3] = inv[1];
            inv[4] = ((crr * cbb) - (crb * crb)) / det;
            inv[5] = -((crr * cgb) - (crg * crb)) / det;
            inv[6] = inv[2];
            inv[7] = inv[5];
            inv[8] = ((crr * cgg) - (crg * crg)) / det;
            _logNorm[c] = Math.Log(_weights[c]) - (0.5 * (Math.Log(det) + (3 * Math.Log(2 * Math.PI))));
        }
    }

    /// <summary>Returns −log p(colour) under the mixture.</summary>
    /// <param name="r">Red (0–255).</param>
    /// <param name="g">Green (0–255).</param>
    /// <param name="b">Blue (0–255).</param>
    /// <returns>The negative log-likelihood.</returns>
    public double NegativeLogLikelihood(float r, float g, float b)
    {
        Span<double> terms = stackalloc double[_k];
        var max = double.NegativeInfinity;
        for (var c = 0; c < _k; c++)
        {
            terms[c] = ComponentLogDensity(c, r, g, b);
            max = Math.Max(max, terms[c]);
        }

        if (double.IsNegativeInfinity(max))
        {
            return 1e3;
        }

        double sum = 0;
        for (var c = 0; c < _k; c++)
        {
            sum += Math.Exp(terms[c] - max);
        }

        return -(max + Math.Log(sum));
    }

    /// <summary>Returns the most likely component of a colour.</summary>
    /// <param name="r">Red.</param>
    /// <param name="g">Green.</param>
    /// <param name="b">Blue.</param>
    /// <returns>The component index.</returns>
    public int MostLikelyComponent(float r, float g, float b)
    {
        var best = 0;
        var bestValue = double.NegativeInfinity;
        for (var c = 0; c < _k; c++)
        {
            var v = ComponentLogDensity(c, r, g, b);
            if (v > bestValue)
            {
                bestValue = v;
                best = c;
            }
        }

        return best;
    }

    private double ComponentLogDensity(int c, float r, float g, float b)
    {
        if (double.IsNegativeInfinity(_logNorm[c]))
        {
            return double.NegativeInfinity;
        }

        var dr = r - _means[c * 3];
        var dg = g - _means[(c * 3) + 1];
        var db = b - _means[(c * 3) + 2];
        var inv = _inverse.AsSpan(c * 9, 9);
        var m = (dr * ((inv[0] * dr) + (inv[1] * dg) + (inv[2] * db)))
            + (dg * ((inv[3] * dr) + (inv[4] * dg) + (inv[5] * db)))
            + (db * ((inv[6] * dr) + (inv[7] * dg) + (inv[8] * db)));
        return _logNorm[c] - (0.5 * m);
    }

    private static double[] KMeansPlusPlus(float[] samples, int count, int k, Random random)
    {
        var centers = new double[k * 3];
        var first = random.Next(count);
        centers[0] = samples[first * 3];
        centers[1] = samples[(first * 3) + 1];
        centers[2] = samples[(first * 3) + 2];
        var distances = new double[count];
        Array.Fill(distances, double.MaxValue);
        for (var c = 1; c < k; c++)
        {
            double total = 0;
            for (var n = 0; n < count; n++)
            {
                var d = Distance2(samples, n, centers, c - 1);
                if (d < distances[n])
                {
                    distances[n] = d;
                }

                total += distances[n];
            }

            var pick = count - 1;
            if (total > 0)
            {
                var target = random.NextDouble() * total;
                for (var n = 0; n < count; n++)
                {
                    target -= distances[n];
                    if (target <= 0)
                    {
                        pick = n;
                        break;
                    }
                }
            }
            else
            {
                pick = random.Next(count);
            }

            centers[c * 3] = samples[pick * 3];
            centers[(c * 3) + 1] = samples[(pick * 3) + 1];
            centers[(c * 3) + 2] = samples[(pick * 3) + 2];
        }

        return centers;
    }

    private static void AssignNearest(float[] samples, int count, double[] centers, int[] assignment)
    {
        var k = centers.Length / 3;
        for (var n = 0; n < count; n++)
        {
            var best = 0;
            var bestD = double.MaxValue;
            for (var c = 0; c < k; c++)
            {
                var d = Distance2(samples, n, centers, c);
                if (d < bestD)
                {
                    bestD = d;
                    best = c;
                }
            }

            assignment[n] = best;
        }
    }

    private static double Distance2(float[] samples, int n, double[] centers, int c)
    {
        var dr = samples[n * 3] - centers[c * 3];
        var dg = samples[(n * 3) + 1] - centers[(c * 3) + 1];
        var db = samples[(n * 3) + 2] - centers[(c * 3) + 2];
        return (dr * dr) + (dg * dg) + (db * db);
    }
}
