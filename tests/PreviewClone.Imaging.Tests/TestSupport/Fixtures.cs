using System.Runtime.InteropServices;
using ImageMagick;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Pixels;

namespace PreviewClone.Imaging.Tests.TestSupport;

/// <summary>In-memory fixture generation shared by the imaging tests (no binary files are checked in).</summary>
internal static class Fixtures
{
    private static readonly Lazy<ImageCodecRegistry> SharedRegistry = new(() => new ImageCodecRegistry());

    /// <summary>Gets a process-wide registry (thread-safe; WIC probing happens once).</summary>
    public static ImageCodecRegistry Registry => SharedRegistry.Value;

    /// <summary>Creates a smooth opaque gradient where every pixel differs from its neighbours (blue by x, green by y).</summary>
    public static ImageFrameBuffer Gradient(int width, int height)
    {
        var buffer = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < height; y++)
        {
            var row = buffer.GetRow(y);
            for (var x = 0; x < width; x++)
            {
                row[(x * 4) + 0] = (byte)(x * 255 / Math.Max(1, width - 1));
                row[(x * 4) + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                row[(x * 4) + 2] = (byte)(64 + ((x + y) * 128 / Math.Max(1, width + height - 2)));
                row[(x * 4) + 3] = 255;
            }
        }

        return buffer;
    }

    /// <summary>Creates a white image with a solid red block at the given corner block (stored coordinates).</summary>
    public static ImageFrameBuffer Marker(int width, int height, int blockX, int blockY, int blockSize)
    {
        var buffer = ImageFrameBuffer.CreateFilled(width, height, 255, 255, 255, 255);
        for (var y = blockY; y < blockY + blockSize; y++)
        {
            for (var x = blockX; x < blockX + blockSize; x++)
            {
                var px = buffer.GetPixel(x, y);
                px[0] = 0;
                px[1] = 0;
                px[2] = 255;
            }
        }

        return buffer;
    }

    /// <summary>Converts a BGRA8 buffer into a Magick.NET image (straight alpha).</summary>
    public static MagickImage ToMagick(ImageFrameBuffer buffer, bool keepAlpha = true)
    {
        var straight = PixelConverter.Convert(buffer, PixelFormatKind.Bgra8Straight);
        var image = new MagickImage(MagickColors.Transparent, (uint)buffer.Width, (uint)buffer.Height);
        image.ImportPixels(straight.Pixels, new PixelImportSettings((uint)buffer.Width, (uint)buffer.Height, StorageType.Char, PixelMapping.BGRA));
        if (!keepAlpha)
        {
            image.Alpha(AlphaAction.Off);
        }

        return image;
    }

    /// <summary>Creates a linear-light float image (tagged linear RGB) with one colour everywhere.</summary>
    public static MagickImage LinearFloat(int width, int height, float r, float g, float b)
    {
        var values = new float[width * height * 3];
        for (var i = 0; i < values.Length; i += 3)
        {
            values[i] = r * Quantum.Max;
            values[i + 1] = g * Quantum.Max;
            values[i + 2] = b * Quantum.Max;
        }

        var image = new MagickImage(MagickColors.Black, (uint)width, (uint)height);
        image.ImportPixels(values, new PixelImportSettings((uint)width, (uint)height, StorageType.Quantum, PixelMapping.RGB));
        image.SetAttribute("colorspace", "RGB");
        return image;
    }

    /// <summary>Encodes a Magick.NET image.</summary>
    public static byte[] Encode(MagickImage image, MagickFormat format)
    {
        using var stream = new MemoryStream();
        image.Write(stream, format);
        return stream.ToArray();
    }

    /// <summary>Encodes a Magick.NET collection (animation, pages, icon sizes).</summary>
    public static byte[] Encode(MagickImageCollection images, MagickFormat format)
    {
        using var stream = new MemoryStream();
        images.Write(stream, format);
        return stream.ToArray();
    }

