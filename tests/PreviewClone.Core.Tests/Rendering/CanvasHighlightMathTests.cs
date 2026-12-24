using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.Rendering;

/// <summary>Tests of the CPU reference of dark-aware highlight compositing (<see cref="CanvasHighlightMath"/>, M2).</summary>
public sealed class CanvasHighlightMathTests
{
    private static readonly ColorRgba Olive = new(0x9C, 0x8C, 0x3A, 0xFF);

    [Fact]
    public void SampleOffsets_AreSixteenDistinctColumnsAndRows_InsideThePixel_OffTheHalfGrid()
    {
        var offsets = CanvasHighlightMath.SampleOffsets;

        Assert.Equal(CanvasHighlightMath.SampleCount, offsets.Count);
        Assert.Equal(16, offsets.Select(o => o.X).Distinct().Count());
        Assert.Equal(16, offsets.Select(o => o.Y).Distinct().Count());
        Assert.All(offsets, o =>
        {
            Assert.InRange(o.X, -0.5, 0.5);
            Assert.InRange(o.Y, -0.5, 0.5);
            Assert.NotEqual(0, (o.X * 32) % 2); // odd multiples of 1/32: never on an integer or half-integer boundary
            Assert.NotEqual(0, (o.Y * 32) % 2);
        });
    }

    [Theory]
    [InlineData(0.0, 16)]
    [InlineData(0.3, 11)]
    [InlineData(0.5, 8)]
    [InlineData(0.75, 4)]
    [InlineData(1.0, 0)]
    public void VerticalEdge_IsResolvedToOneSixteenth(double edge, int expectedSamples)
    {
        // A box starting at x = 10 + edge covers pixel 10 from the edge to its right side.
        var quad = QuadD.FromRect(new RectD(10 + edge, 0, 20, 4));

        var samples = BitOperations.PopCount(CanvasHighlightMath.CoverageMask(quad, 10, 1));

        Assert.Equal(expectedSamples, samples);
    }

