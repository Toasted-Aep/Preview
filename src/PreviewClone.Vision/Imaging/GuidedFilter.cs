namespace PreviewClone.Vision.Imaging;

/// <summary>
/// Edge-aware matte refinement with the guided filter (He, Sun, Tang 2010) using the image luma as guide, and the "fast
/// guided filter" variant (coefficients computed at a reduced working scale, bilinearly upsampled and applied at full
/// resolution) so 12 MP images need only O(N) work and a few bytes of extra memory per full-resolution pixel.
/// </summary>
internal static class GuidedFilter
{
    /// <summary>The longest side of the working plane the coefficients are computed on.</summary>
    public const int WorkingMaxSide = 1024;

    /// <summary>Default radius at source scale (M3-DESIGN §2: ~8 px).</summary>
    public const int DefaultRadius = 8;

    /// <summary>Default regularisation (M3-DESIGN §2: 1e-3, intensities in [0, 1]).</summary>
    public const float DefaultEpsilon = 1e-3f;

    /// <summary>Runs the guided filter on same-size planes.</summary>
    /// <param name="guide">The guide plane in [0, 1].</param>
    /// <param name="input">The plane to filter in [0, 1].</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="radius">The window radius.</param>
    /// <param name="epsilon">The regularisation.</param>
    /// <returns>The filtered plane (not clamped).</returns>
    public static float[] Filter(float[] guide, float[] input, int width, int height, int radius, float epsilon)
    {
        var (meanA, meanB) = Coefficients(guide, input, width, height, radius, epsilon);
        var q = new float[guide.Length];
        for (var i = 0; i < q.Length; i++)
        {
            q[i] = (meanA[i] * guide[i]) + meanB[i];
        }

        return q;
    }

    /// <summary>
    /// Refines a (possibly low-resolution, possibly binary) mask into a full-resolution alpha matte guided by the full
    /// resolution luma.
    /// </summary>
    /// <param name="guideGray">Full-resolution luma (<paramref name="width"/> × <paramref name="height"/> bytes).</param>
    /// <param name="width">The full width.</param>
    /// <param name="height">The full height.</param>
    /// <param name="mask">The mask plane in [0, 1].</param>
    /// <param name="maskWidth">The mask width.</param>
    /// <param name="maskHeight">The mask height.</param>
    /// <param name="radius">The radius at source scale.</param>
    /// <param name="epsilon">The regularisation.</param>
    /// <returns>The full-resolution alpha bytes.</returns>
    public static byte[] RefineToFullResolution(
        byte[] guideGray,
        int width,
        int height,
        float[] mask,
        int maskWidth,
        int maskHeight,
        int radius = DefaultRadius,
        float epsilon = DefaultEpsilon)
    {
        var (ww, wh) = ImageResampler.FitWithin(width, height, WorkingMaxSide);
        var scale = (double)width / ww;
        var workRadius = Math.Max(1, (int)Math.Round(radius / scale));

        var guideBytes = ImageResampler.ResizeArea(guideGray, width, height, 1, ww, wh);
        var guide = new float[guideBytes.Length];
        for (var i = 0; i < guide.Length; i++)
        {
            guide[i] = guideBytes[i] / 255f;
        }

        var input = ImageResampler.ResizeBilinear(mask, maskWidth, maskHeight, ww, wh);
        var (meanA, meanB) = Coefficients(guide, input, ww, wh, workRadius, epsilon);

        var alpha = new byte[(long)width * height];
        if (ww == width && wh == height)
        {
            for (var i = 0; i < alpha.Length; i++)
            {
                alpha[i] = ToByte((meanA[i] * guide[i]) + meanB[i]);
            }

            return alpha;
        }

        var sx = (double)ww / width;
        var sy = (double)wh / height;
        Parallel.For(0, height, y =>
        {
            var fy = Math.Clamp(((y + 0.5) * sy) - 0.5, 0, wh - 1);
            var y0 = (int)fy;
            var y1 = Math.Min(y0 + 1, wh - 1);
            var ty = (float)(fy - y0);
            var row = (long)y * width;
            for (var x = 0; x < width; x++)
            {
                var fx = Math.Clamp(((x + 0.5) * sx) - 0.5, 0, ww - 1);
                var x0 = (int)fx;
                var x1 = Math.Min(x0 + 1, ww - 1);
                var tx = (float)(fx - x0);
                var a = Lerp2(meanA, ww, x0, x1, y0, y1, tx, ty);
                var b = Lerp2(meanB, ww, x0, x1, y0, y1, tx, ty);
                alpha[row + x] = ToByte((a * (guideGray[row + x] / 255f)) + b);
            }
        });
        return alpha;
    }

