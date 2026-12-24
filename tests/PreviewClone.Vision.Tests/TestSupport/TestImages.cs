using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;

namespace PreviewClone.Vision.Tests.TestSupport;

/// <summary>Generates deterministic test images and ground-truth masks.</summary>
internal static class TestImages
{
    /// <summary>Creates a BGRA8 image whose pixels come from <paramref name="color"/> (returns R, G, B).</summary>
    public static ImageFrameBuffer Create(int width, int height, Func<int, int, (byte R, byte G, byte B)> color)
    {
        var image = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < height; y++)
        {
            var row = image.GetRow(y);
            for (var x = 0; x < width; x++)
            {
                var (r, g, b) = color(x, y);
                row[x * 4] = b;
                row[(x * 4) + 1] = g;
                row[(x * 4) + 2] = r;
                row[(x * 4) + 3] = 255;
            }
        }

        return image;
    }

    /// <summary>Creates a ground-truth mask from a predicate.</summary>
    public static AlphaMask Mask(int width, int height, Func<int, int, bool> inside)
    {
        var alpha = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                alpha[(y * width) + x] = inside(x, y) ? (byte)255 : (byte)0;
            }
        }

        return new AlphaMask(width, height, alpha, VisionTier.CpuFallback);
    }

    /// <summary>A deterministic hash noise in [-amplitude, amplitude].</summary>
    public static int Noise(int x, int y, int amplitude)
    {
        unchecked
        {
            var h = (uint)((x * 73856093) ^ (y * 19349663));
            h ^= h >> 13;
            h *= 0x5bd1e995;
            h ^= h >> 15;
            return (int)(h % (uint)((2 * amplitude) + 1)) - amplitude;
        }
    }

    /// <summary>Clamps to a byte.</summary>
    public static byte B(int v) => (byte)Math.Clamp(v, 0, 255);

    /// <summary>Creates a Gray8 page raster (white) that tests draw black ink into.</summary>
    public static ImageFrameBuffer Page(int width, int height)
    {
        var page = ImageFrameBuffer.Create(width, height, PixelFormatKind.Gray8);
        page.Pixels.AsSpan().Fill(255);
        return page;
    }

    /// <summary>Fills a rectangle of a Gray8 page with a value.</summary>
    public static void FillRect(ImageFrameBuffer page, int x, int y, int w, int h, byte value = 0)
    {
        for (var yy = Math.Max(0, y); yy < Math.Min(page.Height, y + h); yy++)
        {
            var row = page.GetRow(yy);
            for (var xx = Math.Max(0, x); xx < Math.Min(page.Width, x + w); xx++)
            {
                row[xx] = value;
            }
        }
    }

    /// <summary>Draws a rectangle outline with the given stroke thickness.</summary>
    public static void StrokeRect(ImageFrameBuffer page, int x, int y, int w, int h, int thickness = 2)
    {
        FillRect(page, x, y, w, thickness);
        FillRect(page, x, y + h - thickness, w, thickness);
        FillRect(page, x, y, thickness, h);
        FillRect(page, x + w - thickness, y, thickness, h);
    }
}
