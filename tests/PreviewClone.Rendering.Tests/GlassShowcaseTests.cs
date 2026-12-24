using System.Buffers.Binary;
using System.IO.Compression;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Rendering.Tests;

/// <summary>
/// Renders the toolbar capsules (VISUAL-SPEC §1 geometry, 1.5 × scale) over scrolled colourful content in both themes through
/// the full present pass. Set <c>PREVIEWCLONE_ARTIFACT_DIR</c> to also write the frames as PNG files for visual review.
/// </summary>
[Collection(GpuCollection.Name)]
public sealed class GlassShowcaseTests(WarpDeviceFixture fixture)
{
    private const int Width = 1080;
    private const int Height = 240;
    private const float Scale = 1.5f;

    [Theory]
    [InlineData(false, 0.5f)]
    [InlineData(true, 0.5f)]
    [InlineData(false, 0f)]
    [InlineData(false, 1f)]
    public void ToolbarCapsules_OverScrolledColourfulContent(bool dark, float intensity)
    {
        using var renderer = new D3D12CanvasRenderer(
            fixture.RequireProvider(),
            new D3D12CanvasRendererOptions { OutputMode = CanvasOutputMode.Sdr8, PresentSyncInterval = 0 });
        renderer.Resize(Width, Height, Scale, Scale);
        var content = ColourfulPage(Width, Height, dark);
        renderer.SetScene(Canvas.Scene(Canvas.Tile(content, new RectD(0, 0, Width, Height))));
        renderer.SetGlassScene(new GlassScene(ToolbarCapsules(), intensity, 30, GlassScene.DefaultToolbarBandHeightDips, dark, true));

        var frame = renderer.ReadbackPresentedFrame();

        Assert.Equal((Width, Height), (frame.Width, frame.Height));
        Assert.Equal(1, renderer.GlassPass!.RecordedFrames);
        Assert.Equal(ToolbarCapsules().Count, renderer.GlassPass.LastPlan.Capsules.Count);
        fixture.AssertNoDebugLayerErrors();

        var directory = Environment.GetEnvironmentVariable("PREVIEWCLONE_ARTIFACT_DIR");
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            WritePng(Path.Combine(directory, $"glass-{(dark ? "dark" : "light")}-i{intensity:0.0}.png"), frame);
        }
    }

    /// <summary>The right-aligned toolbar capsules of VISUAL-SPEC §1 (32 DIP tall, 10 DIP apart) in a 720 DIP wide canvas.</summary>
    private static List<GlassCapsule> ToolbarCapsules()
    {
        var capsules = new List<GlassCapsule>();
        var x = 708.0;
        var id = 1;
        foreach (var (width, accent) in new[] { (180.0, false), (68.0, false), (34.0, true), (102.0, false), (68.0, false), (102.0, false) })
        {
            x -= width;
            capsules.Add(new GlassCapsule(id++, new RectD(x, 10, width, 32), 16, GlassCapsuleKind.Toolbar, accent));
            x -= 10;
        }

        return capsules;
    }

    private static ImageFrameBuffer ColourfulPage(int width, int height, bool dark)
    {
        var buffer = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        var backdrop = dark ? (byte)0x1E : (byte)0xEC;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var p = buffer.GetPixel(x, y);
                byte r = backdrop, g = backdrop, b = backdrop;
                if (x is > 60 and < 1020)
                {
                    // A page scrolled under the toolbar: text-like stripes, coloured diagram boxes and a gradient "photo".
                    (r, g, b) = dark ? ((byte)0x26, (byte)0x26, (byte)0x28) : ((byte)255, (byte)255, (byte)255);
                    if (y % 12 < 3 && x % 97 < 80)
                    {
                        (r, g, b) = dark ? ((byte)0xE0, (byte)0xE0, (byte)0xE0) : ((byte)0x20, (byte)0x20, (byte)0x20);
                    }

                    if (x is > 300 and < 520 && y is > 20 and < 110)
                    {
                        (r, g, b) = (0x1F, 0x6F, 0xEB);
                    }

                    if (x is > 560 and < 760 && y is > 40 and < 140)
                    {
                        (r, g, b) = (0xF5, 0x8A, 0x1F);
                    }

                    if (x is > 800 and < 1000 && y is > 10 and < 200)
                    {
                        r = (byte)(255 * (x - 800) / 200);
                        g = (byte)(255 * (y - 10) / 190);
                        b = (byte)(128 + (127 * Math.Sin(x * 0.05)));
                    }
                }

                p[0] = b;
                p[1] = g;
                p[2] = r;
                p[3] = 255;
            }
        }

        return buffer;
    }

    private static void WritePng(string path, ImageFrameBuffer bgra)
    {
        using var raw = new MemoryStream();
        for (var y = 0; y < bgra.Height; y++)
        {
            raw.WriteByte(0);
            for (var x = 0; x < bgra.Width; x++)
            {
                var p = bgra.GetPixel(x, y);
                raw.WriteByte(p[2]);
                raw.WriteByte(p[1]);
                raw.WriteByte(p[0]);
            }
        }

        using var file = File.Create(path);
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, bgra.Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), bgra.Height);
        header[8] = 8; // bit depth
        header[9] = 2; // RGB
        WriteChunk(file, "IHDR", header);
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(z);
        }

        WriteChunk(file, "IDAT", compressed.ToArray());
        WriteChunk(file, "IEND", []);
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, data.Length);
        stream.Write(buffer);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        var crc = Crc32([.. typeBytes, .. data]);
        BinaryPrimitives.WriteUInt32BigEndian(buffer, crc);
        stream.Write(buffer);
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