    /// <summary>Inserts an EXIF APP1 segment carrying only the Orientation tag right after the JPEG SOI marker.</summary>
    public static byte[] InsertExifOrientation(byte[] jpeg, int orientation)
    {
        byte[] tiff =
        [
            (byte)'M', (byte)'M', 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08,     // big-endian TIFF header, IFD0 at 8
            0x00, 0x01,                                                     // one entry
            0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01,                 // Orientation, SHORT, count 1
            0x00, (byte)orientation, 0x00, 0x00,                            // value (left-justified)
            0x00, 0x00, 0x00, 0x00,                                         // no next IFD
        ];
        var payloadLength = 6 + tiff.Length + 2;
        using var stream = new MemoryStream();
        stream.Write(jpeg, 0, 2);
        stream.Write([0xFF, 0xE1, (byte)(payloadLength >> 8), (byte)payloadLength]);
        stream.Write("Exif\0\0"u8);
        stream.Write(tiff);
        stream.Write(jpeg, 2, jpeg.Length - 2);
        return stream.ToArray();
    }

    /// <summary>Returns a BGRA8 (premultiplied or straight) pixel as (B, G, R, A).</summary>
    public static (int B, int G, int R, int A) Pixel(ImageFrameBuffer buffer, int x, int y)
    {
        var bgra = buffer.Format is PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight
            ? buffer
            : PixelConverter.Convert(buffer, PixelFormatKind.Bgra8Premultiplied);
        var p = bgra.GetPixel(x, y);
        return (p[0], p[1], p[2], p[3]);
    }

    /// <summary>Returns a pixel as linear premultiplied RGBA floats.</summary>
    public static (float R, float G, float B, float A) PixelLinear(ImageFrameBuffer buffer, int x, int y)
    {
        var f = buffer.Format == PixelFormatKind.Rgba32Float ? buffer : PixelConverter.Convert(buffer, PixelFormatKind.Rgba32Float);
        var v = MemoryMarshal.Cast<byte, float>(f.GetPixel(x, y));
        return (v[0], v[1], v[2], v[3]);
    }

    /// <summary>Returns the mean absolute difference per channel between two images of the same size (BGRA8 domain).</summary>
    public static double MeanAbsoluteError(ImageFrameBuffer expected, ImageFrameBuffer actual)
    {
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        var a = PixelConverter.Convert(expected, PixelFormatKind.Bgra8Premultiplied);
        var b = PixelConverter.Convert(actual, PixelFormatKind.Bgra8Premultiplied);
        double total = 0;
        for (var y = 0; y < a.Height; y++)
        {
            var ra = a.GetRowReadOnly(y);
            var rb = b.GetRowReadOnly(y);
            for (var i = 0; i < ra.Length; i++)
            {
                total += Math.Abs(ra[i] - rb[i]);
            }
        }

        return total / ((double)a.Width * a.Height * 4);
    }

    /// <summary>Decodes bytes through the shared registry.</summary>
    public static Task<DecodedImage> DecodeAsync(byte[] data, string? hint = null)
        => Registry.DecodeAsync(new MemoryStream(data, writable: false), hint, CancellationToken.None);

    /// <summary>Encodes frames through the shared registry.</summary>
    public static async Task<byte[]> EncodeAsync(ImageEncodeOptions options, params ImageFrameBuffer[] frames)
    {
        using var stream = new MemoryStream();
        await Registry.EncodeAsync(frames, stream, options, CancellationToken.None);
        return stream.ToArray();
    }

    /// <summary>Skips the test when the registry cannot encode <paramref name="formatId"/> here.</summary>
    public static ImageFormatDescriptor RequireEncoder(string formatId)
    {
        var descriptor = Registry.FindById(formatId) ?? throw new InvalidOperationException($"Unknown format {formatId}.");
        if (!descriptor.CanEncode)
        {
            Assert.Skip($"No {descriptor.DisplayName} encoder is installed on this machine (WIC Store extension or Magick.NET delegate missing).");
        }

        return descriptor;
    }
}

/// <summary>Overlay factory test double that counts created graphs.</summary>
internal sealed class FakeOverlayFactory : IOverlaySceneGraphFactory
{
    /// <summary>Gets the number of graphs created.</summary>
    public int CreatedCount { get; private set; }

    /// <summary>Gets the last requested kind.</summary>
    public DocumentKind? LastKind { get; private set; }

    /// <inheritdoc />
    public IOverlaySceneGraph Create(DocumentKind kind)
    {
        CreatedCount++;
        LastKind = kind;
        return new InMemoryOverlaySceneGraph();
    }
}
