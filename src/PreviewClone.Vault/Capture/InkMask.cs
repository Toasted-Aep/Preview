namespace PreviewClone.Vault.Capture;

/// <summary>
/// Binarisation stages of the capture pipeline: illumination flattening (division by a large-radius background estimate),
/// Sauvola thresholding (integral images), speck removal and small-hole filling (connected components).
/// </summary>
internal static class InkMask
{
    /// <summary>
    /// Divides the image by a smooth estimate of the paper brightness: the 90th percentile of every block (blocks larger than
    /// the strokes), dilated over 3 × 3 blocks (so blocks covered by ink take their neighbours' paper level), smoothed and
    /// bilinearly interpolated.
    /// </summary>
    /// <param name="image">The rectified gray image.</param>
    /// <returns>The flattened image (paper ≈ 1).</returns>
    public static GrayImage FlattenIllumination(GrayImage image)
    {
        var block = Math.Clamp((int)Math.Round(Math.Min(image.Width, image.Height) / 14.0), 12, 128);
        var gw = Math.Max(1, (int)Math.Ceiling(image.Width / (double)block));
        var gh = Math.Max(1, (int)Math.Ceiling(image.Height / (double)block));
        var grid = new float[gw * gh];
        var histogram = new int[256];
        for (var by = 0; by < gh; by++)
        {
            for (var bx = 0; bx < gw; bx++)
            {
                Array.Clear(histogram);
                var count = 0;
                for (var y = by * block; y < Math.Min(image.Height, (by + 1) * block); y++)
                {
                    for (var x = bx * block; x < Math.Min(image.Width, (bx + 1) * block); x++)
                    {
                        histogram[Math.Clamp((int)(image[x, y] * 255), 0, 255)]++;
                        count++;
                    }
                }

                var target = (int)(count * 0.9);
                var acc = 0;
                var level = 255;
                for (var i = 0; i < 256; i++)
                {
                    acc += histogram[i];
                    if (acc > target)
                    {
                        level = i;
                        break;
                    }
                }

                grid[(by * gw) + bx] = (level + 0.5f) / 255f;
            }
        }

        grid = Filter3x3(grid, gw, gh, max: true);
        grid = Filter3x3(Filter3x3(grid, gw, gh, max: false), gw, gh, max: false);

        var result = new GrayImage(image.Width, image.Height);
        for (var y = 0; y < image.Height; y++)
        {
            var gy = Math.Clamp(((y + 0.5) / block) - 0.5, 0, gh - 1);
            var y0 = (int)gy;
            var y1 = Math.Min(gh - 1, y0 + 1);
            var ty = (float)(gy - y0);
            for (var x = 0; x < image.Width; x++)
            {
                var gx = Math.Clamp(((x + 0.5) / block) - 0.5, 0, gw - 1);
                var x0 = (int)gx;
                var x1 = Math.Min(gw - 1, x0 + 1);
                var tx = (float)(gx - x0);
                var top = grid[(y0 * gw) + x0] + ((grid[(y0 * gw) + x1] - grid[(y0 * gw) + x0]) * tx);
                var bottom = grid[(y1 * gw) + x0] + ((grid[(y1 * gw) + x1] - grid[(y1 * gw) + x0]) * tx);
                var background = Math.Max(0.05f, top + ((bottom - top) * ty));
                result[x, y] = Math.Clamp(image[x, y] / background, 0f, 1f);
            }
        }

        return result;
    }

