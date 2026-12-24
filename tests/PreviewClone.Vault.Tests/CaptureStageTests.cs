using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Vault.Capture;
using PreviewClone.Vault.Tests.TestSupport;

namespace PreviewClone.Vault.Tests;

/// <summary>Unit tests of the individual image-pipeline stages on generated rasters.</summary>
public sealed class CaptureStageTests
{
    [Fact]
    public void Homography_MapsTheFourCorners_AndInvertsExactly()
    {
        PointD[] src = [new(0, 0), new(400, 0), new(400, 300), new(0, 300)];
        PointD[] dst = [new(31.5, 40), new(390, 12), new(420, 333), new(5, 290)];

        var h = Homography.FromPoints(src, dst);
        var inv = h.Invert();

        for (var i = 0; i < 4; i++)
        {
            Assert.True(h.Transform(src[i]).IsNear(dst[i], 1e-6));
        }

        var p = new PointD(123.4, 77.7);
        Assert.True(inv.Transform(h.Transform(p)).IsNear(p, 1e-6));
    }

    [Fact]
    public void AspectRatio_IsRecoveredFromATiltedCameraView()
    {
        var renderer = new PhotoRenderer { TiltXDegrees = 35, TiltYDegrees = -5, RollDegrees = 9, Distance = 1600, Noise = 0, DrawSignature = false, Specks = 0 };
        renderer.Render(SyntheticSignature.Create());
        var naive = (renderer.TrueCorners[0].DistanceTo(renderer.TrueCorners[1]) + renderer.TrueCorners[3].DistanceTo(renderer.TrueCorners[2]))
            / (renderer.TrueCorners[0].DistanceTo(renderer.TrueCorners[3]) + renderer.TrueCorners[1].DistanceTo(renderer.TrueCorners[2]));

        var ratio = PaperDetector.EstimateAspectRatio(renderer.TrueCorners, renderer.Width, renderer.Height);

        Assert.InRange(ratio, 900 / 640.0 * 0.99, 900 / 640.0 * 1.01);
        Assert.True(Math.Abs(naive - (900 / 640.0)) > 0.03, "The view must be tilted enough for the side ratio to be wrong.");
    }

    [Fact]
    public void PaperDetector_FindsTheSheetCornersWithinTwoPixels()
    {
        var renderer = new PhotoRenderer { TiltXDegrees = -12, TiltYDegrees = 15, RollDegrees = -8, DrawSignature = false };
        var gray = GrayImage.FromFrame(renderer.Render(SyntheticSignature.Create()), long.MaxValue, out _);

        var corners = PaperDetector.Detect(gray);

        Assert.NotNull(corners);
        for (var i = 0; i < 4; i++)
        {
            Assert.True(corners[i].DistanceTo(renderer.TrueCorners[i]) < 2, $"corner {i}: {corners[i]} vs {renderer.TrueCorners[i]}");
        }

        Assert.Null(PaperDetector.Detect(new GrayImage(200, 150, Enumerable.Repeat(0.9f, 200 * 150).ToArray())));
    }

    [Fact]
    public void ContourTracer_ReturnsOuterAndHoleBoundariesWithExactAreas()
    {
        const int W = 40, H = 30;
        var mask = new bool[W * H];
        for (var y = 5; y < 25; y++)
        {
            for (var x = 5; x < 35; x++)
            {
                mask[(y * W) + x] = !(x is >= 12 and < 28 && y is >= 10 and < 20);
            }
        }

        mask[(2 * W) + 2] = true;

        var contours = ContourTracer.Trace(mask, W, H);

        Assert.Equal(3, contours.Count);
        var outer = contours.Where(c => !c.IsHole).Select(c => ContourTracer.SignedArea(c.Points)).Order().ToArray();
        var hole = Assert.Single(contours, c => c.IsHole);
        Assert.Equal([1.0, 30.0 * 20], outer);
        Assert.Equal(-16.0 * 10, ContourTracer.SignedArea(hole.Points));
    }

    [Fact]
    public void PotraceFitter_FitsADiskWithinHalfAPixel_AndKeepsOrientation()
    {
        const int W = 120;
        const double R = 40.3;
        var mask = new bool[W * W];
        for (var y = 0; y < W; y++)
        {
            for (var x = 0; x < W; x++)
            {
                mask[(y * W) + x] = Math.Sqrt(Math.Pow(x + 0.5 - 60, 2) + Math.Pow(y + 0.5 - 60, 2)) <= R;
            }
        }

        var contour = Assert.Single(ContourTracer.Trace(mask, W, W));
        var fitted = PotraceFitter.Fit(contour, 0.5);

        var radii = fitted.Flatten(0.01).Select(p => p.DistanceTo(new PointD(60, 60))).ToArray();
        Assert.InRange(radii.Min(), R - 0.6, R);
        Assert.InRange(radii.Max(), R, R + 0.6);
        Assert.True(fitted.SignedArea() > 0);
        Assert.True(fitted.Segments.Count < 40, $"{fitted.Segments.Count} segments");
        Assert.True(PotraceFitter.Fit(contour with { Points = contour.Points.Reverse().ToArray(), IsHole = true }, 0.5).SignedArea() < 0);
    }

