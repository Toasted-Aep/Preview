using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Vision.Imaging;

namespace PreviewClone.Vision.Segmentation;

/// <summary>
/// The model-free CPU fallback for foreground/object extraction (M3-DESIGN §2): border-seeded (or prompt-seeded) colour
/// GMMs (5 components each), Boykov–Kolmogorov graph cut on a ≤ 512 px grid with an 8-neighbourhood contrast-sensitive
/// pairwise term, GrabCut-style re-estimation iterations, small-island/hole clean-up and a guided-filter matte at full
/// resolution. Deterministic for a given input.
/// </summary>
/// <remarks>
/// Performance budget (documented, measured by <c>CpuSegmentationTests</c>): a 12 MP photo completes in well under 1.5 s on a
/// current desktop CPU — the graph cut is bounded by the grid size, and the only full-resolution passes are colour
/// conversion, area downscaling and the guided-filter application.
/// </remarks>
internal sealed class GrabCutSegmenter
{
    /// <summary>The longest grid side the graph cut runs on.</summary>
    public const int DefaultMaxGrid = 512;

    /// <summary>The number of GMM/graph-cut iterations.</summary>
    public const int DefaultIterations = 2;

    /// <summary>Trimap value: definite background.</summary>
    public const byte Background = 0;

    /// <summary>Trimap value: probable background.</summary>
    public const byte ProbableBackground = 1;

    /// <summary>Trimap value: probable foreground.</summary>
    public const byte ProbableForeground = 2;

    /// <summary>Trimap value: definite foreground.</summary>
    public const byte Foreground = 3;

    private const double Gamma = 50;
    private const double Scale = 100;
    private const int HardCapacity = 1_000_000;
    private const int MaxSamples = 40_000;

    private readonly int _maxGrid;
    private readonly int _iterations;

