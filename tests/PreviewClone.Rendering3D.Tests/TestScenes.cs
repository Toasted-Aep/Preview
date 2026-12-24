using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Rendering3D.Tests;

/// <summary>Generated scenes, offline render helpers and a PNG writer for the renderer tests.</summary>
internal static class TestScenes
{
    /// <summary>Settings with 0 EV and gamma 2.2.</summary>
    public static Viewport3DSettings Settings => Viewport3DSettings.Default;

    /// <summary>A UV sphere centred at the origin.</summary>
    public static SceneMesh Sphere(string path, float radius = 1f, int segments = 48, int rings = 32)
    {
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        for (var r = 0; r <= rings; r++)
        {
            var v = r / (float)rings;
            var theta = v * MathF.PI;
            for (var s = 0; s <= segments; s++)
            {
                var u = s / (float)segments;
                var phi = u * MathF.Tau;
                var n = new Vector3(MathF.Sin(theta) * MathF.Cos(phi), MathF.Cos(theta), -MathF.Sin(theta) * MathF.Sin(phi));
                positions.Add(n * radius);
                normals.Add(n);
                uvs.Add(new Vector2(u, 1f - v));
            }
        }

        var indices = new List<uint>();
        var stride = segments + 1;
        for (var r = 0; r < rings; r++)
        {
            for (var s = 0; s < segments; s++)
            {
                var a = (uint)((r * stride) + s);
                var b = (uint)(((r + 1) * stride) + s);
                indices.AddRange([a, b, a + 1, a + 1, b, b + 1]);
            }
        }

        return new SceneMesh(path, [.. positions], [.. indices], normals: [.. normals], uv0: [.. uvs]);
    }