    /// <summary>Box mean with a clamped window (normalised by the number of pixels inside the image).</summary>
    /// <param name="src">The plane.</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="radius">The radius.</param>
    /// <returns>The mean plane.</returns>
    public static float[] BoxMean(float[] src, int width, int height, int radius)
    {
        // Separable running sums in double: horizontal pass then vertical pass.
        var tmp = new float[src.Length];
        var dst = new float[src.Length];
        Parallel.For(0, height, y =>
        {
            var row = y * width;
            double sum = 0;
            var count = 0;
            for (var x = 0; x <= Math.Min(radius, width - 1); x++)
            {
                sum += src[row + x];
                count++;
            }

            for (var x = 0; x < width; x++)
            {
                tmp[row + x] = (float)(sum / count);
                var add = x + radius + 1;
                var remove = x - radius;
                if (add < width)
                {
                    sum += src[row + add];
                    count++;
                }

                if (remove >= 0)
                {
                    sum -= src[row + remove];
                    count--;
                }
            }
        });
        Parallel.For(0, width, x =>
        {
            double sum = 0;
            var count = 0;
            for (var y = 0; y <= Math.Min(radius, height - 1); y++)
            {
                sum += tmp[(y * width) + x];
                count++;
            }

            for (var y = 0; y < height; y++)
            {
                dst[(y * width) + x] = (float)(sum / count);
                var add = y + radius + 1;
                var remove = y - radius;
                if (add < height)
                {
                    sum += tmp[(add * width) + x];
                    count++;
                }

                if (remove >= 0)
                {
                    sum -= tmp[(remove * width) + x];
                    count--;
                }
            }
        });
        return dst;
    }

    private static (float[] MeanA, float[] MeanB) Coefficients(float[] guide, float[] input, int width, int height, int radius, float epsilon)
    {
        var n = guide.Length;
        var ii = new float[n];
        var ip = new float[n];
        for (var i = 0; i < n; i++)
        {
            ii[i] = guide[i] * guide[i];
            ip[i] = guide[i] * input[i];
        }

        var meanI = BoxMean(guide, width, height, radius);
        var meanP = BoxMean(input, width, height, radius);
        var corrI = BoxMean(ii, width, height, radius);
        var corrIp = BoxMean(ip, width, height, radius);
        var a = ii;
        var b = ip;
        for (var i = 0; i < n; i++)
        {
            var varI = corrI[i] - (meanI[i] * meanI[i]);
            var covIp = corrIp[i] - (meanI[i] * meanP[i]);
            a[i] = covIp / (varI + epsilon);
            b[i] = meanP[i] - (a[i] * meanI[i]);
        }

        return (BoxMean(a, width, height, radius), BoxMean(b, width, height, radius));
    }

    private static float Lerp2(float[] plane, int stride, int x0, int x1, int y0, int y1, float tx, float ty)
    {
        var top = plane[(y0 * stride) + x0] + ((plane[(y0 * stride) + x1] - plane[(y0 * stride) + x0]) * tx);
        var bottom = plane[(y1 * stride) + x0] + ((plane[(y1 * stride) + x1] - plane[(y1 * stride) + x0]) * tx);
        return top + ((bottom - top) * ty);
    }

    private static byte ToByte(float v) => v >= 1 ? (byte)255 : v > 0 ? (byte)((v * 255) + 0.5f) : (byte)0;
}