    /// <summary>Creates a segmenter.</summary>
    /// <param name="maxGrid">The longest grid side.</param>
    /// <param name="iterations">The GrabCut iteration count.</param>
    public GrabCutSegmenter(int maxGrid = DefaultMaxGrid, int iterations = DefaultIterations)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxGrid, 16);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
        _maxGrid = maxGrid;
        _iterations = iterations;
    }

    /// <summary>Extracts the foreground (or the prompted object) of an image.</summary>
    /// <param name="image">The image.</param>
    /// <param name="refine">Whether to refine the matte with the guided filter at full resolution.</param>
    /// <param name="prompt">Optional object prompt in source pixels (points → definite foreground, box → outside is background).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The alpha mask (tier <see cref="VisionTier.CpuFallback"/>).</returns>
    public AlphaMask Extract(ImageFrameBuffer image, bool refine, ObjectPrompt? prompt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(image);
        var w = image.Width;
        var h = image.Height;
        var rgb = PixelConverter.ToRgb24(image);
        ct.ThrowIfCancellationRequested();
        var (gw, gh) = ImageResampler.FitWithin(w, h, _maxGrid);
        if (Math.Min(gw, gh) < 8)
        {
            return AlphaMask.Filled(w, h, 255, VisionTier.CpuFallback);
        }

        var small = ImageResampler.ResizeArea(rgb, w, h, 3, gw, gh);
        var sx = (double)gw / w;
        var sy = (double)gh / h;
        var gridPoints = prompt?.Points.Select(p => (X: (int)Math.Clamp(p.X * sx, 0, gw - 1), Y: (int)Math.Clamp(p.Y * sy, 0, gh - 1))).ToArray() ?? [];
        RectD? gridBox = prompt?.Box is { } box ? new RectD(box.X * sx, box.Y * sy, box.Width * sx, box.Height * sy).Normalize() : null;
        var trimap = BuildTrimap(gw, gh, gridPoints, gridBox);
        if (gridBox is null)
        {
            RelaxForeignBorderSegments(small, gw, gh, trimap);
        }

        var labels = Segment(small, gw, gh, trimap, ct, out var foregroundEvidence);
        CleanUp(labels, gw, gh, gridPoints, foregroundEvidence);
        ct.ThrowIfCancellationRequested();

        var mask = new float[labels.Length];
        for (var i = 0; i < mask.Length; i++)
        {
            mask[i] = labels[i] ? 1f : 0f;
        }

        byte[] alpha;
        if (refine)
        {
            var gray = new byte[(long)w * h];
            for (long i = 0; i < gray.LongLength; i++)
            {
                gray[i] = (byte)(((rgb[i * 3] * 77) + (rgb[(i * 3) + 1] * 150) + (rgb[(i * 3) + 2] * 29) + 128) >> 8);
            }

            alpha = GuidedFilter.RefineToFullResolution(gray, w, h, mask, gw, gh);
        }
        else
        {
            alpha = ImageResampler.ToBytes(ImageResampler.ResizeBilinear(mask, gw, gh, w, h));
        }

        return new AlphaMask(w, h, alpha, VisionTier.CpuFallback);
    }

    /// <summary>Builds the initial trimap: a border band (or everything outside the box) is background, prompt points are
    /// definite foreground, the rest is probable foreground.</summary>
    /// <param name="w">The grid width.</param>
    /// <param name="h">The grid height.</param>
    /// <param name="points">Prompt points in grid coordinates.</param>
    /// <param name="box">Optional prompt box in grid coordinates.</param>
    /// <returns>The trimap.</returns>
    public static byte[] BuildTrimap(int w, int h, IReadOnlyList<(int X, int Y)> points, RectD? box)
    {
        var trimap = new byte[w * h];
        var band = Math.Max(2, (int)Math.Round(Math.Min(w, h) * 0.015));
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var border = x < band || y < band || x >= w - band || y >= h - band;
                var outside = box is { } b && (x + 0.5 < b.Left || x + 0.5 > b.Right || y + 0.5 < b.Top || y + 0.5 > b.Bottom);
                trimap[(y * w) + x] = border || outside ? Background : ProbableForeground;
            }
        }

        var radius = Math.Max(2, (int)Math.Round(Math.Min(w, h) * 0.02));
        foreach (var (px, py) in points)
        {
            for (var y = Math.Max(0, py - radius); y <= Math.Min(h - 1, py + radius); y++)
            {
                for (var x = Math.Max(0, px - radius); x <= Math.Min(w - 1, px + radius); x++)
                {
                    if (((x - px) * (x - px)) + ((y - py) * (y - py)) <= radius * radius)
                    {
                        trimap[(y * w) + x] = Foreground;
                    }
                }
            }
        }

        return trimap;
    }

    /// <summary>
    /// A subject cut off by the frame (shoulders, a product on the bottom edge) crosses the border band. The band is split into
    /// eight segments per side; a segment whose mean colour is far from at least half of the other segments is downgraded from hard
    /// <see cref="Background"/> to <see cref="ProbableBackground"/>, so the cut can keep the subject up to the edge and the
    /// background model is not forced to learn the subject's colours there. Nothing changes when more than half of the segments
    /// look foreign (there is no consistent backdrop to compare with).
    /// </summary>
    /// <param name="rgb">Interleaved RGB (w × h × 3).</param>
    /// <param name="w">The grid width.</param>
    /// <param name="h">The grid height.</param>
    /// <param name="trimap">The trimap from <see cref="BuildTrimap"/>, updated in place.</param>
    /// <returns>The number of segments downgraded.</returns>
    public static int RelaxForeignBorderSegments(byte[] rgb, int w, int h, byte[] trimap)
    {
        ArgumentNullException.ThrowIfNull(rgb);
        ArgumentNullException.ThrowIfNull(trimap);
        const int PerSide = 8;
        const double MinDistance = 60; // RGB units: gradients and vignetting across a backdrop stay below this
        var band = Math.Max(2, (int)Math.Round(Math.Min(w, h) * 0.015));
        var segments = new List<(int X0, int Y0, int X1, int Y1)>(PerSide * 4);
        for (var k = 0; k < PerSide; k++)
        {
            int a0 = k * w / PerSide, a1 = (k + 1) * w / PerSide, b0 = k * h / PerSide, b1 = (k + 1) * h / PerSide;
            segments.Add((a0, 0, a1, band));
            segments.Add((a0, h - band, a1, h));
            segments.Add((0, b0, band, b1));
            segments.Add((w - band, b0, w, b1));
        }

        var means = new (double R, double G, double B)[segments.Count];
        for (var s = 0; s < segments.Count; s++)
        {
            var (x0, y0, x1, y1) = segments[s];
            double r = 0, g = 0, b = 0;
            var count = 0;
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var i = ((y * w) + x) * 3;
                    r += rgb[i];
                    g += rgb[i + 1];
                    b += rgb[i + 2];
                    count++;
                }
            }

            means[s] = count == 0 ? (0, 0, 0) : (r / count, g / count, b / count);
        }

        static double Median(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
        }

        // Distance of each segment to its (n/2)-th nearest segment: small for backdrop segments (half of the border looks alike,
        // even along a gradient), large for the few segments a subject crosses.
        static double Distance((double R, double G, double B) a, (double R, double G, double B) b)
            => Math.Sqrt(((a.R - b.R) * (a.R - b.R)) + ((a.G - b.G) * (a.G - b.G)) + ((a.B - b.B) * (a.B - b.B)));
        var distances = new double[segments.Count];
        for (var s = 0; s < segments.Count; s++)
        {
            var others = Enumerable.Range(0, segments.Count).Where(t => t != s).Select(t => Distance(means[s], means[t])).OrderBy(d => d).ToArray();
            distances[s] = others[(segments.Count / 2) - 1];
        }

        var threshold = Math.Max(MinDistance, 3 * Median(distances));
        var foreign = Enumerable.Range(0, segments.Count).Where(s => distances[s] > threshold).ToArray();
        if (foreign.Length == 0 || foreign.Length * 2 > segments.Count)
        {
            return 0;
        }

        foreach (var s in foreign)
        {
            var (x0, y0, x1, y1) = segments[s];
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    if (trimap[(y * w) + x] == Background)
                    {
                        trimap[(y * w) + x] = ProbableBackground;
                    }
                }
            }
        }

        return foreign.Length;
    }

    /// <summary>Runs the GrabCut iterations on a small RGB grid.</summary>
    /// <param name="rgb">Interleaved RGB (w × h × 3).</param>
    /// <param name="w">The width.</param>
    /// <param name="h">The height.</param>
    /// <param name="trimap">The trimap.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Foreground labels.</returns>
    public bool[] Segment(byte[] rgb, int w, int h, byte[] trimap, CancellationToken ct) => Segment(rgb, w, h, trimap, ct, out _);

    /// <summary>Runs the GrabCut iterations and also returns the per-pixel colour evidence of the last iteration.</summary>
    /// <param name="rgb">Interleaved RGB (w × h × 3).</param>
    /// <param name="w">The width.</param>
    /// <param name="h">The height.</param>
    /// <param name="trimap">The trimap.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="foregroundEvidence">
    /// Per pixel <c>D_bg − D_fg</c> of the final colour models (positive: the colour looks like the subject), or
    /// <see langword="null"/> when no models could be learned.
    /// </param>
    /// <returns>Foreground labels.</returns>
    public bool[] Segment(byte[] rgb, int w, int h, byte[] trimap, CancellationToken ct, out double[]? foregroundEvidence)
    {
        foregroundEvidence = null;
        var n = w * h;
        var colors = new float[n * 3];
        for (var i = 0; i < colors.Length; i++)
        {
            colors[i] = rgb[i];
        }

        var labels = new bool[n];
        var anyForeground = false;
        var anyBackground = false;
        for (var i = 0; i < n; i++)
        {
            labels[i] = trimap[i] >= ProbableForeground;
            anyForeground |= labels[i];
            anyBackground |= !labels[i];
        }

        if (!anyForeground || !anyBackground)
        {
            return labels;
        }

        var evidence = new double[n];
        SeedForegroundByContrast(colors, trimap, labels);
        var (right, down, downRight, downLeft) = PairwiseWeights(colors, w, h);
        GaussianMixtureModel? fg = null, bg = null;
        var dataFg = new double[n];
        var dataBg = new double[n];
        for (var iteration = 0; iteration < _iterations; iteration++)
        {
            ct.ThrowIfCancellationRequested();
            fg = LearnModel(fg, colors, labels, wantForeground: true);
            bg = LearnModel(bg, colors, labels, wantForeground: false);
            if (fg is null || bg is null)
            {
                break;
            }

            var fgModel = fg;
            var bgModel = bg;
            Parallel.For(0, n, i =>
            {
                if (trimap[i] is ProbableBackground or ProbableForeground)
                {
                    float r = colors[i * 3], g = colors[(i * 3) + 1], b = colors[(i * 3) + 2];
                    dataFg[i] = Math.Min(200, fgModel.NegativeLogLikelihood(r, g, b));
                    dataBg[i] = Math.Min(200, bgModel.NegativeLogLikelihood(r, g, b));
                    evidence[i] = dataBg[i] - dataFg[i];
                }
                else
                {
                    evidence[i] = trimap[i] == Foreground ? 200 : -200;
                }
            });
            foregroundEvidence = evidence;

            var graph = new BoykovKolmogorovMaxFlow(n);
            for (var i = 0; i < n; i++)
            {
                switch (trimap[i])
                {
                    case Background:
                        graph.AddTerminalWeights(i, 0, HardCapacity);
                        break;
                    case Foreground:
                        graph.AddTerminalWeights(i, HardCapacity, 0);
                        break;
                    default:
                        // Source side = foreground: cutting source→p (p becomes background) costs D_bg(p).
                        graph.AddTerminalWeights(i, ToCapacity(dataBg[i]), ToCapacity(dataFg[i]));
                        break;
                }
            }

            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var i = (y * w) + x;
                    if (x + 1 < w)
                    {
                        AddPair(graph, i, i + 1, right[i]);
                    }

                    if (y + 1 < h)
                    {
                        AddPair(graph, i, i + w, down[i]);
                        if (x + 1 < w)
                        {
                            AddPair(graph, i, i + w + 1, downRight[i]);
                        }

                        if (x > 0)
                        {
                            AddPair(graph, i, i + w - 1, downLeft[i]);
                        }
                    }
                }
            }

            graph.Solve(ct);
            for (var i = 0; i < n; i++)
            {
                labels[i] = trimap[i] switch
                {
                    Background => false,
                    Foreground => true,
                    _ => graph.IsSourceSide(i),
                };
            }
        }

        return labels;
    }

    /// <summary>
    /// Initialises the foreground model from the pixels that do <em>not</em> look like the known background. Classic GrabCut
    /// starts with every unknown pixel as foreground, so with a border seed the first foreground model is mostly backdrop:
    /// both data terms are then nearly equal on the backdrop, the max-flow needs many augmentations, enclosed backdrop regions
    /// (a mug handle's opening) stay foreground and two iterations do not recover. Here a background model is learned from the
    /// definite background, and unknown pixels whose colour is as likely as typical background pixels (≤ the 98th percentile
    /// of their negative log-likelihood) start as background. Nothing changes when that would leave (almost) no foreground.
    /// </summary>
    private static void SeedForegroundByContrast(float[] colors, byte[] trimap, bool[] labels)
    {
        var n = labels.Length;
        var known = new bool[n];
        var knownCount = 0;
        for (var i = 0; i < n; i++)
        {
            known[i] = trimap[i] == Background;
            knownCount += known[i] ? 1 : 0;
        }

        if (knownCount < 16 || LearnModel(null, colors, known, wantForeground: true) is not { } background)
        {
            return;
        }

        var nll = new double[n];
        Parallel.For(0, n, i => nll[i] = background.NegativeLogLikelihood(colors[i * 3], colors[(i * 3) + 1], colors[(i * 3) + 2]));
        var reference = new List<double>(knownCount);
        for (var i = 0; i < n; i++)
        {
            if (known[i])
            {
                reference.Add(nll[i]);
            }
        }

        reference.Sort();
        var threshold = reference[(int)Math.Min(reference.Count - 1, Math.Round(reference.Count * 0.98))];
        var seeded = new bool[n];
        var foreground = 0;
        for (var i = 0; i < n; i++)
        {
            seeded[i] = trimap[i] == Foreground || (trimap[i] == ProbableForeground && nll[i] > threshold);
            foreground += seeded[i] ? 1 : 0;
        }

        if (foreground >= Math.Max(16, n / 500))
        {
            Array.Copy(seeded, labels, n);
        }
    }

    private static void AddPair(BoykovKolmogorovMaxFlow graph, int a, int b, float weight)
    {
        var cap = ToCapacity(weight);
        if (cap > 0)
        {
            graph.AddEdge(a, b, cap, cap);
        }
    }

    private static int ToCapacity(double value) => (int)Math.Round(Math.Max(0, value) * Scale);

    private static (float[] Right, float[] Down, float[] DownRight, float[] DownLeft) PairwiseWeights(float[] colors, int w, int h)
    {
        double sum = 0;
        long count = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w) + x;
                if (x + 1 < w)
                {
                    sum += Diff2(colors, i, i + 1);
                    count++;
                }

                if (y + 1 < h)
                {
                    sum += Diff2(colors, i, i + w);
                    count++;
                    if (x + 1 < w)
                    {
                        sum += Diff2(colors, i, i + w + 1);
                        count++;
                    }

                    if (x > 0)
                    {
                        sum += Diff2(colors, i, i + w - 1);
                        count++;
                    }
                }
            }
        }

        var beta = sum > 0 ? 1.0 / (2 * sum / count) : 0;
        var n = w * h;
        var right = new float[n];
        var down = new float[n];
        var downRight = new float[n];
        var downLeft = new float[n];
        var diagonal = Gamma / Math.Sqrt(2);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w) + x;
                if (x + 1 < w)
                {
                    right[i] = (float)(Gamma * Math.Exp(-beta * Diff2(colors, i, i + 1)));
                }

                if (y + 1 < h)
                {
                    down[i] = (float)(Gamma * Math.Exp(-beta * Diff2(colors, i, i + w)));
                    if (x + 1 < w)
                    {
                        downRight[i] = (float)(diagonal * Math.Exp(-beta * Diff2(colors, i, i + w + 1)));
                    }

                    if (x > 0)
                    {
                        downLeft[i] = (float)(diagonal * Math.Exp(-beta * Diff2(colors, i, i + w - 1)));
                    }
                }
            }
        }

        return (right, down, downRight, downLeft);
    }

    private static double Diff2(float[] c, int a, int b)
    {
        var dr = c[a * 3] - c[b * 3];
        var dg = c[(a * 3) + 1] - c[(b * 3) + 1];
        var db = c[(a * 3) + 2] - c[(b * 3) + 2];
        return (dr * dr) + (dg * dg) + (db * db);
    }

    private static GaussianMixtureModel? LearnModel(GaussianMixtureModel? existing, float[] colors, bool[] labels, bool wantForeground)
    {
        var total = 0;
        foreach (var l in labels)
        {
            if (l == wantForeground)
            {
                total++;
            }
        }

        if (total == 0)
        {
            return null;
        }

        var stride = Math.Max(1, total / MaxSamples);
        var samples = new float[((total / stride) + 1) * 3];
        var count = 0;
        var seen = 0;
        for (var i = 0; i < labels.Length; i++)
        {
            if (labels[i] != wantForeground)
            {
                continue;
            }

            if (seen++ % stride == 0)
            {
                samples[count * 3] = colors[i * 3];
                samples[(count * 3) + 1] = colors[(i * 3) + 1];
                samples[(count * 3) + 2] = colors[(i * 3) + 2];
                count++;
            }
        }

        if (existing is null)
        {
            return GaussianMixtureModel.Fit(samples, count);
        }

        var assignment = new int[count];
        for (var s = 0; s < count; s++)
        {
            assignment[s] = existing.MostLikelyComponent(samples[s * 3], samples[(s * 3) + 1], samples[(s * 3) + 2]);
        }

        existing.Learn(samples, assignment, count);
        return existing;
    }

    /// <summary>
    /// Removes foreground islands (keeping those under a prompt point, or ≥ 1 % of the largest) and fills small enclosed holes —
    /// but only holes whose colour looks like the subject (noise, specular highlights). A hole whose colour matches the
    /// background (the opening of a mug handle, the gap between an arm and a body) stays transparent.
    /// </summary>
    private static void CleanUp(bool[] labels, int w, int h, IReadOnlyList<(int X, int Y)> points, double[]? evidence)
    {
        var (component, sizes) = Label(labels, w, h, foreground: true);
        if (sizes.Count == 0)
        {
            return;
        }

        var keep = new bool[sizes.Count];
        var anyPointHit = false;
        foreach (var (px, py) in points)
        {
            var c = component[(py * w) + px];
            if (c >= 0)
            {
                keep[c] = true;
                anyPointHit = true;
            }
        }

        if (!anyPointHit)
        {
            var largest = sizes.Max();
            for (var c = 0; c < sizes.Count; c++)
            {
                keep[c] = sizes[c] >= Math.Max(4, largest / 100);
            }
        }

        for (var i = 0; i < labels.Length; i++)
        {
            if (labels[i] && !keep[component[i]])
            {
                labels[i] = false;
            }
        }

        // Fill background holes that do not touch the border and are small (< 0.5 % of the grid).
        var (holes, holeSizes) = Label(labels, w, h, foreground: false);
        var touchesBorder = new bool[holeSizes.Count];
        for (var x = 0; x < w; x++)
        {
            Mark(holes[x]);
            Mark(holes[((h - 1) * w) + x]);
        }

        for (var y = 0; y < h; y++)
        {
            Mark(holes[y * w]);
            Mark(holes[(y * w) + w - 1]);
        }

        var maxHole = Math.Max(1, labels.Length / 200);
        var tinyHole = Math.Max(4, labels.Length / 20000);
        var holeEvidence = new double[holeSizes.Count];
        if (evidence is not null)
        {
            for (var i = 0; i < labels.Length; i++)
            {
                if (holes[i] >= 0)
                {
                    holeEvidence[holes[i]] += evidence[i];
                }
            }
        }

        for (var i = 0; i < labels.Length; i++)
        {
            var c = holes[i];
            if (c >= 0 && !touchesBorder[c] && holeSizes[c] <= maxHole
                && (evidence is null || holeSizes[c] <= tinyHole || holeEvidence[c] > 0))
            {
                labels[i] = true;
            }
        }

        void Mark(int c)
        {
            if (c >= 0)
            {
                touchesBorder[c] = true;
            }
        }
    }

    private static (int[] Component, List<int> Sizes) Label(bool[] labels, int w, int h, bool foreground)
    {
        var component = new int[labels.Length];
        Array.Fill(component, -1);
        var sizes = new List<int>();
        var stack = new Stack<int>();
        for (var start = 0; start < labels.Length; start++)
        {
            if (labels[start] != foreground || component[start] >= 0)
            {
                continue;
            }

            var id = sizes.Count;
            var size = 0;
            component[start] = id;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var p = stack.Pop();
                size++;
                int px = p % w, py = p / w;
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        // Foreground: 8-connected; background (holes): 4-connected.
                        if ((dx == 0 && dy == 0) || (!foreground && dx != 0 && dy != 0))
                        {
                            continue;
                        }

                        int nx = px + dx, ny = py + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h)
                        {
                            continue;
                        }

                        var q = (ny * w) + nx;
                        if (labels[q] == foreground && component[q] < 0)
                        {
                            component[q] = id;
                            stack.Push(q);
                        }
                    }
                }
            }

            sizes.Add(size);
        }

        return (component, sizes);
    }
}