    /// <summary>A quad in the XY plane facing +Z with UV (0,0) at the bottom left (USD convention, V up).</summary>
    public static SceneMesh Quad(string path, float halfSize = 1f, bool doubleSided = false, Vector3? offset = null)
    {
        var o = offset ?? Vector3.Zero;
        Vector3[] positions = [o + new Vector3(-halfSize, -halfSize, 0), o + new Vector3(halfSize, -halfSize, 0), o + new Vector3(halfSize, halfSize, 0), o + new Vector3(-halfSize, halfSize, 0)];
        Vector3[] normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        Vector2[] uvs = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];
        return new SceneMesh(path, positions, [0, 1, 2, 0, 2, 3], normals: normals, uv0: uvs, doubleSided: doubleSided);
    }

    /// <summary>An axis-aligned box centred at <paramref name="center"/>.</summary>
    public static SceneMesh Box(string path, Vector3 center, Vector3 halfExtent)
    {
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var indices = new List<uint>();
        Vector3[] axes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        foreach (var n in axes)
        {
            var t = MathF.Abs(n.Y) > 0.5f ? Vector3.UnitX : Vector3.UnitY;
            var b = Vector3.Cross(n, t);
            t = Vector3.Cross(b, n);
            var start = (uint)positions.Count;
            foreach (var (su, sv) in new[] { (-1f, -1f), (1f, -1f), (1f, 1f), (-1f, 1f) })
            {
                positions.Add(center + ((n + (t * su) + (b * sv)) * halfExtent));
                normals.Add(n);
            }

            // Counter-clockwise seen from outside: t × b = n.
            indices.AddRange([start, start + 1, start + 2, start, start + 2, start + 3]);
        }

        return new SceneMesh(path, [.. positions], [.. indices], normals: [.. normals]);
    }

    /// <summary>Builds a snapshot; every geometry gets a prim bound to <paramref name="bindings"/> (mesh path → material path).</summary>
    public static SceneSnapshot Snapshot(
        IReadOnlyList<SceneMesh>? meshes = null,
        IReadOnlyList<ScenePbrMaterial>? materials = null,
        IReadOnlyDictionary<string, string>? bindings = null,
        IReadOnlyList<SceneLight>? lights = null,
        IReadOnlyList<SceneSplatCloud>? splats = null,
        IReadOnlyList<SceneVolume>? volumes = null,
        IReadOnlyDictionary<string, Matrix4x4>? world = null,
        UpAxis up = UpAxis.Y,
        long revision = 1,
        IReadOnlySet<string>? invisible = null)
    {
        meshes ??= [];
        splats ??= [];
        volumes ??= [];
        lights ??= [];
        var prims = new List<ScenePrimInfo>();
        foreach (var path in meshes.Select(m => m.PrimPath).Concat(splats.Select(s => s.PrimPath)).Concat(volumes.Select(v => v.PrimPath)).Concat(lights.Select(l => l.Path)).Distinct())
        {
            string? binding = null;
            bindings?.TryGetValue(path, out binding);
            var visibility = invisible?.Contains(path) == true ? PrimVisibility.Invisible : PrimVisibility.Inherited;
            prims.Add(new ScenePrimInfo(path, "Mesh", string.Empty, 0, visibility, true, false, false, binding));
        }

        var stage = new SceneStageInfo(up, 1.0, 0, 0, 24, null, false, 1, Format3D.Usda);
        return new SceneSnapshot(stage, prims, meshes, materials ?? [], [], lights, splats, volumes, new StaticSceneTransforms(world), revision);
    }

    /// <summary>A camera at <paramref name="position"/> looking at <paramref name="target"/> (Y up, 40° vertical field of view).</summary>
    public static CameraState Camera(Vector3 position, Vector3 target, float fovDegrees = 40f, Vector3? up = null)
        => new(position, target, up ?? Vector3.UnitY, fovDegrees * MathF.PI / 180f, 0.05f, 1000f);

    /// <summary>Renders offline to linear premultiplied RGBA16F.</summary>
    public static ImageFrameBuffer RenderLinear(
        D3D12Scene3DRenderer renderer,
        CameraState camera,
        int width,
        int height,
        EnvironmentPreset environment = EnvironmentPreset.Neutral,
        bool transparent = false,
        Viewport3DSettings? settings = null)
        => renderer.RenderToImageAsync(
                new Scene3DOfflineRequest(camera, width, height, 0, settings ?? Settings, environment, RendererBackend3D.Direct3D12Pbr, TransparentBackground: transparent, OutputFormat: PixelFormatKind.Rgba16Float),
                null,
                TestContext.Current.CancellationToken)
            .GetAwaiter().GetResult();

    /// <summary>A texture whose bytes are the <see cref="RawCodecs"/> encoding of a BGRA8 image (rows top to bottom).</summary>
    public static SceneTexture RawTexture(string key, int width, int height, byte[] bgra, TextureWrap wrap = TextureWrap.Repeat, TextureColorSpace colorSpace = TextureColorSpace.Auto)
    {
        var bytes = RawImage(width, height, bgra);
        return new SceneTexture(key, key + ".raw", () => bytes, wrap, wrap, sourceColorSpace: colorSpace);
    }

    /// <summary>The <see cref="RawCodecs"/> encoding of a BGRA8 image.</summary>
    public static byte[] RawImage(int width, int height, byte[] bgra)
    {
        var bytes = new byte[8 + bgra.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), height);
        bgra.CopyTo(bytes, 8);
        return bytes;
    }

    /// <summary>Reads an RGBA16F pixel.</summary>
    public static Vector4 Pixel(ImageFrameBuffer image, int x, int y)
    {
        var h = MemoryMarshal.Cast<byte, Half>(image.GetPixel(x, y));
        return new Vector4((float)h[0], (float)h[1], (float)h[2], (float)h[3]);
    }

    /// <summary>The mean of an RGBA16F region.</summary>
    public static Vector4 Mean(ImageFrameBuffer image, int x0, int y0, int width, int height)
    {
        var sum = Vector4.Zero;
        for (var y = y0; y < y0 + height; y++)
        {
            for (var x = x0; x < x0 + width; x++)
            {
                sum += Pixel(image, x, y);
            }
        }

        return sum / (width * height);
    }

    /// <summary>Writes an RGBA16F (linear, premultiplied) or BGRA8 image as an 8-bit sRGB PNG under artifacts/m4/renderer.</summary>
    public static void SaveArtifact(ImageFrameBuffer image, string name)
    {
        try
        {
            var directory = FindArtifactsDirectory();
            if (directory is null)
            {
                return;
            }

            var rgba = new byte[image.Width * image.Height * 4];
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++)
                {
                    var o = ((y * image.Width) + x) * 4;
                    if (image.Format == PixelFormatKind.Rgba16Float)
                    {
                        var p = Pixel(image, x, y);
                        var inv = p.W > 1e-4f ? 1f / p.W : 0f;
                        (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]) = (Srgb(p.X * inv), Srgb(p.Y * inv), Srgb(p.Z * inv), (byte)Math.Clamp(MathF.Round(p.W * 255f), 0, 255));
                    }
                    else
                    {
                        var s = image.GetPixel(x, y);
                        var a = s[3];
                        var scale = a > 0 ? 255f / a : 0f;
                        (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]) = ((byte)Math.Min(255, s[2] * scale), (byte)Math.Min(255, s[1] * scale), (byte)Math.Min(255, s[0] * scale), a);
                    }
                }
            }

            File.WriteAllBytes(Path.Combine(directory, name + ".png"), EncodePng(image.Width, image.Height, rgba));
        }
        catch (IOException)
        {
            // Artifacts are best-effort.
        }

        static byte Srgb(float v)
        {
            v = float.IsNaN(v) ? 0f : Math.Clamp(v, 0f, 1f);
            var s = v <= 0.0031308f ? v * 12.92f : (1.055f * MathF.Pow(v, 1f / 2.4f)) - 0.055f;
            return (byte)MathF.Round(s * 255f);
        }
    }

    private static string? FindArtifactsDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PreviewClone.slnx")))
            {
                var path = Path.Combine(dir.FullName, "artifacts", "m4", "renderer");
                Directory.CreateDirectory(path);
                return path;
            }
        }

        return null;
    }

    private static byte[] EncodePng(int width, int height, byte[] rgba)
    {
        using var output = new MemoryStream();
        output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 6;
        Chunk(output, "IHDR", header);
        using (var raw = new MemoryStream())
        {
            using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
            {
                for (var y = 0; y < height; y++)
                {
                    z.WriteByte(0);
                    z.Write(rgba, y * width * 4, width * 4);
                }
            }

            Chunk(output, "IDAT", raw.ToArray());
        }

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
            var crc = Crc(typeBytes, data);
            BinaryPrimitives.WriteUInt32BigEndian(length, crc);
            s.Write(length);
        }

        static uint Crc(byte[] type, byte[] data)
        {
            var c = 0xFFFFFFFFu;
            foreach (var b in type.Concat(data))
            {
                c ^= b;
                for (var k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                }
            }

            return c ^ 0xFFFFFFFFu;
        }
    }

    /// <summary>A codec registry decoding the trivial test encoding (int32 width, int32 height, BGRA8 straight pixels).</summary>
    public sealed class RawCodecs : IImageCodecRegistry
    {
        private static readonly ImageFormatDescriptor s_raw = new("raw", "Raw test", [".raw"], CodecTier.Standard, true, false, true, false, false, [8], false);

        /// <inheritdoc />
        public IReadOnlyList<ImageFormatDescriptor> Formats => [s_raw];

        /// <inheritdoc />
        public ImageFormatDescriptor? FindByExtension(string extension) => extension == ".raw" ? s_raw : null;

        /// <inheritdoc />
        public ImageFormatDescriptor? Sniff(ReadOnlySpan<byte> header) => s_raw;

        /// <inheritdoc />
        public Task<DecodedImage> DecodeAsync(Stream stream, string? formatHint, CancellationToken ct)
        {
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var bytes = memory.ToArray();
            var width = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            var height = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
            var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Straight);
            for (var y = 0; y < height; y++)
            {
                bytes.AsSpan(8 + (y * width * 4), width * 4).CopyTo(frame.GetRow(y));
            }

            return Task.FromResult(new DecodedImage([frame], s_raw, ExifOrientation.Normal, true, false, 1.0, ColorProfileInfo.Srgb));
        }

        /// <inheritdoc />
        public Task EncodeAsync(IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions options, CancellationToken ct) => throw new NotSupportedException();
    }
}