    [Fact]
    public void IntegerAlignedBox_CoversItsPixelsExactly_AndLeaksIntoNoNeighbour()
    {
        var quads = new[] { QuadD.FromRect(new RectD(2, 3, 4, 5)) };

        for (var y = 0; y < 10; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                var inside = x >= 2 && x < 6 && y >= 3 && y < 8;
                Assert.Equal(inside ? 1.0 : 0.0, CanvasHighlightMath.Coverage(quads, x, y));
            }
        }
    }

    [Fact]
    public void Coverage_IsTheUnionOfTheQuads()
    {
        // Abutting at x = 10.3 and overlapping on [12, 14): the union covers pixels 9..15 completely.
        var quads = new[]
        {
            QuadD.FromRect(new RectD(4, 0, 6.3, 4)),
            QuadD.FromRect(new RectD(10.3, 0, 3.7, 4)),
            QuadD.FromRect(new RectD(12, 0, 4, 4)),
        };

        Assert.Equal(1.0, CanvasHighlightMath.Coverage(quads, 10, 1));
        Assert.Equal(1.0, CanvasHighlightMath.Coverage(quads, 13, 1));
        Assert.Equal(0.0, CanvasHighlightMath.Coverage(quads, 16, 1));
        Assert.Equal(CanvasHighlightMath.FullMask, CanvasHighlightMath.UnionMask(quads, 12, 2));
    }

    [Fact]
    public void CoverageMask_IgnoresWinding_AndRejectsDegenerateOrNonFiniteQuads()
    {
        var clockwise = new QuadD(new PointD(0, 0), new PointD(4, 0), new PointD(4, 4), new PointD(0, 4));
        var counterClockwise = new QuadD(new PointD(0, 0), new PointD(0, 4), new PointD(4, 4), new PointD(4, 0));
        var degenerate = new QuadD(new PointD(0, 0), new PointD(4, 0), new PointD(8, 0), new PointD(2, 0));
        var nan = new QuadD(new PointD(double.NaN, 0), new PointD(4, 0), new PointD(4, 4), new PointD(0, 4));

        Assert.Equal(CanvasHighlightMath.FullMask, CanvasHighlightMath.CoverageMask(clockwise, 1, 1));
        Assert.Equal(CanvasHighlightMath.FullMask, CanvasHighlightMath.CoverageMask(counterClockwise, 1, 1));
        Assert.Equal(0, CanvasHighlightMath.CoverageMask(degenerate, 1, 0));
        Assert.Equal(0, CanvasHighlightMath.CoverageMask(nan, 1, 1));
    }

    [Fact]
    public void RotatedQuad_CoversAboutItsAreaInSamples()
    {
        var quad = QuadD.FromRect(new RectD(10, 10, 20, 8)).Transform(Matrix2D.CreateRotation(33, new PointD(20, 14)));
        var samples = 0;
        for (var y = 0; y < 40; y++)
        {
            for (var x = 0; x < 40; x++)
            {
                samples += BitOperations.PopCount(CanvasHighlightMath.CoverageMask(quad, x, y));
            }
        }

        Assert.Equal(160.0, samples / 16.0, 1.5);
    }

    [Theory]
    [InlineData(0.0, 0.5, 0.5)]
    [InlineData(0.1176, 0.0, 0.1176)]
    [InlineData(0.93, 0.3, 0.951)]
    [InlineData(1.0, 0.7, 1.0)]
    [InlineData(-0.2, 0.4, 0.4)]
    [InlineData(1.5, 0.4, 1.0)]
    public void ScreenEncoded_IsOneMinusTheProductOfComplements(double destination, double source, double expected)
        => Assert.Equal(expected, CanvasHighlightMath.ScreenEncoded(destination, source), 3);

    [Fact]
    public void BlendLinear_ScreensInEncodedSpace_AndKeepsHdrExcess()
    {
        var paper = ColorSpaces.SrgbToLinear(30 / 255.0);
        var expected = ColorSpaces.SrgbToLinear(1 - ((1 - (30 / 255.0)) * (1 - 0.4)));

        Assert.Equal(expected, CanvasHighlightMath.BlendLinear(paper, 0.4), 9);
        Assert.Equal(paper, CanvasHighlightMath.BlendLinear(paper, 0), 9);
        Assert.Equal(1.0, CanvasHighlightMath.BlendLinear(0.3, 1.0), 9);
        Assert.Equal(2.5, CanvasHighlightMath.BlendLinear(2.5, 0.8), 9);
        Assert.True(CanvasHighlightMath.BlendLinear(0.9, 0.6) <= 1.0);
        Assert.True(double.IsNaN(CanvasHighlightMath.BlendLinear(double.NaN, 0.5)));
    }

    [Fact]
    public void Apply_ToBgraThumbnail_ScreensEncodedValuesAndLeavesTheRestAlone()
    {
        var image = ImageFrameBuffer.CreateFilled(12, 8, 30, 30, 30, 255);
        var layer = new CanvasHighlightLayer([QuadD.FromRect(new RectD(2, 2, 4, 4))], Olive) { Opacity = 0.5f };

        CanvasHighlightMath.Apply(image, layer, Matrix2D.Identity);

        var inside = image.GetPixel(3, 3);
        var expectedRed = 255 * (1 - ((1 - (30 / 255.0)) * (1 - (Olive.R / 255.0 * 0.5))));
        Assert.InRange(inside[2], Math.Floor(expectedRed), Math.Ceiling(expectedRed));
        Assert.Equal(255, inside[3]);
        var outside = image.GetPixel(8, 3);
        Assert.Equal(new byte[] { 30, 30, 30, 255 }, outside.ToArray());
    }

    [Fact]
    public void Apply_ToHalfCanvas_MatchesBlendLinear_WithTheTransform()
    {
        var image = ImageFrameBuffer.Create(16, 16, PixelFormatKind.Rgba16Float);
        var paper = (float)ColorSpaces.SrgbToLinear(30 / 255.0);
        for (var y = 0; y < 16; y++)
        {
            var halves = MemoryMarshal.Cast<byte, Half>(image.GetRow(y));
            for (var x = 0; x < 16; x++)
            {
                halves[(x * 4) + 0] = (Half)paper;
                halves[(x * 4) + 1] = (Half)paper;
                halves[(x * 4) + 2] = (Half)paper;
                halves[(x * 4) + 3] = (Half)1f;
            }
        }

        // View DIPs at zoom 2 with a pan of (2, 2) pixels: the DIP box (1, 1)-(4, 4) lands on pixels 4..9.
        var layer = new CanvasHighlightLayer([QuadD.FromRect(new RectD(1, 1, 3, 3))], Olive);
        CanvasHighlightMath.Apply(image, layer, Matrix2D.CreateScale(2) * Matrix2D.CreateTranslation(2, 2));

        double At(int x, int y, int c) => (double)MemoryMarshal.Cast<byte, Half>(image.GetRow(y))[(x * 4) + c];
        Assert.Equal(CanvasHighlightMath.BlendLinear(paper, Olive.R / 255.0), At(5, 5, 0), 3);
        Assert.Equal(CanvasHighlightMath.BlendLinear(paper, Olive.B / 255.0), At(9, 9, 2), 3);
        Assert.Equal(paper, At(3, 5, 0), 3);
        Assert.Equal(paper, At(10, 5, 0), 3);
        Assert.Equal(1.0, At(5, 5, 3), 3);
    }

    [Fact]
    public void Apply_RejectsUnsupportedFormats_AndSkipsInvisibleLayers()
    {
        var gray = ImageFrameBuffer.Create(4, 4, PixelFormatKind.Gray8);
        var layer = new CanvasHighlightLayer([QuadD.FromRect(new RectD(0, 0, 4, 4))], Olive);
        Assert.Throws<ArgumentException>(() => CanvasHighlightMath.Apply(gray, layer, Matrix2D.Identity));

        var image = ImageFrameBuffer.CreateFilled(4, 4, 30, 30, 30, 255);
        var before = image.Pixels.ToArray();
        CanvasHighlightMath.Apply(image, layer with { Opacity = 0f }, Matrix2D.Identity);
        CanvasHighlightMath.Apply(image, layer with { Color = Olive.WithAlpha(0) }, Matrix2D.Identity);
        CanvasHighlightMath.Apply(image, new CanvasHighlightLayer([], Olive), Matrix2D.Identity);
        Assert.Equal(before, image.Pixels);
    }

    /// <summary>
    /// The separable path for axis-aligned rectangles must give exactly the coverage of the per-sample reference, also where
    /// rectangles overlap, abut, leave the image or are rotated by 90 degrees.
    /// </summary>
    [Fact]
    public void Apply_ManyRectangles_MatchesThePerPixelReference()
    {
        var random = new Random(20261222);
        for (var round = 0; round < 40; round++)
        {
            var quads = Enumerable.Range(0, 1 + random.Next(6))
                .Select(_ => QuadD.FromRect(new RectD((random.NextDouble() * 40) - 5, (random.NextDouble() * 30) - 5, random.NextDouble() * 25, random.NextDouble() * 12)))
                .Append(new QuadD(new PointD(4, 2), new PointD(19.3, 6.1), new PointD(17, 14.7), new PointD(3.2, 9)))
                .ToArray();
            var toPixels = (round % 4) switch
            {
                0 => Matrix2D.Identity,
                1 => new Matrix2D(0, 0.71, -0.71, 0, 26, 1.3), // rotated page
                2 => new Matrix2D(0.43, 0, 0, -0.43, 0.21, 17.9), // y-up page points
                _ => Matrix2D.CreateScale(0.37),
            };
            var image = Solid(36, 28, 23, 24, 26);
            var layer = new CanvasHighlightLayer(quads, Olive.WithAlpha(140));

            CanvasHighlightMath.Apply(image, layer, toPixels);

            var mapped = quads.Select(q => q.Transform(toPixels)).ToArray();
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++)
                {
                    var k = layer.EffectiveAlpha * CanvasHighlightMath.Coverage(mapped, x, y);
                    var pixel = image.GetPixel(x, y);
                    Assert.Equal(Byte(CanvasHighlightMath.ScreenEncoded(26 / 255.0, Olive.B / 255.0 * k)), pixel[0]);
                    Assert.Equal(Byte(CanvasHighlightMath.ScreenEncoded(24 / 255.0, Olive.G / 255.0 * k)), pixel[1]);
                    Assert.Equal(Byte(CanvasHighlightMath.ScreenEncoded(23 / 255.0, Olive.R / 255.0 * k)), pixel[2]);
                    Assert.Equal(255, pixel[3]);
                }
            }
        }
    }

    [Fact]
    public void ApplyMultiply_TintsPaper_KeepsBlackInk_AndCountsOverlapsOnce()
    {
        var yellow = new ColorRgba(255, 214, 10, 255);
        var image = Solid(20, 10, 255, 255, 255);
        for (var y = 0; y < 10; y++)
        {
            image.GetPixel(12, y)[..3].Clear(); // a black glyph stem
        }

        var layer = new CanvasHighlightLayer([QuadD.FromRect(new RectD(4, 2, 10, 5)), QuadD.FromRect(new RectD(8, 2, 8, 5))], yellow);
        CanvasHighlightMath.ApplyMultiply(image, layer, Matrix2D.Identity);

        Assert.Equal([10, 214, 255, 255], image.GetPixel(5, 4).ToArray());
        Assert.Equal([10, 214, 255, 255], image.GetPixel(10, 4).ToArray()); // both quads cover it: tinted once
        Assert.Equal([0, 0, 0, 255], image.GetPixel(12, 4).ToArray());
        Assert.Equal([255, 255, 255, 255], image.GetPixel(2, 4).ToArray());
        Assert.Equal([255, 255, 255, 255], image.GetPixel(5, 8).ToArray());
    }

    [Fact]
    public void ApplyMultiply_AlphaAndPartialCoverage_LightenTheTint()
    {
        var image = Solid(4, 4, 200, 200, 200);
        var layer = new CanvasHighlightLayer([QuadD.FromRect(new RectD(0, 0, 1.5, 4))], new ColorRgba(255, 0, 0, 128));

        CanvasHighlightMath.ApplyMultiply(image, layer, Matrix2D.Identity);

        var alpha = 128 / 255.0;
        Assert.Equal(Byte(200 / 255.0 * (1 - alpha)), image.GetPixel(0, 1)[1]);
        Assert.Equal(200, image.GetPixel(0, 1)[2]);
        Assert.Equal(Byte(200 / 255.0 * (1 - (alpha / 2))), image.GetPixel(1, 1)[1]);
        Assert.Equal(200, image.GetPixel(2, 1)[1]);
        Assert.Throws<ArgumentException>(() => CanvasHighlightMath.ApplyMultiply(ImageFrameBuffer.Create(1, 1, PixelFormatKind.Rgba16Float), layer, Matrix2D.Identity));
    }

    private static byte Byte(double value) => (byte)Math.Clamp(Math.Round(value * 255), 0, 255);

    private static ImageFrameBuffer Solid(int width, int height, byte r, byte g, byte b)
    {
        var image = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var pixel = image.GetPixel(x, y);
                (pixel[0], pixel[1], pixel[2], pixel[3]) = (b, g, r, 255);
            }
        }

        return image;
    }

    [Fact]
    public void Layer_EffectiveAlphaAndBounds()
    {
        var layer = new CanvasHighlightLayer([QuadD.FromRect(new RectD(1, 2, 3, 4)), QuadD.FromRect(new RectD(10, 0, 1, 1))], Olive.WithAlpha(128)) { Opacity = 0.5f };

        Assert.Equal(0.5 * 128 / 255.0, layer.EffectiveAlpha, 9);
        Assert.Equal(new RectD(1, 0, 10, 6), layer.GetBounds());
        Assert.True(new CanvasHighlightLayer([], Olive).GetBounds().IsEmpty);
        Assert.Equal(0, (layer with { Opacity = float.NaN }).EffectiveAlpha);
        Assert.Equal(1.0, (layer with { Opacity = 3f, Color = Olive }).EffectiveAlpha);
    }

    [Fact]
    public void Renderers_DoNotSupportHighlightLayers_ByDefault()
    {
        ICanvasRenderer renderer = new MinimalRenderer();

        Assert.False(renderer.SupportsHighlightLayers);
    }

    private sealed class MinimalRenderer : ICanvasRenderer
    {
        public nint SwapChainHandle => 0;

        public CanvasOutputMode OutputMode => CanvasOutputMode.Sdr8;

        public event EventHandler? SwapChainChanged
        {
            add { }
            remove { }
        }

        public void Resize(int pixelWidth, int pixelHeight, float compositionScaleX, float compositionScaleY)
        {
        }

        public void SetBackdropColor(ColorRgba color)
        {
        }

        public void SetScene(CanvasScene scene)
        {
        }

        public void RenderFrame()
        {
        }

        public ImageFrameBuffer ReadbackCanvas() => ImageFrameBuffer.Create(1, 1, PixelFormatKind.Rgba16Float);

        public void Dispose()
        {
        }
    }
}
