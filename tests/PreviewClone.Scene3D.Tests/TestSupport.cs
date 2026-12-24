using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Scene3D.Tests;

/// <summary>Locates the repository's native engine build and creates engines bound to it.</summary>
internal static class NativeTestEnvironment
{
    private static readonly Lazy<string?> s_repoRoot = new(FindRepoRoot);

    /// <summary>Gets the repository root, or <see langword="null"/>.</summary>
    public static string? RepoRoot => s_repoRoot.Value;

    /// <summary>Gets <c>native/Preview3DEngine/bin/win-x64</c>, or <see langword="null"/>.</summary>
    public static string? NativeDirectory => RepoRoot is { } root ? Path.Combine(root, "native", "Preview3DEngine", "bin", "win-x64") : null;

    /// <summary>Creates an engine bound to the repository build of the native engine.</summary>
    /// <param name="budget">Optional budgets.</param>
    /// <returns>The engine (dispose it).</returns>
    public static Scene3DEngine CreateEngine(SceneBudget? budget = null)
        => new(new Scene3DEngineOptions { NativeDirectory = NativeDirectory, Budget = budget ?? SceneBudget.Default });

    /// <summary>Skips the test when the native engine cannot be used here.</summary>
    /// <param name="engine">The engine.</param>
    public static void RequireNative(Scene3DEngine engine)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            Assert.Skip(Scene3DEngineCapabilities.Arm64Reason);
        }

        if (!engine.Capabilities.NativeUsdAvailable)
        {
            // A build that is there but cannot be used (old ABI, missing plug-ins) is a failure, not a reason to skip.
            Assert.False(File.Exists(Path.Combine(NativeDirectory ?? string.Empty, "Preview3DEngine.dll")), engine.Capabilities.Reason);
            Assert.Skip("The native 3D engine is not built (native/Preview3DEngine/bin/win-x64): " + engine.Capabilities.Reason);
        }
    }

    /// <summary>Opens a file as a document and returns it with its session.</summary>
    /// <param name="engine">The engine.</param>
    /// <param name="path">The file.</param>
    /// <returns>The document and session.</returns>
    public static async Task<(PreviewDocument Document, Scene3DSession Session)> OpenAsync(Scene3DEngine engine, string path)
    {
        var document = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, TestContext.Current.CancellationToken);
        return (document, (Scene3DSession)engine.GetSession(document));
    }

    private static string? FindRepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PreviewClone.slnx")))
            {
                return directory.FullName;
            }
        }

        return null;
    }
}

