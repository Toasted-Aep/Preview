using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Rendering.Tests;

/// <summary>Fixtures and comparisons for the Milestone 2 colour pipeline tests (CPU references from PreviewClone.Core.Color).</summary>
internal static class ColorTestSupport
{
    /// <summary>A deterministic opaque straight-alpha BGRA8 image with saturated, pastel, dark and neutral colours.</summary>
    public static ImageFrameBuffer Palette(int width, int height, int seed = 7, PixelFormatKind format = PixelFormatKind.Bgra8Straight, bool randomAlpha = false)
    {
        var random = new Random(seed);
        var image = ImageFrameBuffer.Create(width, height, format);
        for (var y = 0; y < height; y++)
        {
            var row = image.GetRow(y);
            for (var x = 0; x < width; x++)
            {
                var a = randomAlpha ? (byte)random.Next(0, 256) : (byte)255;
                var (r, g, b) = ((x + y) % 5) switch
                {
                    0 => ((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)),
                    1 => ((byte)255, (byte)255, (byte)255),
                    2 => ((byte)random.Next(200, 256), (byte)random.Next(0, 60), (byte)random.Next(0, 256)),
                    3 => ((byte)random.Next(0, 40), (byte)random.Next(0, 40), (byte)random.Next(0, 40)),
                    _ => ((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)),
                };
                if (format == PixelFormatKind.Bgra8Premultiplied)
                {
                    (r, g, b) = ((byte)((r * a + 127) / 255), (byte)((g * a + 127) / 255), (byte)((b * a + 127) / 255));
                }

                row[(x * 4) + 0] = b;
                row[(x * 4) + 1] = g;
                row[(x * 4) + 2] = r;
                row[(x * 4) + 3] = a;
            }
        }

        return image;
    }

    /// <summary>A deterministic premultiplied FP16 image with values in [0, maxValue] (opaque unless <paramref name="randomAlpha"/>).</summary>
    public static ImageFrameBuffer HalfImage(int width, int height, float maxValue, int seed = 11, bool randomAlpha = false)
    {
        var random = new Random(seed);
        var image = ImageFrameBuffer.Create(width, height, PixelFormatKind.Rgba16Float);
        for (var y = 0; y < height; y++)
        {
            var halves = MemoryMarshal.Cast<byte, Half>(image.GetRow(y));
            for (var x = 0; x < width; x++)
            {
                var a = randomAlpha ? (float)random.NextDouble() : 1f;
                for (var c = 0; c < 3; c++)
                {
                    halves[(x * 4) + c] = (Half)((float)random.NextDouble() * maxValue * a);
                }

                halves[(x * 4) + 3] = (Half)a;
            }
        }

        return image;
    }

    /// <summary>A deterministic Gray8 image (photo mask or gain map).</summary>
    public static ImageFrameBuffer Gray(int width, int height, Func<int, int, byte> value)
    {
        var image = ImageFrameBuffer.Create(width, height, PixelFormatKind.Gray8);
        for (var y = 0; y < height; y++)
        {
            var row = image.GetRow(y);
            for (var x = 0; x < width; x++)
            {
                row[x] = value(x, y);
            }
        }

        return image;
    }

    /// <summary>Reads a straight-alpha BGRA8 pixel as linear RGB through Core's LUT (the CPU reference decode).</summary>
    public static LinearRgb LinearAt(ImageFrameBuffer bgra, int x, int y)
    {
        var p = bgra.GetPixel(x, y);
        return ColorSpaces.ToLinear(new ColorRgba(p[2], p[1], p[0], p[3]));
    }

    /// <summary>Reads a premultiplied FP16 pixel (RGBA).</summary>
    public static (double R, double G, double B, double A) HalfAt(ImageFrameBuffer image, int x, int y)
    {
        Assert.Equal(PixelFormatKind.Rgba16Float, image.Format);
        var h = MemoryMarshal.Cast<byte, Half>(image.GetPixel(x, y));
        return ((double)h[0], (double)h[1], (double)h[2], (double)h[3]);
    }

    /// <summary>Asserts that a premultiplied FP16 pixel equals the expected premultiplied colour within an FP16-relative tolerance.</summary>
    public static void AssertHalf(ImageFrameBuffer image, int x, int y, LinearRgb expectedPremultiplied, double expectedAlpha = 1.0, double tolerance = 3e-3, string? context = null)
    {
        var (r, g, b, a) = HalfAt(image, x, y);
        static bool Near(double actual, double expected, double tol) => Math.Abs(actual - expected) <= tol * (1.0 + Math.Abs(expected));
        var ok = Near(r, expectedPremultiplied.R, tolerance) && Near(g, expectedPremultiplied.G, tolerance)
                 && Near(b, expectedPremultiplied.B, tolerance) && Near(a, expectedAlpha, tolerance);
        Assert.True(ok, $"{context} pixel ({x},{y}) is ({r:F5}, {g:F5}, {b:F5}, {a:F5}), expected ({expectedPremultiplied.R:F5}, {expectedPremultiplied.G:F5}, {expectedPremultiplied.B:F5}, {expectedAlpha:F5}) ±{tolerance} rel.");
    }

    /// <summary>Asserts that two premultiplied FP16 images are equal within an FP16-relative tolerance.</summary>
    public static void AssertHalfImagesEqual(ImageFrameBuffer expected, ImageFrameBuffer actual, double tolerance = 3e-3, string? context = null)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        for (var y = 0; y < expected.Height; y++)
        {
            for (var x = 0; x < expected.Width; x++)
            {
                var (r, g, b, a) = HalfAt(expected, x, y);
                AssertHalf(actual, x, y, new LinearRgb(r, g, b), a, tolerance, context);
            }
        }
    }

    /// <summary>Renders one tile layer 1:1 onto a canvas of the tile's size and reads the canvas back.</summary>
    public static ImageFrameBuffer RenderTile(D3D12CanvasRenderer renderer, CanvasTileLayer layer)
    {
        renderer.Resize(layer.Buffer.Width, layer.Buffer.Height, 1f, 1f);
        renderer.SetScene(Canvas.Scene(layer));
        return renderer.ReadbackCanvas();
    }

    /// <summary>A tile layer covering (0, 0, width, height) with a fresh key.</summary>
    public static CanvasTileLayer Layer(ImageFrameBuffer buffer)
        => Canvas.Tile(buffer, new RectD(0, 0, buffer.Width, buffer.Height));
}