    /// <summary>
    /// Sauvola binarisation: ink where <c>v &lt; m · (1 + k · (s / R − 1))</c> over a square window (integral images), with a
    /// guard that very light pixels and pixels barely darker than their surroundings are never ink.
    /// </summary>
    /// <param name="image">The flattened image.</param>
    /// <param name="window">The odd window size.</param>
    /// <param name="k">The Sauvola k (0.2–0.5).</param>
    /// <param name="r">The dynamic range of the standard deviation (0.5 for [0, 1] data).</param>
    /// <returns>The ink mask (row-major).</returns>
    public static bool[] Sauvola(GrayImage image, int window, double k = 0.3, double r = 0.5)
    {
        var w = image.Width;
        var h = image.Height;
        var sum = new double[(w + 1) * (h + 1)];
        var sq = new double[(w + 1) * (h + 1)];
        for (var y = 0; y < h; y++)
        {
            double rowSum = 0, rowSq = 0;
            for (var x = 0; x < w; x++)
            {
                double v = image[x, y];
                rowSum += v;
                rowSq += v * v;
                sum[((y + 1) * (w + 1)) + x + 1] = sum[(y * (w + 1)) + x + 1] + rowSum;
                sq[((y + 1) * (w + 1)) + x + 1] = sq[(y * (w + 1)) + x + 1] + rowSq;
            }
        }

        var half = window / 2;
        var mask = new bool[w * h];
        Parallel.For(0, h, y =>
        {
            var y0 = Math.Max(0, y - half);
            var y1 = Math.Min(h, y + half + 1);
            for (var x = 0; x < w; x++)
            {
                var v = image[x, y];
                if (v > 0.85f)
                {
                    continue;
                }

                var x0 = Math.Max(0, x - half);
                var x1 = Math.Min(w, x + half + 1);
                double n = (x1 - x0) * (y1 - y0);
                var s1 = sum[(y1 * (w + 1)) + x1] - sum[(y0 * (w + 1)) + x1] - sum[(y1 * (w + 1)) + x0] + sum[(y0 * (w + 1)) + x0];
                var s2 = sq[(y1 * (w + 1)) + x1] - sq[(y0 * (w + 1)) + x1] - sq[(y1 * (w + 1)) + x0] + sq[(y0 * (w + 1)) + x0];
                var mean = s1 / n;
                var std = Math.Sqrt(Math.Max(0, (s2 / n) - (mean * mean)));
                var threshold = mean * (1 + (k * ((std / r) - 1)));
                mask[(y * w) + x] = v < threshold && mean - v > 0.06;
            }
        });
        return mask;
    }

    /// <summary>
    /// Removes 8-connected ink components smaller than <paramref name="minPixels"/> and fills 4-connected background holes
    /// smaller than <paramref name="minPixels"/> that do not touch the border.
    /// </summary>
    /// <param name="mask">The ink mask (modified in place).</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="minPixels">The speck size.</param>
    /// <param name="kept">The number of ink components kept.</param>
    /// <returns>The number of ink components removed.</returns>
    public static int RemoveSpecks(bool[] mask, int width, int height, int minPixels, out int kept)
    {
        var removed = 0;
        kept = 0;
        var visited = new bool[mask.Length];
        var stack = new Stack<int>();
        var members = new List<int>();
        for (var pass = 0; pass < 2; pass++)
        {
            var ink = pass == 0;
            Array.Clear(visited);
            for (var start = 0; start < mask.Length; start++)
            {
                if (mask[start] != ink || visited[start])
                {
                    continue;
                }

                members.Clear();
                var touchesBorder = false;
                visited[start] = true;
                stack.Push(start);
                while (stack.Count > 0)
                {
                    var p = stack.Pop();
                    members.Add(p);
                    var x = p % width;
                    var y = p / width;
                    touchesBorder |= x == 0 || y == 0 || x == width - 1 || y == height - 1;
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            if ((dx == 0 && dy == 0) || (!ink && dx != 0 && dy != 0))
                            {
                                continue;
                            }

                            var nx = x + dx;
                            var ny = y + dy;
                            if (nx < 0 || ny < 0 || nx >= width || ny >= height)
                            {
                                continue;
                            }

                            var q = (ny * width) + nx;
                            if (mask[q] == ink && !visited[q])
                            {
                                visited[q] = true;
                                stack.Push(q);
                            }
                        }
                    }
                }

                if (ink)
                {
                    if (members.Count < minPixels)
                    {
                        removed++;
                        foreach (var p in members)
                        {
                            mask[p] = false;
                        }
                    }
                    else
                    {
                        kept++;
                    }
                }
                else if (!touchesBorder && members.Count < minPixels)
                {
                    foreach (var p in members)
                    {
                        mask[p] = true;
                    }
                }
            }
        }

        return removed;
    }

    private static float[] Filter3x3(float[] grid, int w, int h, bool max)
    {
        var result = new float[grid.Length];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                float acc = max ? float.MinValue : 0;
                var count = 0;
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var nx = x + dx;
                        var ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h)
                        {
                            continue;
                        }

                        var v = grid[(ny * w) + nx];
                        acc = max ? Math.Max(acc, v) : acc + v;
                        count++;
                    }
                }

                result[(y * w) + x] = max ? acc : acc / count;
            }
        }

        return result;
    }
}