/// <summary>A temporary folder deleted on dispose.</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PreviewCloneScene3DTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public string Write(string name, string text)
    {
        var path = File(name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    public string Write(string name, byte[] bytes)
    {
        var path = File(name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllBytes(path, bytes);
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Generated fixtures (no downloads, no personal data).</summary>
internal static class Fixtures
{
    /// <summary>Writes a small RGB(A) PNG.</summary>
    /// <param name="width">Width.</param>
    /// <param name="height">Height.</param>
    /// <param name="alpha">Whether the image has an alpha channel.</param>
    /// <returns>The PNG bytes.</returns>
    public static byte[] Png(int width, int height, bool alpha = false)
    {
        var channels = alpha ? 4 : 3;
        var raw = new byte[height * (1 + (width * channels))];
        for (var y = 0; y < height; y++)
        {
            var row = y * (1 + (width * channels));
            for (var x = 0; x < width; x++)
            {
                var o = row + 1 + (x * channels);
                raw[o] = (byte)(x * 255 / Math.Max(width - 1, 1));
                raw[o + 1] = (byte)(y * 255 / Math.Max(height - 1, 1));
                raw[o + 2] = 128;
                if (alpha)
                {
                    raw[o + 3] = (byte)((x + y) % 2 == 0 ? 255 : 64);
                }
            }
        }

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            z.Write(raw);
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8;
        ihdr[9] = (byte)(alpha ? 6 : 2);
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", compressed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream stream, string type, byte[] data)
    {
        var header = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        Encoding.ASCII.GetBytes(type, header.AsSpan(4));
        stream.Write(header);
        stream.Write(data);
        var crcInput = new byte[4 + data.Length];
        header.AsSpan(4).CopyTo(crcInput);
        data.CopyTo(crcInput, 4);
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(crcInput));
        stream.Write(crc);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }

        return ~crc;
    }

    /// <summary>An ascii PLY with a quad and a triangle, normals, uv and 8-bit colours.</summary>
    public static byte[] PlyAsciiMesh() => Encoding.ASCII.GetBytes(
        "ply\nformat ascii 1.0\ncomment generated\nelement vertex 5\nproperty float x\nproperty float y\nproperty float z\n" +
        "property float nx\nproperty float ny\nproperty float nz\nproperty float s\nproperty float t\n" +
        "property uchar red\nproperty uchar green\nproperty uchar blue\nelement face 2\nproperty list uchar int vertex_indices\nend_header\n" +
        "0 0 0 0 0 1 0 0 255 0 0\n1 0 0 0 0 1 1 0 0 255 0\n1 1 0 0 0 1 1 1 0 0 255\n0 1 0 0 0 1 0 1 255 255 255\n2 2 0 0 0 1 0.5 0.5 0 0 0\n" +
        "4 0 1 2 3\n3 1 4 2\n");

    /// <summary>A binary big-endian PLY triangle without normals.</summary>
    public static byte[] PlyBinaryBigEndianTriangle()
    {
        using var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes("ply\nformat binary_big_endian 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nelement face 1\nproperty list uchar uint vertex_indices\nend_header\n"));
        Span<byte> four = stackalloc byte[4];
        foreach (var v in new[] { 0f, 0, 0, 1, 0, 0, 0, 1, 0 })
        {
            BinaryPrimitives.WriteSingleBigEndian(four, v);
            stream.Write(four);
        }

        stream.WriteByte(3);
        foreach (var i in new uint[] { 0, 1, 2 })
        {
            BinaryPrimitives.WriteUInt32BigEndian(four, i);
            stream.Write(four);
        }

        return stream.ToArray();
    }

    /// <summary>A binary little-endian 3DGS PLY.</summary>
    /// <param name="count">Splat count.</param>
    /// <param name="degree">SH degree (0..3).</param>
    /// <param name="restValue">Value of f_rest_j = restValue(i, j).</param>
    /// <returns>The bytes.</returns>
    public static byte[] PlySplats(int count, int degree, Func<int, int, float>? restValue = null, int? restCount = null)
    {
        var rest = restCount ?? 3 * (((degree + 1) * (degree + 1)) - 1);
        var header = new StringBuilder("ply\nformat binary_little_endian 1.0\n");
        header.Append("element vertex ").Append(count).Append('\n');
        foreach (var name in new[] { "x", "y", "z", "nx", "ny", "nz", "f_dc_0", "f_dc_1", "f_dc_2" })
        {
            header.Append("property float ").Append(name).Append('\n');
        }

        for (var j = 0; j < rest; j++)
        {
            header.Append("property float f_rest_").Append(j).Append('\n');
        }

        foreach (var name in new[] { "opacity", "scale_0", "scale_1", "scale_2", "rot_0", "rot_1", "rot_2", "rot_3" })
        {
            header.Append("property float ").Append(name).Append('\n');
        }

        header.Append("end_header\n");
        using var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes(header.ToString()));
        Span<byte> four = stackalloc byte[4];
        void Write(float value, Stream s, Span<byte> buffer)
        {
            BinaryPrimitives.WriteSingleLittleEndian(buffer, value);
            s.Write(buffer);
        }

        for (var i = 0; i < count; i++)
        {
            Write(i, stream, four);
            Write(0, stream, four);
            Write(0, stream, four);
            Write(0, stream, four);
            Write(0, stream, four);
            Write(0, stream, four);
            Write(0.5f, stream, four);
            Write(-0.5f, stream, four);
            Write(1f, stream, four);
            for (var j = 0; j < rest; j++)
            {
                Write(restValue?.Invoke(i, j) ?? 0f, stream, four);
            }

            Write(0f, stream, four);
            Write(MathF.Log(0.5f), stream, four);
            Write(MathF.Log(0.25f), stream, four);
            Write(0f, stream, four);
            Write(2f, stream, four);
            Write(0f, stream, four);
            Write(0f, stream, four);
            Write(2f, stream, four);
        }

        return stream.ToArray();
    }

    /// <summary>An ascii STL unit cube (12 facets).</summary>
    public static byte[] StlAsciiCube()
    {
        var text = new StringBuilder("solid cube\n");
        foreach (var (a, b, c) in CubeTriangles())
        {
            var n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            text.Append(FormattableString.Invariant($"  facet normal {n.X} {n.Y} {n.Z}\n    outer loop\n"));
            foreach (var v in new[] { a, b, c })
            {
                text.Append(FormattableString.Invariant($"      vertex {v.X} {v.Y} {v.Z}\n"));
            }

            text.Append("    endloop\n  endfacet\n");
        }

        return Encoding.ASCII.GetBytes(text.Append("endsolid cube\n").ToString());
    }

    /// <summary>A binary STL of the given triangles.</summary>
    /// <param name="triangles">The triangles.</param>
    /// <returns>The bytes.</returns>
    public static byte[] StlBinary(IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)> triangles)
    {
        var bytes = new byte[84 + (50 * triangles.Count)];
        Encoding.ASCII.GetBytes("solid but actually binary", bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80), (uint)triangles.Count);
        for (var i = 0; i < triangles.Count; i++)
        {
            var o = 84 + (50 * i) + 12;
            foreach (var v in new[] { triangles[i].A, triangles[i].B, triangles[i].C })
            {
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(o), v.X);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(o + 4), v.Y);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(o + 8), v.Z);
                o += 12;
            }
        }

        return bytes;
    }

    /// <summary>The 12 outward-facing triangles of the unit cube.</summary>
    public static List<(Vector3 A, Vector3 B, Vector3 C)> CubeTriangles()
    {
        var p = new Vector3[] { new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0), new(0, 0, 1), new(1, 0, 1), new(1, 1, 1), new(0, 1, 1) };
        int[][] quads = [[0, 3, 2, 1], [4, 5, 6, 7], [0, 1, 5, 4], [2, 3, 7, 6], [1, 2, 6, 5], [0, 4, 7, 3]];
        var result = new List<(Vector3, Vector3, Vector3)>();
        foreach (var q in quads)
        {
            result.Add((p[q[0]], p[q[1]], p[q[2]]));
            result.Add((p[q[0]], p[q[2]], p[q[3]]));
        }

        return result;
    }

    /// <summary>A gently curved strip: neighbouring facets meet at a few degrees, so welded normals are shared.</summary>
    public static List<(Vector3 A, Vector3 B, Vector3 C)> CurvedStrip()
    {
        var result = new List<(Vector3, Vector3, Vector3)>();
        for (var i = 0; i < 4; i++)
        {
            Vector3 P(int k, float y) => new(k, y, 0.05f * k * k);
            result.Add((P(i, 0), P(i + 1, 0), P(i + 1, 1)));
            result.Add((P(i, 0), P(i + 1, 1), P(i, 1)));
        }

        return result;
    }
}

