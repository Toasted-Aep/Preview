using System.Diagnostics;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Geometry;
using PreviewClone.Vision.Imaging;
using PreviewClone.Vision.Segmentation;
using PreviewClone.Vision.Tests.TestSupport;

namespace PreviewClone.Vision.Tests.Segmentation;

/// <summary>Boykov–Kolmogorov max-flow, guided filter and the CPU fallback segmentation on generated images.</summary>
public sealed class MaxFlowAndSegmentationTests(ITestOutputHelper output)
{
    [Fact]
    public void MaxFlow_ClassicNetwork_FindsKnownFlowAndCut()
    {
        // Source-side capacities as terminal weights: s→0 (10), s→1 (5); 2→t (10), 3→t (5); inner arcs as in CLRS-like net.
        var g = new BoykovKolmogorovMaxFlow(4);
        g.AddTerminalWeights(0, 10, 0);
        g.AddTerminalWeights(1, 5, 0);
        g.AddTerminalWeights(2, 0, 10);
        g.AddTerminalWeights(3, 0, 5);
        g.AddEdge(0, 2, 4, 0);
        g.AddEdge(0, 1, 2, 0);
        g.AddEdge(1, 3, 9, 0);
        g.AddEdge(0, 3, 8, 0);
        g.AddEdge(2, 3, 6, 0);

        // Min cut: s→1 (5) + 0→2 (4) + 0→3 (8) … verified against Edmonds–Karp below.
        Assert.Equal(EdmondsKarp(4, [(0, 10, 0), (1, 5, 0), (2, 0, 10), (3, 0, 5)], [(0, 2, 4, 0), (0, 1, 2, 0), (1, 3, 9, 0), (0, 3, 8, 0), (2, 3, 6, 0)]), g.Solve(TestContext.Current.CancellationToken));
        Assert.True(g.IsSourceSide(0));
    }

    [Fact]
    public void MaxFlow_RandomGraphs_MatchEdmondsKarp()
    {
        var random = new Random(7);
        for (var trial = 0; trial < 40; trial++)
        {
            var n = random.Next(2, 30);
            var terminals = Enumerable.Range(0, n).Select(i => (i, random.Next(0, 20), random.Next(0, 20))).ToArray();
            var edges = new List<(int, int, int, int)>();
            for (var e = 0; e < n * 3; e++)
            {
                int a = random.Next(n), b = random.Next(n);
                if (a != b)
                {
                    edges.Add((a, b, random.Next(0, 15), random.Next(0, 15)));
                }
            }

            var g = new BoykovKolmogorovMaxFlow(n);
            foreach (var (i, s, t) in terminals)
            {
                g.AddTerminalWeights(i, s, t);
            }

            foreach (var (a, b, c, r) in edges)
            {
                g.AddEdge(a, b, c, r);
            }

            var flow = g.Solve(TestContext.Current.CancellationToken);
            Assert.Equal(EdmondsKarp(n, terminals, edges), flow);

            // The reported cut must cost exactly the flow.
            long cut = 0;
            foreach (var (i, s, t) in terminals)
            {
                cut += g.IsSourceSide(i) ? t : s;
            }

            foreach (var (a, b, c, r) in edges)
            {
                if (g.IsSourceSide(a) && !g.IsSourceSide(b))
                {
                    cut += c;
                }
                else if (!g.IsSourceSide(a) && g.IsSourceSide(b))
                {
                    cut += r;
                }
            }

            Assert.Equal(flow, cut);
        }
    }

