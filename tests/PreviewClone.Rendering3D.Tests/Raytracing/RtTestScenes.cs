using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering;
using PreviewClone.Rendering3D.Raytracing;

namespace PreviewClone.Rendering3D.Tests.Raytracing;

/// <summary>Scenes, render helpers and PNG artifacts (artifacts/m4/raytracer) for the path tracer tests.</summary>
internal static class RtTestScenes
{
    public static readonly CameraState Front = TestScenes.Camera(new Vector3(0, 0, 4), Vector3.Zero);

    /// <summary>Skips the test when DXR 1.1 is unavailable on the provider's adapter.</summary>
    public static void RequireDxr(D3D12DeviceProvider provider)
    {
        if (RaytracingSupport.UnavailableReason(provider) is { } reason)
        {
            Assert.Skip($"DXR path tracing is unavailable on the test adapter: {reason}");
        }
    }

    public static ScenePbrMaterial Diffuse(string path, Vector3 color) => new(path) { BaseColor = color, Roughness = 1f, Metallic = 0f };

    public static Dictionary<string, string> Bind(params (string Prim, string Material)[] pairs) => pairs.ToDictionary(p => p.Prim, p => p.Material);

    /// <summary>Renders offline (linear premultiplied RGBA16F) with the Raytracer backend.</summary>
    public static ImageFrameBuffer Trace(
        D3D12Scene3DRenderer renderer,
        CameraState camera,
        int width,
        int height,
        EnvironmentPreset environment,
        RaytraceQuality quality = RaytraceQuality.Good,
        Viewport3DSettings? settings = null,
        IProgress<double>? progress = null,
        bool transparent = false)
        => renderer.RenderToImageAsync(
                new Scene3DOfflineRequest(camera, width, height, 0, settings ?? Viewport3DSettings.Default, environment, RendererBackend3D.Raytracer, quality, transparent, PixelFormatKind.Rgba16Float),
                progress,
                TestContext.Current.CancellationToken)
            .GetAwaiter().GetResult();

    /// <summary>The mean luminance of a region.</summary>
    public static float Luminance(ImageFrameBuffer image, int x0, int y0, int width, int height)
    {
        var m = TestScenes.Mean(image, x0, y0, width, height);
        return (0.2126f * m.X) + (0.7152f * m.Y) + (0.0722f * m.Z);
    }

    /// <summary>A large horizontal ground quad (Y up) facing +Y.</summary>
    public static SceneMesh Ground(string path, float halfSize, float height = 0f)
    {
        Vector3[] positions = [new(-halfSize, height, halfSize), new(halfSize, height, halfSize), new(halfSize, height, -halfSize), new(-halfSize, height, -halfSize)];
        Vector3[] normals = [Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY];
        return new SceneMesh(path, positions, [0, 1, 2, 0, 2, 3], normals: normals);
    }

    /// <summary>Writes a linear premultiplied RGBA16F image as an 8-bit sRGB PNG under artifacts/m4/raytracer.</summary>
    public static void Save(ImageFrameBuffer image, string name)
    {
        try
        {
            var directory = FindArtifacts();
            if (directory is null)
            {
                return;
            }

            var rgba = new byte[image.Width * image.Height * 4];
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++)
                {
                    var p = TestScenes.Pixel(image, x, y);
                    var inv = p.W > 1e-4f ? 1f / p.W : 0f;
                    var o = ((y * image.Width) + x) * 4;
                    (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]) = (Srgb(p.X * inv), Srgb(p.Y * inv), Srgb(p.Z * inv), (byte)Math.Clamp(MathF.Round(p.W * 255f), 0, 255));
                }
            }

            File.WriteAllBytes(Path.Combine(directory, name + ".png"), Png(image.Width, image.Height, rgba));
        }
        catch (IOException)
        {
            // Artifacts are best effort.
        }

        static byte Srgb(float v)
        {
            v = float.IsNaN(v) ? 0f : Math.Clamp(v, 0f, 1f);
            var s = v <= 0.0031308f ? v * 12.92f : (1.055f * MathF.Pow(v, 1f / 2.4f)) - 0.055f;
            return (byte)Math.Clamp(MathF.Round(s * 255f), 0f, 255f);
        }
    }

    private static string? FindArtifacts()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PreviewClone.slnx")))
            {
                var path = Path.Combine(dir.FullName, "artifacts", "m4", "raytracer");
                Directory.CreateDirectory(path);
                return path;
            }
        }

        return null;
    }

    private static byte[] Png(int width, int height, byte[] rgba)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, 6);
        Chunk(output, "IHDR", header);
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                z.WriteByte(0);
                z.Write(rgba, y * width * 4, width * 4);
            }
        }

        Chunk(output, "IDAT", raw.ToArray());
        Chunk(output, "IEND", []);
        return output.ToArray();

        static void Chunk(Stream s, string type, byte[] data)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            s.Write(length);
            var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
            s.Write(typeBytes);
            s.Write(data);
            var crc = 0xFFFFFFFFu;
            foreach (var b in typeBytes.Concat(data))
            {
                crc ^= b;
                for (var k = 0; k < 8; k++)
                {
                    crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
                }
            }

            BinaryPrimitives.WriteUInt32BigEndian(length, crc ^ 0xFFFFFFFFu);
            s.Write(length);
        }
    }
}