/// <summary>Builds small glTF 2.0 files (JSON with data URIs, or GLB).</summary>
internal sealed class GltfBuilder
{
    private readonly MemoryStream _bin = new();
    private readonly JsonArray _bufferViews = [];
    private readonly JsonArray _accessors = [];

    public JsonObject Root { get; } = new() { ["asset"] = new JsonObject { ["version"] = "2.0" } };

    /// <summary>Adds float data as an accessor.</summary>
    public int AddFloats(float[] values, string type, bool minMax = false)
    {
        var view = AddView(MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        var components = type switch { "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, _ => 4 };
        var accessor = new JsonObject { ["bufferView"] = view, ["componentType"] = 5126, ["count"] = values.Length / components, ["type"] = type };
        if (minMax && components == 3)
        {
            accessor["min"] = new JsonArray(values.Where((_, i) => i % 3 == 0).Min(), values.Where((_, i) => i % 3 == 1).Min(), values.Where((_, i) => i % 3 == 2).Min());
            accessor["max"] = new JsonArray(values.Where((_, i) => i % 3 == 0).Max(), values.Where((_, i) => i % 3 == 1).Max(), values.Where((_, i) => i % 3 == 2).Max());
        }

        _accessors.Add(accessor);
        return _accessors.Count - 1;
    }

    /// <summary>Adds 16-bit indices as an accessor.</summary>
    public int AddIndices(ushort[] values)
    {
        var view = AddView(MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        _accessors.Add(new JsonObject { ["bufferView"] = view, ["componentType"] = 5123, ["count"] = values.Length, ["type"] = "SCALAR" });
        return _accessors.Count - 1;
    }

    /// <summary>Adds raw bytes as a buffer view.</summary>
    public int AddView(byte[] bytes)
    {
        while (_bin.Length % 4 != 0)
        {
            _bin.WriteByte(0);
        }

        var offset = _bin.Length;
        _bin.Write(bytes);
        _bufferViews.Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = bytes.Length });
        return _bufferViews.Count - 1;
    }

    /// <summary>Returns the .gltf JSON with the buffer embedded as a data URI (or an external relative URI).</summary>
    public byte[] ToGltf(string? externalBufferName = null)
    {
        Finish(externalBufferName ?? "data:application/octet-stream;base64," + Convert.ToBase64String(_bin.ToArray()));
        return Encoding.UTF8.GetBytes(Root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Gets the binary buffer.</summary>
    public byte[] Bin => _bin.ToArray();

    /// <summary>Returns the GLB.</summary>
    public byte[] ToGlb()
    {
        Finish(null);
        var json = Encoding.UTF8.GetBytes(Root.ToJsonString());
        var jsonPadded = (json.Length + 3) & ~3;
        var bin = _bin.ToArray();
        var binPadded = (bin.Length + 3) & ~3;
        var total = 12 + 8 + jsonPadded + 8 + binPadded;
        var bytes = new byte[total];
        Encoding.ASCII.GetBytes("glTF", bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), (uint)jsonPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 0x4E4F534A);
        json.CopyTo(bytes, 20);
        bytes.AsSpan(20 + json.Length, jsonPadded - json.Length).Fill((byte)' ');
        var o = 20 + jsonPadded;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(o), (uint)binPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(o + 4), 0x004E4942);
        bin.CopyTo(bytes, o + 8);
        return bytes;
    }

    private void Finish(string? uri)
    {
        var buffer = new JsonObject { ["byteLength"] = _bin.Length };
        if (uri is not null)
        {
            buffer["uri"] = uri;
        }

        Root["buffers"] = new JsonArray(buffer);
        Root["bufferViews"] = _bufferViews.DeepClone();
        Root["accessors"] = _accessors.DeepClone();
    }

    /// <summary>A textured, animated, double-sided quad scene with a camera.</summary>
    /// <param name="embedImageInBuffer">Store the PNG in the binary buffer (GLB) instead of a data URI.</param>
    /// <returns>The builder.</returns>
    public static GltfBuilder TexturedScene(bool embedImageInBuffer)
    {
        var b = new GltfBuilder();
        var positions = b.AddFloats([0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0], "VEC3", minMax: true);
        var uv = b.AddFloats([0, 1, 1, 1, 1, 0, 0, 0], "VEC2");
        var indices = b.AddIndices([0, 1, 2, 0, 2, 3]);
        var png = Fixtures.Png(4, 4, alpha: true);
        JsonObject image = embedImageInBuffer
            ? new JsonObject { ["bufferView"] = b.AddView(png), ["mimeType"] = "image/png" }
            : new JsonObject { ["uri"] = "data:image/png;base64," + Convert.ToBase64String(png) };
        var times = b.AddFloats([0, 1], "SCALAR");
        var translations = b.AddFloats([0, 0, 0, 10, 0, 0], "VEC3");
        b.Root["scene"] = 0;
        b.Root["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) });
        b.Root["nodes"] = new JsonArray(
            new JsonObject { ["name"] = "Parent", ["translation"] = new JsonArray(0, 2, 0), ["children"] = new JsonArray(1, 2) },
            new JsonObject { ["name"] = "Quad", ["mesh"] = 0, ["scale"] = new JsonArray(2, 2, 2) },
            new JsonObject { ["name"] = "Eye", ["camera"] = 0, ["translation"] = new JsonArray(0, 0, 5) });
        b.Root["meshes"] = new JsonArray(new JsonObject
        {
            ["name"] = "quad mesh",
            ["primitives"] = new JsonArray(new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = positions, ["TEXCOORD_0"] = uv }, ["indices"] = indices, ["material"] = 0 }),
        });
        b.Root["materials"] = new JsonArray(new JsonObject
        {
            ["name"] = "Paint",
            ["doubleSided"] = true,
            ["alphaMode"] = "MASK",
            ["alphaCutoff"] = 0.25,
            ["pbrMetallicRoughness"] = new JsonObject
            {
                ["baseColorFactor"] = new JsonArray(0.5, 0.25, 1.0, 1.0),
                ["metallicFactor"] = 0.0,
                ["roughnessFactor"] = 0.75,
                ["baseColorTexture"] = new JsonObject { ["index"] = 0 },
            },
            ["emissiveFactor"] = new JsonArray(0.1, 0.2, 0.3),
        });
        b.Root["textures"] = new JsonArray(new JsonObject { ["source"] = 0, ["sampler"] = 0 });
        b.Root["samplers"] = new JsonArray(new JsonObject { ["wrapS"] = 33071, ["wrapT"] = 33648 });
        b.Root["images"] = new JsonArray(image);
        b.Root["cameras"] = new JsonArray(new JsonObject { ["type"] = "perspective", ["perspective"] = new JsonObject { ["yfov"] = 0.5, ["aspectRatio"] = 2.0, ["znear"] = 0.1, ["zfar"] = 100 } });
        b.Root["animations"] = new JsonArray(new JsonObject
        {
            ["channels"] = new JsonArray(new JsonObject { ["sampler"] = 0, ["target"] = new JsonObject { ["node"] = 1, ["path"] = "translation" } }),
            ["samplers"] = new JsonArray(new JsonObject { ["input"] = times, ["output"] = translations, ["interpolation"] = "LINEAR" }),
        });
        return b;
    }
}
