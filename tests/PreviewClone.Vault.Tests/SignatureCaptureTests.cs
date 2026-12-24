using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Vault.Tests.TestSupport;

namespace PreviewClone.Vault.Tests;

/// <summary>End-to-end signature capture: the drawn-stroke path and the camera/image vectorisation pipeline.</summary>
public sealed class SignatureCaptureTests
{
    private static readonly SyntheticSignature Truth = SyntheticSignature.Create();
    private readonly SignatureCapture capture = new(new ManualTimeProvider(Signatures.T0));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PerspectivePhoto_IsRectifiedFlattenedAndVectorisedAccurately()
    {
        var renderer = new PhotoRenderer();
        var photo = renderer.Render(Truth);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await capture.FromImageAsync(photo, new SignatureCaptureOptions("Photo", SignatureSource.Camera), Ct);
        watch.Stop();

        var d = result.Diagnostics;
        var s = result.Signature;
        var iou = OutlineRaster.IoU(s, Truth);
        var relativeBaseline = (s.Baseline - s.Bounds.Top) / s.Bounds.Height;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{watch.ElapsedMilliseconds} ms, IoU {iou:F3}, skew {d.SkewDegrees:F2}, baseline {relativeBaseline:F4} vs {Truth.RelativeBaseline:F4}, segments {d.SegmentCount}, specks {d.RemovedSpecks}, components {d.ComponentCount}, quad {string.Join(" ", d.PaperQuad!)}");
        Assert.True(d.PaperDetected);
        for (var i = 0; i < 4; i++)
        {
            Assert.True(d.PaperQuad![i].DistanceTo(renderer.TrueCorners[i]) < 2.5, $"corner {i}");
        }

        Assert.InRange(d.SkewDegrees, 3, 5);
        Assert.InRange(relativeBaseline - Truth.RelativeBaseline, -0.02, 0.02);
        Assert.True(iou >= 0.85, $"IoU {iou:F3}");
        Assert.True(d.RemovedSpecks > 0);
        Assert.Contains(s.Outlines, o => o.SignedArea() < 0);
        Assert.Equal(SignatureSource.Camera, s.Source);
        Assert.Equal(1, s.Bounds.Height, 9);
        Assert.Equal(VectorSignature.NormalizedBaseline, s.Baseline);
        Assert.Equal(Signatures.T0, s.CreatedAt);
        Assert.Empty(s.Strokes);
    }

    [Fact]
    public async Task CallerSuppliedCorners_OverrideDetection()
    {
        var renderer = new PhotoRenderer { TiltXDegrees = 10, TiltYDegrees = 14, RollDegrees = -4, SkewDegrees = -2.5 };
        var photo = renderer.Render(Truth);

        var result = await capture.FromImageAsync(photo, new SignatureCaptureOptions("Manual", PaperCorners: renderer.TrueCorners), Ct);

        Assert.False(result.Diagnostics.PaperDetected);
        Assert.Equal(renderer.TrueCorners, result.Diagnostics.PaperQuad);
        Assert.InRange(result.Diagnostics.SkewDegrees, -3.5, -1.5);
        Assert.True(OutlineRaster.IoU(result.Signature, Truth) >= 0.85);
    }

    [Fact]
    public async Task FlatScanWithoutPaperEdges_FallsBackToTheFullFrame()
    {
        var renderer = new PhotoRenderer { FlatScan = true, Width = 1000, Height = 711, SkewDegrees = 0, Specks = 0 };
        var scan = renderer.Render(Truth);

        var result = await capture.FromImageAsync(scan, new SignatureCaptureOptions("Scan", SignatureSource.Image), Ct);

        Assert.False(result.Diagnostics.PaperDetected);
        Assert.Equal(new PointD[] { new(0, 0), new(1000, 0), new(1000, 711), new(0, 711) }, result.Diagnostics.PaperQuad);
        Assert.InRange(result.Diagnostics.SkewDegrees, -1, 1);
        Assert.True(OutlineRaster.IoU(result.Signature, Truth) >= 0.8);
    }

    [Fact]
    public async Task BlankPaper_ThrowsInvalidData_AndCancellationIsHonoured()
    {
        var blank = new PhotoRenderer { DrawSignature = false, Specks = 0 }.Render(Truth);
        await Assert.ThrowsAsync<InvalidDataException>(() => capture.FromImageAsync(blank, new SignatureCaptureOptions("None"), Ct));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture.FromImageAsync(blank, new SignatureCaptureOptions("None"), cts.Token));
    }

    [Fact]
    public void FromStrokes_SmoothsNormalisesAndKeepsPressure()
    {
        var strokes = new List<IReadOnlyList<StrokePoint>>();
        for (var s = 0; s < 2; s++)
        {
            var points = new List<StrokePoint>();
            for (var i = 0; i <= 60; i++)
            {
                var t = i / 60.0;
                points.Add(new StrokePoint(100 + (s * 220) + (t * 200), 300 + (40 * Math.Sin(t * Math.PI * 3)), 0.2 + (0.7 * t)));
            }

            strokes.Add(points);
        }

        strokes.Add([new StrokePoint(double.NaN, 1), new StrokePoint(5, 5, 2)]);

        var result = capture.FromStrokes(strokes, " Drawn ");

        var s0 = result.Signature;
        Assert.Equal("Drawn", s0.Name);
        Assert.Equal(SignatureSource.Drawn, s0.Source);
        Assert.Equal(2, s0.Strokes.Count);
        Assert.Empty(s0.Outlines);
        Assert.Equal(1, s0.Bounds.Height, 6);
        Assert.Equal(0, s0.Bounds.X, 6);
        Assert.Equal(VectorSignature.NormalizedBaseline, s0.Baseline);
        Assert.InRange(s0.StrokeWidth, 0.05, 0.07);
        Assert.InRange(s0.Strokes[0].Points[0].Pressure, 0.19, 0.25);
        Assert.InRange(s0.Strokes[0].Points[^1].Pressure, 0.85, 0.91);
        Assert.Equal(Signatures.T0, s0.CreatedAt);
        Assert.Equal(2, result.Diagnostics.ComponentCount);
        Assert.Single(result.Diagnostics.Warnings);
        Assert.Throws<ArgumentException>(() => capture.FromStrokes([[new StrokePoint(double.NaN, 0)]], "x"));
        Assert.Single(capture.FromStrokes([[new StrokePoint(3, 3)]], "Dot").Signature.Strokes);
    }

    [Fact]
    public async Task TransparentPngLikeInput_IsCompositedOverWhite()
    {
        // A straight-alpha image whose background is fully transparent: ink must still be found and the paper ignored.
        const int W = 600, H = 300;
        var pixels = new byte[W * H * 4];
        var coverage = new float[W * H];
        var scale = Truth.InkBounds.Height / 200;
        Truth.Rasterize(coverage, W, H, Matrix2D.CreateScale(scale) * Matrix2D.CreateTranslation(Truth.InkBounds.Left - (40 * scale), Truth.InkBounds.Top - (50 * scale)), scale);
        for (var i = 0; i < coverage.Length; i++)
        {
            pixels[(i * 4) + 3] = (byte)Math.Round(coverage[i] * 255);
        }

        var image = new ImageFrameBuffer(W, H, W * 4, PixelFormatKind.Bgra8Straight, pixels);

        var result = await capture.FromImageAsync(image, new SignatureCaptureOptions("Png"), Ct);

        Assert.False(result.Diagnostics.PaperDetected);
        Assert.True(OutlineRaster.IoU(result.Signature, Truth) >= 0.85);
    }
}
