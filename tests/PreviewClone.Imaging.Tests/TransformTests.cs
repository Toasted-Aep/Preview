using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Tests.TestSupport;
using PreviewClone.Imaging.Transforms;

namespace PreviewClone.Imaging.Tests;

public sealed class TransformTests
{
    private readonly ImageTransformService _service = new();

    [Fact]
    public void Crop_CopiesExactPixelsAndClipsToTheImage()
    {
        var source = Fixtures.Gradient(10, 8);

        var cropped = _service.Crop(source, new PixelRect(3, 2, 20, 4));

        Assert.Equal((7, 4), (cropped.Width, cropped.Height));
        for (var y = 0; y < cropped.Height; y++)
        {
            for (var x = 0; x < cropped.Width; x++)
            {
                Assert.Equal(Fixtures.Pixel(source, x + 3, y + 2), Fixtures.Pixel(cropped, x, y));
            }
        }

        Assert.Throws<ArgumentException>(() => _service.Crop(source, new PixelRect(20, 20, 4, 4)));
    }

    [Theory]
    [InlineData(PixelFormatKind.Bgra8Premultiplied)]
    [InlineData(PixelFormatKind.Rgba16Float)]
    [InlineData(PixelFormatKind.Rgba32Float)]
    public void Rotate90_EveryQuarterTurn_MovesPixelsExactly(PixelFormatKind format)
    {
        var source = _service.ConvertFormat(Fixtures.Gradient(5, 3), format);
        source.DpiX = 72;
        source.DpiY = 150;

        for (var turns = 1; turns <= 3; turns++)
        {
            var rotated = _service.Rotate90(source, turns);
            var orientation = turns switch { 1 => ExifOrientation.Rotate90Clockwise, 2 => ExifOrientation.Rotate180, _ => ExifOrientation.Rotate270Clockwise };
            Assert.Equal(orientation.GetNormalizedSize(5, 3), (rotated.Width, rotated.Height));
            for (var y = 0; y < 3; y++)
            {
                for (var x = 0; x < 5; x++)
                {
                    var (dx, dy) = orientation.MapStoredPixel(x, y, 5, 3);
                    Assert.True(source.GetPixel(x, y).SequenceEqual(rotated.GetPixel(dx, dy)), $"turns={turns} ({x},{y})");
                }
            }

            Assert.Equal(turns == 2 ? (72d, 150d) : (150d, 72d), (rotated.DpiX, rotated.DpiY));
        }

        Assert.True(source.ContentEquals(_service.Rotate90(source, 4)));
    }

    [Fact]
    public void Flip_HorizontalAndVertical_MirrorExactly()
    {
        var source = Fixtures.Gradient(4, 3);

        var horizontal = _service.Flip(source, FlipAxis.Horizontal);
        var vertical = _service.Flip(source, FlipAxis.Vertical);

        for (var y = 0; y < 3; y++)
        {
            for (var x = 0; x < 4; x++)
            {
                Assert.Equal(Fixtures.Pixel(source, x, y), Fixtures.Pixel(horizontal, 3 - x, y));
                Assert.Equal(Fixtures.Pixel(source, x, y), Fixtures.Pixel(vertical, x, 2 - y));
            }
        }

        Assert.True(source.ContentEquals(_service.Flip(horizontal, FlipAxis.Horizontal)));
    }

    [Theory]
    [InlineData(ResampleFilter.NearestNeighbor)]
    [InlineData(ResampleFilter.Bilinear)]
    [InlineData(ResampleFilter.Bicubic)]
    [InlineData(ResampleFilter.Lanczos)]
    public void Resize_EveryFilter_HitsTheRequestedSizeAndKeepsFlatColour(ResampleFilter filter)
    {
        var flat = ImageFrameBuffer.CreateFilled(37, 23, 40, 120, 200, 255);

        var down = _service.Resize(flat, 11, 7, filter);
        var up = _service.Resize(flat, 80, 50, filter);

        Assert.Equal((11, 7), (down.Width, down.Height));
        Assert.Equal((80, 50), (up.Width, up.Height));
        foreach (var image in new[] { down, up })
        {
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++)
                {
                    var (b, g, r, a) = Fixtures.Pixel(image, x, y);
                    Assert.InRange(b, 39, 41);
                    Assert.InRange(g, 119, 121);
                    Assert.InRange(r, 199, 201);
                    Assert.Equal(255, a);
                }
            }
        }
    }

    [Fact]
    public void Resize_FloatValuesAboveOne_AreNotClipped()
    {
        var hdr = ImageFrameBuffer.Create(16, 16, PixelFormatKind.Rgba32Float);
        var values = MemoryMarshal.Cast<byte, float>(hdr.Pixels.AsSpan());
        for (var i = 0; i < values.Length; i += 4)
        {
            values[i] = 8f;
            values[i + 1] = 2f;
            values[i + 2] = 0.5f;
            values[i + 3] = 1f;
        }

        foreach (var filter in new[] { ResampleFilter.Bilinear, ResampleFilter.Lanczos })
        {
            var half = _service.ConvertFormat(hdr, PixelFormatKind.Rgba16Float);
            var resized = _service.Resize(half, 5, 9, filter);
            Assert.Equal(PixelFormatKind.Rgba16Float, resized.Format);
            var (r, g, b, a) = Fixtures.PixelLinear(resized, 2, 4);
            Assert.InRange(r, 7.95f, 8.05f);
            Assert.InRange(g, 1.99f, 2.01f);
            Assert.InRange(b, 0.49f, 0.51f);
            Assert.InRange(a, 0.999f, 1.001f);
        }
    }

    [Fact]
    public void ConvertFormat_RoundTripsAndAppliesTheSrgbTransfer()
    {
        var source = ImageFrameBuffer.CreateFilled(2, 2, 128, 128, 128, 255);

        var linear = _service.ConvertFormat(source, PixelFormatKind.Rgba32Float);
        var (r, _, _, a) = Fixtures.PixelLinear(linear, 0, 0);
        Assert.InRange(r, 0.2140f, 0.2180f); // sRGB 128 -> linear 0.2158
        Assert.Equal(1f, a);
        Assert.True(source.ContentEquals(_service.ConvertFormat(linear, PixelFormatKind.Bgra8Premultiplied)));

        var translucent = ImageFrameBuffer.CreateFilled(1, 1, 50, 100, 200, 128, PixelFormatKind.Bgra8Straight);
        var premultiplied = _service.ConvertFormat(translucent, PixelFormatKind.Bgra8Premultiplied);
        Assert.Equal((25, 50, 100, 128), Fixtures.Pixel(premultiplied, 0, 0));
        var back = _service.ConvertFormat(premultiplied, PixelFormatKind.Bgra8Straight);
        var (bb, bg, br, ba) = Fixtures.Pixel(back, 0, 0);
        Assert.InRange(bb, 49, 51);
        Assert.InRange(bg, 99, 101);
        Assert.InRange(br, 199, 201);
        Assert.Equal(128, ba);
    }
}