    [Fact]
    public void BaselineEstimator_FindsTheTiltedWritingLine_IgnoringTheDescender()
    {
        var truth = SyntheticSignature.Create();
        const int W = 700, H = 420;
        var toFrame = Matrix2D.CreateTranslation(-W / 2.0, -H / 2.0) * Matrix2D.CreateRotation(3) * Matrix2D.CreateTranslation(truth.InkBounds.Center.X, truth.InkBounds.Center.Y);
        var coverage = new float[W * H];
        truth.Rasterize(coverage, W, H, toFrame, 1);

        var fit = BaselineEstimator.Estimate(coverage.Select(c => c >= 0.5f).ToArray(), W, H)!.Value;

        Assert.InRange(fit.AngleDegrees, -3.4, -2.6);
        var expected = toFrame.Invert().Transform(new PointD(truth.InkBounds.Center.X, truth.InkBaselineY));
        Assert.InRange(fit.YAt(expected.X) - expected.Y, -1.5, 1.5);
        Assert.True(fit.Support >= 4);
    }

    [Fact]
    public void FlattenAndSauvola_RecoverInkUnderUnevenLight()
    {
        const int W = 320, H = 200;
        var truth = new bool[W * H];
        var image = new GrayImage(W, H);
        var random = new Random(5);
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var ink = (x % 40 is >= 10 and < 16 && y is > 30 and < 170) || (y % 50 is >= 20 and < 25 && x is > 20 and < 300);
                truth[(y * W) + x] = ink;
                var light = 0.45 + (0.55 * x / W);
                image[x, y] = (float)(((ink ? 0.12 : 0.92) * light) + (0.015 * (random.NextDouble() - 0.5)));
            }
        }

        var mask = InkMask.Sauvola(InkMask.FlattenIllumination(image), 41);

        int tp = 0, fp = 0, fn = 0;
        for (var i = 0; i < mask.Length; i++)
        {
            tp += mask[i] && truth[i] ? 1 : 0;
            fp += mask[i] && !truth[i] ? 1 : 0;
            fn += !mask[i] && truth[i] ? 1 : 0;
        }

        Assert.True(tp / (double)(tp + fp) > 0.97, $"precision {tp / (double)(tp + fp):F3}");
        Assert.True(tp / (double)(tp + fn) > 0.97, $"recall {tp / (double)(tp + fn):F3}");
    }

    [Fact]
    public void RemoveSpecks_DropsSmallComponents_AndFillsPinholes()
    {
        const int W = 50, H = 40;
        var mask = new bool[W * H];
        for (var y = 10; y < 30; y++)
        {
            for (var x = 10; x < 40; x++)
            {
                mask[(y * W) + x] = !(x == 20 && y == 20);
            }
        }

        mask[(2 * W) + 2] = true;
        mask[(2 * W) + 3] = true;
        mask[(35 * W) + 45] = true;

        var removed = InkMask.RemoveSpecks(mask, W, H, 12, out var kept);

        Assert.Equal(2, removed);
        Assert.Equal(1, kept);
        Assert.True(mask[(20 * W) + 20]);
        Assert.False(mask[(2 * W) + 2]);
        Assert.Equal(600, mask.Count(m => m));
    }

    [Fact]
    public void GrayImage_ConvertsEveryPixelFormat_CompositingTransparencyOverWhite()
    {
        var premultiplied = new ImageFrameBuffer(2, 1, 8, PixelFormatKind.Bgra8Premultiplied, [0, 0, 0, 0, 0, 0, 0, 255]);
        var gray8 = new ImageFrameBuffer(2, 1, 2, PixelFormatKind.Gray8, [255, 51]);
        var floats = new byte[32];
        BitConverter.TryWriteBytes(floats.AsSpan(0), 0.2140411f); // linear 0.2140 = sRGB 0.5
        BitConverter.TryWriteBytes(floats.AsSpan(4), 0.2140411f);
        BitConverter.TryWriteBytes(floats.AsSpan(8), 0.2140411f);
        BitConverter.TryWriteBytes(floats.AsSpan(12), 1f);
        var rgba32 = new ImageFrameBuffer(2, 1, 32, PixelFormatKind.Rgba32Float, floats);

        Assert.Equal([1f, 0f], GrayImage.FromFrame(premultiplied, long.MaxValue, out _).Data);
        Assert.Equal(0.2f, GrayImage.FromFrame(gray8, long.MaxValue, out _).Data[1], 3);
        Assert.Equal(0.5f, GrayImage.FromFrame(rgba32, long.MaxValue, out _).Data[0], 2);
        Assert.Equal(1f, GrayImage.FromFrame(rgba32, long.MaxValue, out _).Data[1], 3);
        var reduced = GrayImage.FromFrame(ImageFrameBuffer.CreateFilled(9, 9, 0, 0, 0, 255), 10, out var factor);
        Assert.Equal(3, factor);
        Assert.Equal((3, 3), (reduced.Width, reduced.Height));
    }
}