    [Fact]
    public void GuidedFilter_SharpensASoftMaskAlongTheGuideEdge()
    {
        const int w = 64, h = 32;
        var guide = new float[w * h];
        var mask = new float[w * h];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                guide[(y * w) + x] = x < 32 ? 0.9f : 0.1f;
                mask[(y * w) + x] = Math.Clamp((44 - x) / 24f, 0f, 1f); // soft ramp centred on the guide edge
            }
        }

        var q = GuidedFilter.Filter(guide, mask, w, h, radius: 8, epsilon: 1e-3f);
        var row = 16 * w;
        Assert.True(q[row + 29] > mask[row + 29] + 0.1f, $"inside: {q[row + 29]} vs {mask[row + 29]}");
        Assert.True(q[row + 34] < mask[row + 34] - 0.1f, $"outside: {q[row + 34]} vs {mask[row + 34]}");
    }

    [Fact]
    public void CpuSegmentation_EllipseOnNoisyBackground_ReachesIoU90()
    {
        const int w = 480, h = 360;
        bool Inside(int x, int y) => Math.Pow((x - 240) / 130.0, 2) + Math.Pow((y - 190) / 110.0, 2) <= 1;
        var image = TestImages.Create(w, h, (x, y) => Inside(x, y)
            ? (TestImages.B(200 + TestImages.Noise(x, y, 25)), TestImages.B(60 + TestImages.Noise(y, x, 25)), TestImages.B(50 + TestImages.Noise(x + 3, y, 20)))
            : (TestImages.B(40 + (x / 8) + TestImages.Noise(x, y, 20)), TestImages.B(120 + TestImages.Noise(x, y + 5, 20)), TestImages.B(170 - (y / 6) + TestImages.Noise(y, x + 1, 20))));

        var mask = new GrabCutSegmenter().Extract(image, refine: true, prompt: null, TestContext.Current.CancellationToken);

        var iou = mask.IntersectionOverUnion(TestImages.Mask(w, h, Inside));
        output.WriteLine($"IoU {iou:F4}");
        Assert.Equal(VisionTier.CpuFallback, mask.Tier);
        Assert.True(iou >= 0.9, $"IoU {iou:F3}");
    }

    [Fact]
    public void CpuSegmentation_SubjectCutOffByTheBottomEdge_KeepsItsPixelsAtTheEdge()
    {
        const int w = 480, h = 360;
        bool Inside(int x, int y) => Math.Pow((x - 240) / 130.0, 2) + Math.Pow((y - 300) / 110.0, 2) <= 1;
        var image = TestImages.Create(w, h, (x, y) => Inside(x, y)
            ? (TestImages.B(200 + TestImages.Noise(x, y, 25)), TestImages.B(60 + TestImages.Noise(y, x, 25)), TestImages.B(50 + TestImages.Noise(x + 3, y, 20)))
            : (TestImages.B(40 + (x / 8) + TestImages.Noise(x, y, 20)), TestImages.B(120 + TestImages.Noise(x, y + 5, 20)), TestImages.B(170 - (y / 6) + TestImages.Noise(y, x + 1, 20))));

        var mask = new GrabCutSegmenter().Extract(image, refine: true, prompt: null, TestContext.Current.CancellationToken);

        var iou = mask.IntersectionOverUnion(TestImages.Mask(w, h, Inside));
        output.WriteLine($"IoU {iou:F4}");
        Assert.True(iou >= 0.9, $"IoU {iou:F3}");
        var kept = 0;
        var total = 0;
        for (var y = h - 4; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (Inside(x, y))
                {
                    total++;
                    kept += mask.Alpha[(y * w) + x] >= 128 ? 1 : 0;
                }
            }
        }

        Assert.True(kept >= total * 0.8, $"{kept} of {total} subject pixels kept in the bottom rows");
    }

    [Fact]
    public void CpuSegmentation_RingWithBackdropInside_KeepsTheOpeningTransparent()
    {
        // A mug-handle-like ring: the enclosed opening shows the backdrop and must not be filled as subject.
        const int w = 480, h = 360;
        bool Inside(int x, int y)
        {
            var d = Math.Sqrt(Math.Pow((x - 240) / 1.2, 2) + Math.Pow(y - 180, 2));
            return d is <= 75 and >= 15; // the opening is < 0.5 % of the image (the old clean-up filled such holes)
        }

        var image = TestImages.Create(w, h, (x, y) => Inside(x, y)
            ? (TestImages.B(30 + TestImages.Noise(x, y, 12)), TestImages.B(130 + TestImages.Noise(y, x, 12)), TestImages.B(140 + TestImages.Noise(x + 3, y, 12)))
            : (TestImages.B(228 - (y / 20) + TestImages.Noise(x, y, 6)), TestImages.B(228 - (y / 20) + TestImages.Noise(x, y + 5, 6)), TestImages.B(232 - (y / 20) + TestImages.Noise(y, x + 1, 6))));

        var mask = new GrabCutSegmenter().Extract(image, refine: true, prompt: null, TestContext.Current.CancellationToken);

        var iou = mask.IntersectionOverUnion(TestImages.Mask(w, h, Inside));
        output.WriteLine($"IoU {iou:F4}, opening alpha {mask.Alpha[(180 * w) + 240]}");
        Assert.True(mask.Alpha[(180 * w) + 240] < 128, "The enclosed backdrop was filled as subject.");
        Assert.True(iou >= 0.9, $"IoU {iou:F3}");
    }

    [Fact]
    public void CpuSegmentation_TwoToneSubjectOnGradient_ReachesIoU90()
    {
        const int w = 400, h = 400;
        bool Body(int x, int y) => x is >= 140 and < 260 && y is >= 150 && y < 360;
        bool Head(int x, int y) => Math.Pow(x - 200, 2) + Math.Pow(y - 105, 2) <= 55 * 55;
        bool Inside(int x, int y) => Body(x, y) || Head(x, y);
        var image = TestImages.Create(w, h, (x, y) => Head(x, y)
            ? (TestImages.B(235 + TestImages.Noise(x, y, 12)), TestImages.B(190 + TestImages.Noise(x, y, 12)), TestImages.B(150 + TestImages.Noise(x, y, 12)))
            : Body(x, y)
                ? (TestImages.B(30 + TestImages.Noise(x, y, 15)), TestImages.B(50 + TestImages.Noise(x, y, 15)), TestImages.B(160 + TestImages.Noise(x, y, 15)))
                : (TestImages.B(150 + (y / 5) + TestImages.Noise(x, y, 10)), TestImages.B(170 + (y / 8) + TestImages.Noise(x, y, 10)), TestImages.B(120 + TestImages.Noise(x, y, 10))));

        var mask = new GrabCutSegmenter().Extract(image, refine: true, prompt: null, TestContext.Current.CancellationToken);

        var iou = mask.IntersectionOverUnion(TestImages.Mask(w, h, Inside));
        output.WriteLine($"IoU {iou:F4}");
        Assert.True(iou >= 0.9, $"IoU {iou:F3}");
    }

    [Fact]
    public void CpuSegmentation_PointPrompt_ExtractsOnlyTheClickedObject()
    {
        const int w = 400, h = 240;
        bool Left(int x, int y) => Math.Pow(x - 110, 2) + Math.Pow(y - 120, 2) <= 60 * 60;
        bool Right(int x, int y) => x is >= 240 and < 340 && y is >= 70 and < 170;
        var image = TestImages.Create(w, h, (x, y) => Left(x, y) || Right(x, y)
            ? (TestImages.B(220 + TestImages.Noise(x, y, 15)), TestImages.B(40 + TestImages.Noise(x, y, 15)), TestImages.B(40 + TestImages.Noise(x, y, 15)))
            : (TestImages.B(60 + TestImages.Noise(x, y, 15)), TestImages.B(150 + TestImages.Noise(x, y, 15)), TestImages.B(80 + TestImages.Noise(x, y, 15))));

        var mask = new GrabCutSegmenter().Extract(image, refine: false, ObjectPrompt.FromPoint(new PointD(290, 120)), TestContext.Current.CancellationToken);

        var iou = mask.IntersectionOverUnion(TestImages.Mask(w, h, Right));
        Assert.True(iou >= 0.9, $"IoU {iou:F3}");
        Assert.True(mask[110, 120] < 128, "the other object must not be extracted");
    }

    [Fact]
    public void CpuSegmentation_TwelveMegapixels_StaysWithinTheBudget()
    {
        const int w = 4000, h = 3000;
        bool Inside(int x, int y) => Math.Pow((x - 2000) / 1200.0, 2) + Math.Pow((y - 1600) / 1000.0, 2) <= 1;
        var image = TestImages.Create(w, h, (x, y) => Inside(x, y)
            ? (TestImages.B(210 + TestImages.Noise(x, y, 20)), TestImages.B(80 + TestImages.Noise(x, y, 20)), TestImages.B(40))
            : (TestImages.B(50), TestImages.B(110 + TestImages.Noise(x, y, 20)), TestImages.B(180 + TestImages.Noise(x, y, 20))));
        var segmenter = new GrabCutSegmenter();
        segmenter.Extract(TestImages.Create(64, 64, (_, _) => (1, 2, 3)), true, null, TestContext.Current.CancellationToken); // JIT warm-up

        var sw = Stopwatch.StartNew();
        var mask = segmenter.Extract(image, refine: true, prompt: null, TestContext.Current.CancellationToken);
        sw.Stop();

        output.WriteLine($"12 MP CPU segmentation: {sw.ElapsedMilliseconds} ms");
        Assert.True(mask.IntersectionOverUnion(TestImages.Mask(w, h, Inside)) >= 0.9);
        // Documented budget: < 1.5 s on the dev box when run alone; the assertion leaves headroom for a loaded test run.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(6), $"{sw.ElapsedMilliseconds} ms");
    }

    private static long EdmondsKarp(int n, IReadOnlyList<(int Node, int Source, int Sink)> terminals, IReadOnlyList<(int A, int B, int Cap, int Rev)> edges)
    {
        var size = n + 2;
        int s = n, t = n + 1;
        var cap = new long[size, size];
        foreach (var (node, source, sink) in terminals)
        {
            cap[s, node] += source;
            cap[node, t] += sink;
        }

        foreach (var (a, b, c, r) in edges)
        {
            cap[a, b] += c;
            cap[b, a] += r;
        }

        long flow = 0;
        while (true)
        {
            var parent = Enumerable.Repeat(-1, size).ToArray();
            parent[s] = s;
            var queue = new Queue<int>([s]);
            while (queue.Count > 0 && parent[t] < 0)
            {
                var u = queue.Dequeue();
                for (var v = 0; v < size; v++)
                {
                    if (parent[v] < 0 && cap[u, v] > 0)
                    {
                        parent[v] = u;
                        queue.Enqueue(v);
                    }
                }
            }

            if (parent[t] < 0)
            {
                return flow;
            }

            var bottleneck = long.MaxValue;
            for (var v = t; v != s; v = parent[v])
            {
                bottleneck = Math.Min(bottleneck, cap[parent[v], v]);
            }

            for (var v = t; v != s; v = parent[v])
            {
                cap[parent[v], v] -= bottleneck;
                cap[v, parent[v]] += bottleneck;
            }

            flow += bottleneck;
        }
    }
}
