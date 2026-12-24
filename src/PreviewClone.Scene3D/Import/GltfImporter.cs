using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Scene3D.Import;

/// <summary>
/// Imports glTF 2.0 (<c>.gltf</c> with external or data-URI buffers and images, and <c>.glb</c>) (M4-DESIGN §4): meshes
/// (triangles, strips and fans; quantized attributes), metallic-roughness materials with textures, alpha modes,
/// <c>KHR_texture_transform</c> and <c>KHR_materials_emissive_strength</c>, the node hierarchy, perspective and
/// orthographic cameras, and the first animation's TRS channels sampled at 24 time codes per second. Skins are shown in
/// their rest pose (the bind-pose vertices under the mesh node). Texture coordinates are flipped to USD's bottom-left
/// origin (<c>st = (u, 1 - v)</c>). External URIs must be relative to the file (absolute, UNC, device and URL references
/// are refused with a warning); data URIs are allowed. Every offset, count and index is bounds-checked; malformed
/// input throws <see cref="InvalidDataException"/>.
/// </summary>
internal static class GltfImporter
{
    /// <summary>Time codes per second used to sample animations.</summary>
    public const double SampleRate = 24;

    private const string Format = "glTF";
    private const int MaxSamplesPerScene = 200_000;

    /// <summary>The most decoded accessor data (bytes) one import may produce; shared accessors count once.</summary>
    private const long MaxDecodedBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>The most values of accessors without a bufferView (zeros, not backed by file bytes) one import may produce.</summary>
    private const long MaxZeroValues = 1L << 25;
    private const int MaxNodeDepth = 256;
    private static readonly string[] SupportedRequiredExtensions =
        ["KHR_texture_transform", "KHR_materials_emissive_strength", "KHR_mesh_quantization", "KHR_materials_unlit"];

    /// <summary>Imports a glTF or GLB file.</summary>
    /// <param name="data">The file bytes.</param>
    /// <param name="name">The document name.</param>
    /// <param name="baseDirectory">The folder of the file (for relative URIs), or <see langword="null"/> for streams.</param>
    /// <param name="budget">The budgets.</param>
    /// <param name="ct">Cancellation token (checked per node, primitive and accessor).</param>
    /// <returns>The scene.</returns>
    public static ImportedScene Import(byte[] data, string name, string? baseDirectory, SceneBudget budget, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ReadOnlyMemory<byte> json;
        byte[]? binChunk = null;
        if (data.Length >= 4 && data.AsSpan(0, 4).SequenceEqual("glTF"u8))
        {
            (json, binChunk) = ReadGlb(data);
        }
        else
        {
            var start = data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0;
            json = data.AsMemory(start);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            throw ImportHelpers.Invalid(Format, "the JSON is malformed (" + ex.Message + ").");
        }

        using (document)
        {
            try
            {
                return new Reader(document.RootElement, binChunk, baseDirectory, budget, name, ct).Read();
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException or KeyNotFoundException or IndexOutOfRangeException or ArgumentException)
            {
                throw ImportHelpers.Invalid(Format, ex.Message);
            }
        }
    }

    private static (ReadOnlyMemory<byte> Json, byte[]? Bin) ReadGlb(byte[] data)
    {
        if (data.Length < 20)
        {
            throw ImportHelpers.Invalid(Format, "the GLB header is truncated.");
        }

        var version = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        var length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8));
        if (version != 2)
        {
            throw ImportHelpers.Invalid(Format, $"GLB version {version} is not supported.");
        }

        if (length > data.Length || length < 20)
        {
            throw ImportHelpers.Invalid(Format, "the GLB length is wrong (truncated file?).");
        }

        ReadOnlyMemory<byte>? json = null;
        byte[]? bin = null;
        var offset = 12;
        while (offset + 8 <= length)
        {
            var chunkLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
            var chunkType = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
            offset += 8;
            if (chunkLength > length - offset)
            {
                throw ImportHelpers.Invalid(Format, "a GLB chunk is truncated.");
            }

            if (chunkType == 0x4E4F534A && json is null)
            {
                json = data.AsMemory(offset, (int)chunkLength);
            }
            else if (chunkType == 0x004E4942 && bin is null)
            {
                bin = data.AsSpan(offset, (int)chunkLength).ToArray();
            }

            offset += (int)((chunkLength + 3) & ~3u);
        }

        return (json ?? throw ImportHelpers.Invalid(Format, "the GLB JSON chunk is missing."), bin);
    }

    private sealed class Reader
    {
        private delegate void SparseElement(long target, ReadOnlySpan<byte> element);

        private readonly JsonElement _root;
        private readonly byte[]? _bin;
        private readonly string? _baseDirectory;
        private readonly SceneBudget _budget;
        private readonly string _name;
        private readonly Dictionary<int, byte[]> _buffers = [];
        private readonly Dictionary<int, byte[]?> _images = [];
        private readonly Dictionary<int, string> _materialPaths = [];
        private readonly Dictionary<int, bool> _materialDoubleSided = [];
        private readonly Dictionary<int, List<Primitive>> _meshes = [];
        private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<JsonElement>> _arrays = new(StringComparer.Ordinal);
        private readonly Dictionary<(int Accessor, AttributeKind Kind), System.Array> _attributes = [];
        private readonly Dictionary<int, (uint[] Indices, uint Max)> _indexAccessors = [];
        private readonly CancellationToken _ct;
        private long _textureBytes;
        private long _triangles;
        private long _vertices;
        private long _decodedBytes;
        private long _zeroValues;
        private ImportedScene _scene = null!;

        public Reader(JsonElement root, byte[]? bin, string? baseDirectory, SceneBudget budget, string name, CancellationToken ct)
        {
            _ct = ct;
            _root = root;
            _bin = bin;
            _baseDirectory = baseDirectory;
            _budget = budget;
            _name = name;
        }

        public ImportedScene Read()
        {
            if (_root.ValueKind != JsonValueKind.Object)
            {
                throw ImportHelpers.Invalid(Format, "the root is not an object.");
            }

            var version = _root.TryGetProperty("asset", out var asset) && asset.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (version is null || !version.StartsWith('2'))
            {
                throw ImportHelpers.Invalid(Format, $"asset version \"{version}\" is not 2.x.");
            }

            if (_root.TryGetProperty("extensionsRequired", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                foreach (var extension in required.EnumerateArray())
                {
                    var id = extension.GetString() ?? string.Empty;
                    if (!SupportedRequiredExtensions.Contains(id))
                    {
                        throw new NotSupportedException($"This glTF file needs the {id} extension, which Preview Clone does not support.");
                    }
                }
            }

            _scene = new ImportedScene(Format3D.Gltf, UpAxis.Y, 1.0);
            var root = _scene.AddNode(ScenePath.Root, Path.GetFileNameWithoutExtension(_name), "Xform", Matrix4x4.Identity);
            var animation = ReadAnimation();
            var visited = new HashSet<int>();
            foreach (var nodeIndex in SceneRoots())
            {
                AddNode(nodeIndex, root.Path, visited, animation, 0);
            }

            if (animation.Count > 0)
            {
                _scene.StartTimeCode = 0;
                _scene.TimeCodesPerSecond = SampleRate;
                _scene.EndTimeCode = animation.Values.Max(static a => a.TimeCodes[^1]);
            }

            return _scene;
        }

        private IEnumerable<int> SceneRoots()
        {
            var scenes = Array("scenes");
            if (scenes.Count > 0)
            {
                var sceneIndex = _root.TryGetProperty("scene", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
                var scene = scenes[Check(sceneIndex, scenes.Count, "scene")];
                return scene.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
                    ? nodes.EnumerateArray().Select(static n => n.GetInt32()).ToArray()
                    : [];
            }

            var all = Array("nodes");
            var children = new HashSet<int>();
            foreach (var node in all)
            {
                if (node.TryGetProperty("children", out var c) && c.ValueKind == JsonValueKind.Array)
                {
                    foreach (var child in c.EnumerateArray())
                    {
                        children.Add(child.GetInt32());
                    }
                }
            }

            return Enumerable.Range(0, all.Count).Where(i => !children.Contains(i)).ToArray();
        }

        private void AddNode(int index, string parentPath, HashSet<int> visited, Dictionary<int, NodeAnimation> animation, int depth)
        {
            _ct.ThrowIfCancellationRequested();
            var nodes = Array("nodes");
            Check(index, nodes.Count, "node");
            if (!visited.Add(index) || depth > MaxNodeDepth)
            {
                throw ImportHelpers.Invalid(Format, $"node {index} is part of a cycle or nested too deeply.");
            }

            var node = nodes[index];
            var local = NodeLocal(node);
            var added = _scene.AddNode(parentPath, Str(node, "name") ?? $"Node_{index}", "Xform", local, animation.GetValueOrDefault(index));
            if (node.TryGetProperty("mesh", out var meshIndex) && meshIndex.ValueKind == JsonValueKind.Number)
            {
                if (node.TryGetProperty("skin", out _))
                {
                    WarnOnce("Skinned meshes are shown in their rest pose.");
                }

                AddMesh(meshIndex.GetInt32(), added.Path);
            }

            if (node.TryGetProperty("camera", out var cameraIndex) && cameraIndex.ValueKind == JsonValueKind.Number)
            {
                AddCamera(cameraIndex.GetInt32(), added.Path);
            }

            if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in children.EnumerateArray())
                {
                    AddNode(child.GetInt32(), added.Path, visited, animation, depth + 1);
                }
            }
        }

        private static Matrix4x4 NodeLocal(JsonElement node)
        {
            if (node.TryGetProperty("matrix", out var matrix))
            {
                var m = Floats(matrix, 16);
                var result = new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
                return IsFinite(result) ? result : throw new InvalidOperationException("a node matrix is not finite.");
            }

            var (t, r, s) = NodeTrs(node);
            return Compose(t, r, s);
        }

        private static (Vector3 T, Quaternion R, Vector3 S) NodeTrs(JsonElement node)
        {
            if (node.TryGetProperty("matrix", out _))
            {
                return Matrix4x4.Decompose(NodeLocal(node), out var scale, out var rotation, out var translation)
                    ? (translation, rotation, scale)
                    : (Vector3.Zero, Quaternion.Identity, Vector3.One);
            }

            var t = node.TryGetProperty("translation", out var tr) ? ToVector3(Floats(tr, 3)) : Vector3.Zero;
            var r = node.TryGetProperty("rotation", out var ro) ? ToQuaternion(Floats(ro, 4)) : Quaternion.Identity;
            var s = node.TryGetProperty("scale", out var sc) ? ToVector3(Floats(sc, 3)) : Vector3.One;
            return (t, r, s);
        }

        private static Matrix4x4 Compose(Vector3 t, Quaternion r, Vector3 s)
        {
            var length = r.Length();
            r = length > 1e-12f && float.IsFinite(length) ? Quaternion.Normalize(r) : Quaternion.Identity;
            var m = Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(t);
            return IsFinite(m) ? m : throw new InvalidOperationException("a node transform is not finite.");
        }

        private void AddMesh(int meshIndex, string nodePath)
        {
            var meshes = Array("meshes");
            Check(meshIndex, meshes.Count, "mesh");
            var mesh = meshes[meshIndex];
            if (!_meshes.TryGetValue(meshIndex, out var primitives))
            {
                primitives = ReadPrimitives(mesh, meshIndex);
                _meshes[meshIndex] = primitives;
            }

            var meshName = Str(mesh, "name") ?? "Mesh";
            for (var i = 0; i < primitives.Count; i++)
            {
                var primitive = primitives[i];
                var triangles = primitive.Indices.Length / 3;
                if (_budget.CheckTriangles(_triangles + triangles) is { } violation)
                {
                    WarnOnce(violation.Message + " Remaining meshes were skipped.");
                    return;
                }

                if (_budget.CheckVertices(_vertices + primitive.Positions.Length) is { } vertexViolation)
                {
                    WarnOnce(vertexViolation.Message + " Remaining meshes were skipped.");
                    return;
                }

                _triangles += triangles;
                _vertices += primitive.Positions.Length;
                var prim = _scene.AddNode(nodePath, primitives.Count > 1 ? $"{meshName}_{i}" : meshName, "Mesh", Matrix4x4.Identity);
                var materialPath = primitive.Material is { } m ? MaterialPath(m) : null;
                var doubleSided = primitive.Material is { } dm && _materialDoubleSided.GetValueOrDefault(dm);
                _scene.Meshes.Add(new SceneMesh(
                    prim.Path,
                    primitive.Positions,
                    primitive.Indices,
                    [new MeshPart(0, primitive.Indices.Length, materialPath)],
                    primitive.Normals,
                    primitive.Uv,
                    primitive.Tangents,
                    primitive.Colors,
                    doubleSided));
            }
        }

        private List<Primitive> ReadPrimitives(JsonElement mesh, int meshIndex)
        {
            var result = new List<Primitive>();
            if (!mesh.TryGetProperty("primitives", out var primitives) || primitives.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            long meshTriangles = 0;
            long meshVertices = 0;
            foreach (var primitive in primitives.EnumerateArray())
            {
                _ct.ThrowIfCancellationRequested();
                var mode = Int(primitive, "mode", 4);
                if (mode is < 4 or > 6)
                {
                    WarnOnce("Point and line primitives are not shown.");
                    continue;
                }

                if (!primitive.TryGetProperty("attributes", out var attributes) || !attributes.TryGetProperty("POSITION", out var positionAccessor))
                {
                    continue;
                }

                if (primitive.TryGetProperty("targets", out _))
                {
                    WarnOnce("Morph targets are shown in their base shape.");
                }

                // Primitives often share one large vertex buffer: every accessor is decoded once.
                var positions = Attribute(positionAccessor.GetInt32(), AttributeKind.Position, index =>
                {
                    var values = ToVector3s(ReadAccessor(index, 3));
                    foreach (var p in values)
                    {
                        if (!ImportHelpers.IsFinite(p))
                        {
                            throw new InvalidOperationException($"mesh {meshIndex} has a non-finite position.");
                        }
                    }

                    return values;
                });
                var vertexCount = positions.Length;
                var normals = attributes.TryGetProperty("NORMAL", out var n) ? Attribute(n.GetInt32(), AttributeKind.Vector3, index => ToVector3s(ReadAccessor(index, 3))) : null;
                var uv = attributes.TryGetProperty("TEXCOORD_0", out var t) ? Attribute(t.GetInt32(), AttributeKind.Uv, index => ToFlippedUv(ReadAccessor(index, 2))) : null;
                var tangents = attributes.TryGetProperty("TANGENT", out var tg) ? Attribute(tg.GetInt32(), AttributeKind.Vector4, index => ToVector4s(ReadAccessor(index, 4), 4)) : null;
                Vector4[]? colors = null;
                if (attributes.TryGetProperty("COLOR_0", out var c))
                {
                    var components = ComponentCount(Array("accessors")[Check(c.GetInt32(), Array("accessors").Count, "accessor")]);
                    colors = Attribute(c.GetInt32(), AttributeKind.Vector4, index => ToVector4s(ReadAccessor(index, components), components));
                }

                uint[] indices;
                if (primitive.TryGetProperty("indices", out var indexAccessor))
                {
                    indices = ReadIndices(indexAccessor.GetInt32(), vertexCount);
                }
                else
                {
                    ChargeDecoded(vertexCount, sizeof(uint));
                    indices = new uint[vertexCount];
                    for (var i = 0; i < vertexCount; i++)
                    {
                        indices[i] = (uint)i;
                    }
                }

                if (mode != 4)
                {
                    ChargeDecoded(Math.Max(0L, indices.Length - 2) * 3, sizeof(uint));
                }

                indices = Triangulate(indices, mode);
                if (indices.Length == 0)
                {
                    continue;
                }

                if (normals is not null && normals.Length != vertexCount
                    || uv is not null && uv.Length != vertexCount
                    || tangents is not null && tangents.Length != vertexCount
                    || colors is not null && colors.Length != vertexCount)
                {
                    throw new InvalidOperationException($"mesh {meshIndex} has attributes of different lengths.");
                }

                // The renderers hold one vertex buffer per primitive: keep only the vertices this primitive uses.
                if (indices.Length < vertexCount)
                {
                    ChargeDecoded(indices.Length, 5 * sizeof(uint));
                    (indices, var used) = Compact(indices);
                    positions = Gather(positions, used);
                    normals = normals is null ? null : Gather(normals, used);
                    uv = uv is null ? null : Gather(uv, used);
                    tangents = tangents is null ? null : Gather(tangents, used);
                    colors = colors is null ? null : Gather(colors, used);
                    vertexCount = positions.Length;
                }

                // Past a budget the remaining primitives are left out (AddMesh stops there with the warning): never build them.
                meshTriangles += indices.Length / 3;
                meshVertices += vertexCount;
                if (normals is null)
                {
                    ChargeDecoded(vertexCount, 3 * sizeof(float));
                    normals = ImportHelpers.ComputeVertexNormals(positions, indices);
                }

                int? material = primitive.TryGetProperty("material", out var mat) && mat.ValueKind == JsonValueKind.Number ? mat.GetInt32() : null;
                result.Add(new Primitive(positions, normals, uv, tangents, colors, indices, material));
                if (_budget.CheckTriangles(meshTriangles) is not null || _budget.CheckVertices(meshVertices) is not null)
                {
                    break;
                }
            }

            return result;
        }

        private T[] Attribute<T>(int accessor, AttributeKind kind, Func<int, T[]> read)
        {
            if (_attributes.TryGetValue((accessor, kind), out var cached))
            {
                return (T[])cached;
            }

            var values = read(accessor);
            _attributes[(accessor, kind)] = values;
            return values;
        }

        /// <summary>Counts decoded data against <see cref="MaxDecodedBytes"/> before it is allocated.</summary>
        private void ChargeDecoded(long count, int elementBytes)
        {
            _ct.ThrowIfCancellationRequested();
            _decodedBytes += count * elementBytes;
            if (_decodedBytes > MaxDecodedBytes)
            {
                throw new InvalidOperationException($"its geometry needs more than {MaxDecodedBytes / (1024 * 1024 * 1024)} GB of memory.");
            }
        }

        private static (uint[] Indices, uint[] Used) Compact(uint[] indices)
        {
            var map = new Dictionary<uint, uint>();
            var used = new List<uint>();
            var result = new uint[indices.Length];
            for (var i = 0; i < indices.Length; i++)
            {
                if (!map.TryGetValue(indices[i], out var target))
                {
                    target = (uint)used.Count;
                    map.Add(indices[i], target);
                    used.Add(indices[i]);
                }

                result[i] = target;
            }

            return (result, [.. used]);
        }

        private static T[] Gather<T>(T[] values, uint[] used)
        {
            var result = new T[used.Length];
            for (var i = 0; i < used.Length; i++)
            {
                result[i] = values[used[i]];
            }

            return result;
        }

        private static uint[] Triangulate(uint[] indices, int mode)
        {
            if (mode == 4)
            {
                return indices.Length % 3 == 0 ? indices : indices[..(indices.Length - (indices.Length % 3))];
            }

            if (indices.Length < 3)
            {
                return [];
            }

            var result = new uint[(indices.Length - 2) * 3];
            for (var i = 0; i < indices.Length - 2; i++)
            {
                if (mode == 5)
                {
                    var even = (i & 1) == 0;
                    result[i * 3] = indices[i];
                    result[(i * 3) + 1] = even ? indices[i + 1] : indices[i + 2];
                    result[(i * 3) + 2] = even ? indices[i + 2] : indices[i + 1];
                }
                else
                {
                    result[i * 3] = indices[0];
                    result[(i * 3) + 1] = indices[i + 1];
                    result[(i * 3) + 2] = indices[i + 2];
                }
            }

            return result;
        }

        private string MaterialPath(int index)
        {
            if (_materialPaths.TryGetValue(index, out var existing))
            {
                return existing;
            }

            var materials = Array("materials");
            var json = materials[Check(index, materials.Count, "material")];
            var path = _scene.AllocateMaterialPath(Str(json, "name") ?? $"Material_{index}");
            _materialPaths[index] = path;
            _materialDoubleSided[index] = json.TryGetProperty("doubleSided", out var ds) && ds.ValueKind == JsonValueKind.True;

            var material = new ScenePbrMaterial(path) { BaseColor = new Vector3(1f), Roughness = 1f, Metallic = 1f };
            var baseAlpha = 1f;
            if (json.TryGetProperty("pbrMetallicRoughness", out var pbr))
            {
                if (pbr.TryGetProperty("baseColorFactor", out var bcf))
                {
                    var f = Floats(bcf, 4);
                    material = material with { BaseColor = new Vector3(Unit(f[0]), Unit(f[1]), Unit(f[2])) };
                    baseAlpha = Unit(f[3]);
                }

                material = material with
                {
                    Metallic = Unit(Float(pbr, "metallicFactor", 1f)),
                    Roughness = Unit(Float(pbr, "roughnessFactor", 1f)),
                };

                // glTF multiplies every texture by its factor; a UsdUVTexture-style scale carries the factor to the renderers.
                material = material with
                {
                    BaseColorTexture = Texture(pbr, "baseColorTexture", path, "BaseColor", TextureColorSpace.Srgb, new Vector4(material.BaseColor, baseAlpha)),
                    MetallicRoughnessTexture = Texture(pbr, "metallicRoughnessTexture", path, "MetallicRoughness", TextureColorSpace.Raw, new Vector4(1f, material.Roughness, material.Metallic, 1f)),
                };
            }

            var emissive = json.TryGetProperty("emissiveFactor", out var ef) ? ToVector3(Floats(ef, 3)) : Vector3.Zero;
            if (json.TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty("KHR_materials_emissive_strength", out var strength))
            {
                emissive *= Math.Max(0f, Float(strength, "emissiveStrength", 1f));
            }

            emissive = Vector3.Max(emissive, Vector3.Zero);
            material = material with
            {
                Emissive = emissive,
                EmissiveTexture = Texture(json, "emissiveTexture", path, "Emissive", TextureColorSpace.Srgb, new Vector4(emissive, 1f)),
                NormalTexture = Texture(json, "normalTexture", path, "Normal", TextureColorSpace.Raw),
                OcclusionTexture = Texture(json, "occlusionTexture", path, "Occlusion", TextureColorSpace.Raw),
            };

            switch (Str(json, "alphaMode") ?? "OPAQUE")
            {
                case "MASK":
                    material = material with { Opacity = baseAlpha, OpacityThreshold = Unit(Float(json, "alphaCutoff", 0.5f)), OpacityTexture = material.BaseColorTexture, OpacityChannel = TextureChannel.Alpha };
                    break;
                case "BLEND":
                    material = material with { Opacity = baseAlpha, OpacityTexture = material.BaseColorTexture, OpacityChannel = TextureChannel.Alpha };
                    break;
            }

            _scene.Materials.Add(material);
            return path;
        }

        private SceneTexture? Texture(JsonElement owner, string property, string materialPath, string slot, TextureColorSpace colorSpace, Vector4? factor = null)
        {
            if (!owner.TryGetProperty(property, out var info) || !info.TryGetProperty("index", out var indexElement))
            {
                return null;
            }

            var textures = Array("textures");
            var texture = textures[Check(indexElement.GetInt32(), textures.Count, "texture")];
            if (Int(info, "texCoord", 0) != 0)
            {
                WarnOnce("Textures on a second UV set are shown with the first UV set.");
            }

            if (!texture.TryGetProperty("source", out var sourceElement))
            {
                return null;
            }

            var imageIndex = sourceElement.GetInt32();
            var bytes = Image(imageIndex, out var assetName);
            if (bytes is null)
            {
                return null;
            }

            var wrapS = TextureWrap.Repeat;
            var wrapT = TextureWrap.Repeat;
            if (texture.TryGetProperty("sampler", out var samplerIndex))
            {
                var samplers = Array("samplers");
                var sampler = samplers[Check(samplerIndex.GetInt32(), samplers.Count, "sampler")];
                wrapS = Wrap(Int(sampler, "wrapS", 10497));
                wrapT = Wrap(Int(sampler, "wrapT", 10497));
            }

            var transform = TextureTransform2D.Identity;
            if (info.TryGetProperty("extensions", out var ext) && ext.TryGetProperty("KHR_texture_transform", out var tt))
            {
                var offset = tt.TryGetProperty("offset", out var o) ? Floats(o, 2) : [0f, 0f];
                var scale = tt.TryGetProperty("scale", out var s) ? Floats(s, 2) : [1f, 1f];
                var rotation = Float(tt, "rotation", 0f);

                // glTF's v axis points down; with st = (u, 1 - v) the offset moves to 1 - oy - sy and the rotation reverses.
                transform = new TextureTransform2D(new Vector2(offset[0], 1f - offset[1] - scale[1]), -rotation * 180f / MathF.PI, new Vector2(scale[0], scale[1]));
            }

            return new SceneTexture($"{materialPath}/{slot}", assetName, () => bytes, wrapS, wrapT, factor, uvSet: "st", sourceColorSpace: colorSpace)
            {
                UvTransform = transform,
            };
        }

        private static TextureWrap Wrap(int mode) => mode switch
        {
            33071 => TextureWrap.Clamp,
            33648 => TextureWrap.Mirror,
            _ => TextureWrap.Repeat,
        };

        private byte[]? Image(int index, out string assetName)
        {
            var images = Array("images");
            var image = images[Check(index, images.Count, "image")];
            var mime = Str(image, "mimeType");
            var uri = Str(image, "uri");
            var extension = mime switch
            {
                "image/jpeg" => ".jpg",
                "image/png" => ".png",
                "image/webp" => ".webp",
                "image/ktx2" => ".ktx2",
                _ => null,
            };
            if (uri is not null && !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                extension ??= Path.GetExtension(Uri.UnescapeDataString(uri));
            }

            assetName = $"image{index}{(string.IsNullOrEmpty(extension) ? ".png" : extension)}";
            if (_images.TryGetValue(index, out var cached))
            {
                return cached;
            }

            byte[]? bytes = null;
            if (uri is not null)
            {
                bytes = LoadUri(uri, "image");
            }
            else if (image.TryGetProperty("bufferView", out var view))
            {
                var (buffer, offset, length, _) = BufferView(view.GetInt32());
                bytes = buffer.AsSpan(offset, length).ToArray();
            }

            if (bytes is not null && _budget.CheckTextureBytes(_textureBytes + bytes.LongLength) is { } violation)
            {
                WarnOnce(violation.Message + " Remaining textures were skipped.");
                bytes = null;
            }

            _textureBytes += bytes?.LongLength ?? 0;
            _images[index] = bytes;
            return bytes;
        }

        private byte[]? LoadUri(string uri, string what)
        {
            if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = uri.IndexOf(',', StringComparison.Ordinal);
                if (comma < 0 || !uri.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"a {what} data URI is not base64.");
                }

                return Convert.FromBase64String(uri[(comma + 1)..]);
            }

            var relative = Uri.UnescapeDataString(uri).Replace('/', Path.DirectorySeparatorChar);
            var refused = relative.Contains(':', StringComparison.Ordinal)
                || relative.StartsWith(Path.DirectorySeparatorChar)
                || relative.StartsWith(Path.AltDirectorySeparatorChar)
                || Path.IsPathRooted(relative);
            if (refused || _baseDirectory is null)
            {
                _scene.Warnings.Add($"Skipped external {what} \"{uri}\" (only paths relative to the file are allowed).");
                return null;
            }

            var full = Path.GetFullPath(Path.Combine(_baseDirectory, relative));
            if (full.StartsWith(@"\\", StringComparison.Ordinal) && !_baseDirectory.StartsWith(@"\\", StringComparison.Ordinal))
            {
                _scene.Warnings.Add($"Skipped external {what} \"{uri}\" (network paths are not allowed).");
                return null;
            }

            if (!File.Exists(full))
            {
                _scene.Warnings.Add($"The {what} \"{uri}\" was not found.");
                return null;
            }

            if (new FileInfo(full).Length > ImportHelpers.MaxFileBytes)
            {
                throw new InvalidOperationException($"the {what} \"{uri}\" is too large.");
            }

            return File.ReadAllBytes(full);
        }

        private byte[] Buffer(int index)
        {
            if (_buffers.TryGetValue(index, out var cached))
            {
                return cached;
            }

            var buffers = Array("buffers");
            var buffer = buffers[Check(index, buffers.Count, "buffer")];
            var byteLength = Long(buffer, "byteLength", -1);
            var uri = Str(buffer, "uri");
            byte[]? bytes;
            if (uri is null)
            {
                bytes = index == 0 ? _bin : null;
                if (bytes is null)
                {
                    throw new InvalidOperationException($"buffer {index} has no data.");
                }
            }
            else
            {
                bytes = LoadUri(uri, "buffer") ?? throw new InvalidOperationException($"buffer {index} (\"{uri}\") could not be loaded.");
            }

            if (byteLength < 0 || byteLength > bytes.LongLength)
            {
                throw new InvalidOperationException($"buffer {index} is shorter than its byteLength.");
            }

            _buffers[index] = bytes;
            return bytes;
        }

        private (byte[] Buffer, int Offset, int Length, int Stride) BufferView(int index)
        {
            var views = Array("bufferViews");
            var view = views[Check(index, views.Count, "bufferView")];
            var buffer = Buffer(Int(view, "buffer", -1));
            var offset = Long(view, "byteOffset", 0);
            var length = Long(view, "byteLength", -1);
            if (offset < 0 || length < 0 || offset + length > buffer.LongLength)
            {
                throw new InvalidOperationException($"bufferView {index} is outside its buffer.");
            }

            var stride = Int(view, "byteStride", 0);
            if (stride is < 0 or > 252)
            {
                throw new InvalidOperationException($"bufferView {index} has an invalid stride.");
            }

            return (buffer, (int)offset, (int)length, stride);
        }

        private float[] ReadAccessor(int index, int expectedComponents)
        {
            var accessors = Array("accessors");
            var accessor = accessors[Check(index, accessors.Count, "accessor")];
            var components = ComponentCount(accessor);
            if (components != expectedComponents)
            {
                throw new InvalidOperationException($"accessor {index} has {components} components, expected {expectedComponents}.");
            }

            var count = Long(accessor, "count", -1);
            if (count is < 0 or > 1L << 28)
            {
                throw new InvalidOperationException($"accessor {index} has an invalid count.");
            }

            var componentType = Int(accessor, "componentType", 0);
            var normalized = accessor.TryGetProperty("normalized", out var norm) && norm.ValueKind == JsonValueKind.True;
            float[] result;
            if (accessor.TryGetProperty("bufferView", out var viewIndex))
            {
                var (buffer, viewOffset, viewLength, stride) = BufferView(viewIndex.GetInt32());
                var size = ComponentSize(componentType);
                var elementSize = size * components;
                stride = stride == 0 ? elementSize : stride;
                var offset = Long(accessor, "byteOffset", 0);
                if (stride < elementSize || offset < 0 || (count > 0 && offset + (stride * (count - 1)) + elementSize > viewLength))
                {
                    throw new InvalidOperationException($"accessor {index} is outside its bufferView.");
                }

                ChargeDecoded(count * components, 2 * sizeof(float)); // the values and the typed array made from them
                result = new float[count * components];
                for (long i = 0; i < count; i++)
                {
                    var element = buffer.AsSpan((int)(viewOffset + offset + (stride * i)), elementSize);
                    for (var c = 0; c < components; c++)
                    {
                        result[(i * components) + c] = ReadComponent(element[(c * size)..], componentType, normalized);
                    }
                }
            }
            else
            {
                ChargeZeros(count * components, index);
                _ = ComponentSize(componentType);
                result = new float[count * components];
            }

            if (accessor.TryGetProperty("sparse", out var sparse))
            {
                ApplySparse(sparse, result, components, count, index);
            }

            return result;
        }

        /// <summary>
        /// Without a bufferView an accessor is all zeros (plus sparse values): no file bytes justify its size, so the total
        /// over the whole file is bounded.
        /// </summary>
        private void ChargeZeros(long values, int accessorIndex)
        {
            _zeroValues += values;
            if (_zeroValues > MaxZeroValues)
            {
                throw new InvalidOperationException($"accessor {accessorIndex} has no data and is too large.");
            }

            ChargeDecoded(values, 2 * sizeof(float));
        }

        private void ApplySparse(JsonElement sparse, float[] result, int components, long count, int accessorIndex)
        {
            var accessor = Array("accessors")[accessorIndex];
            var componentType = Int(accessor, "componentType", 0);
            var componentSize = ComponentSize(componentType);
            var normalized = accessor.TryGetProperty("normalized", out var norm) && norm.ValueKind == JsonValueKind.True;
            VisitSparse(sparse, componentSize * components, count, accessorIndex, (target, element) =>
            {
                for (var c = 0; c < components; c++)
                {
                    result[(target * components) + c] = ReadComponent(element[(c * componentSize)..], componentType, normalized);
                }
            });
        }

        /// <summary>Validates the sparse part of an accessor and passes every replaced element to <paramref name="visit"/>.</summary>
        private void VisitSparse(JsonElement sparse, int valueSize, long count, int accessorIndex, SparseElement visit)
        {
            var sparseCount = Long(sparse, "count", -1);
            if (sparseCount < 0 || sparseCount > count || !sparse.TryGetProperty("indices", out var indices) || !sparse.TryGetProperty("values", out var values))
            {
                throw new InvalidOperationException($"accessor {accessorIndex} has invalid sparse data.");
            }

            var indexType = Int(indices, "componentType", 0);
            var indexSize = ComponentSize(indexType);
            var (indexBuffer, indexViewOffset, indexViewLength, _) = BufferView(Int(indices, "bufferView", -1));
            var indexOffset = Long(indices, "byteOffset", 0);
            var (valueBuffer, valueViewOffset, valueViewLength, _) = BufferView(Int(values, "bufferView", -1));
            var valueOffset = Long(values, "byteOffset", 0);
            if (indexOffset < 0 || valueOffset < 0 || indexOffset + (indexSize * sparseCount) > indexViewLength || valueOffset + (valueSize * sparseCount) > valueViewLength)
            {
                throw new InvalidOperationException($"accessor {accessorIndex} sparse data is outside its bufferView.");
            }

            for (long i = 0; i < sparseCount; i++)
            {
                long target = ReadUnsigned(indexBuffer.AsSpan((int)(indexViewOffset + indexOffset + (indexSize * i))), indexType);
                if (target >= count)
                {
                    throw new InvalidOperationException($"accessor {accessorIndex} has a sparse index out of range.");
                }

                visit(target, valueBuffer.AsSpan((int)(valueViewOffset + valueOffset + (valueSize * i)), valueSize));
            }
        }

        private uint[] ReadIndices(int accessorIndex, int vertexCount)
        {
            var accessors = Array("accessors");
            var accessor = accessors[Check(accessorIndex, accessors.Count, "accessor")];
            if (Int(accessor, "componentType", 0) is not (5121 or 5123 or 5125))
            {
                throw new InvalidOperationException($"index accessor {accessorIndex} has an invalid component type.");
            }

            if (!_indexAccessors.TryGetValue(accessorIndex, out var entry))
            {
                var indices = ReadUnsignedAccessor(accessorIndex, accessor);
                entry = (indices, indices.Length == 0 ? 0 : indices.Max());
                _indexAccessors[accessorIndex] = entry;
            }

            if (entry.Indices.Length > 0 && entry.Max >= vertexCount)
            {
                throw new InvalidOperationException($"index {entry.Max} is out of range for {vertexCount} vertices.");
            }

            return entry.Indices;
        }

        /// <summary>Reads an index accessor exactly (a float holds integers only up to 2^24).</summary>
        private uint[] ReadUnsignedAccessor(int index, JsonElement accessor)
        {
            if (ComponentCount(accessor) != 1)
            {
                throw new InvalidOperationException($"index accessor {index} is not a SCALAR accessor.");
            }

            var count = Long(accessor, "count", -1);
            if (count < 0 || _budget.CheckTriangles(count / 3) is not null)
            {
                throw new InvalidOperationException($"index accessor {index} has an invalid count or more triangles than can be shown.");
            }

            var componentType = Int(accessor, "componentType", 0);
            var size = ComponentSize(componentType);
            if (!accessor.TryGetProperty("bufferView", out var viewIndex))
            {
                ChargeZeros(count, index);
                return ApplySparseIndices(new uint[count]);
            }

            var (buffer, viewOffset, viewLength, stride) = BufferView(viewIndex.GetInt32());
            stride = stride == 0 ? size : stride;
            var offset = Long(accessor, "byteOffset", 0);
            if (stride < size || offset < 0 || (count > 0 && offset + (stride * (count - 1)) + size > viewLength))
            {
                throw new InvalidOperationException($"accessor {index} is outside its bufferView.");
            }

            ChargeDecoded(count, sizeof(uint));
            var result = new uint[count];
            for (long i = 0; i < count; i++)
            {
                result[i] = ReadUnsigned(buffer.AsSpan((int)(viewOffset + offset + (stride * i)), size), componentType);
            }

            return ApplySparseIndices(result);

            uint[] ApplySparseIndices(uint[] target)
            {
                if (accessor.TryGetProperty("sparse", out var sparse))
                {
                    VisitSparse(sparse, size, count, index, (at, element) => target[at] = ReadUnsigned(element, componentType));
                }

                return target;
            }
        }

        private static uint ReadUnsigned(ReadOnlySpan<byte> bytes, int componentType) => componentType switch
        {
            5121 => bytes[0],
            5123 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
            5125 => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
            _ => throw new InvalidOperationException($"component type {componentType} is invalid for indices."),
        };

        private static float ReadComponent(ReadOnlySpan<byte> bytes, int componentType, bool normalized) => componentType switch
        {
            5120 => normalized ? Math.Max((sbyte)bytes[0] / 127f, -1f) : (sbyte)bytes[0],
            5121 => normalized ? bytes[0] / 255f : bytes[0],
            5122 => normalized ? Math.Max(BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32767f, -1f) : BinaryPrimitives.ReadInt16LittleEndian(bytes),
            5123 => normalized ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) / 65535f : BinaryPrimitives.ReadUInt16LittleEndian(bytes),
            5125 => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
            5126 => BinaryPrimitives.ReadSingleLittleEndian(bytes),
            _ => throw new InvalidOperationException($"component type {componentType} is invalid."),
        };

        private static int ComponentSize(int componentType) => componentType switch
        {
            5120 or 5121 => 1,
            5122 or 5123 => 2,
            5125 or 5126 => 4,
            _ => throw new InvalidOperationException($"component type {componentType} is invalid."),
        };

        private static int ComponentCount(JsonElement accessor) => Str(accessor, "type") switch
        {
            "SCALAR" => 1,
            "VEC2" => 2,
            "VEC3" => 3,
            "VEC4" => 4,
            "MAT2" => 4,
            "MAT3" => 9,
            "MAT4" => 16,
            var type => throw new InvalidOperationException($"accessor type \"{type}\" is invalid."),
        };

        private void AddCamera(int index, string nodePath)
        {
            var cameras = Array("cameras");
            var json = cameras[Check(index, cameras.Count, "camera")];
            var prim = _scene.AddNode(nodePath, Str(json, "name") ?? "Camera", "Camera", Matrix4x4.Identity);
            var camera = new SceneCamera(prim.Path);
            if (Str(json, "type") == "orthographic" && json.TryGetProperty("orthographic", out var ortho))
            {
                var xmag = Math.Max(Math.Abs(Float(ortho, "xmag", 1f)), 1e-4f);
                var ymag = Math.Max(Math.Abs(Float(ortho, "ymag", 1f)), 1e-4f);
                var near = Math.Max(Float(ortho, "znear", 0.01f), 1e-4f);
                camera = camera with
                {
                    Projection = CameraProjection.Orthographic,
                    HorizontalApertureMm = 2000.0 * xmag,
                    VerticalApertureMm = 2000.0 * ymag,
                    ClippingNear = near,
                    ClippingFar = Math.Max(Float(ortho, "zfar", 1000f), near * 2),
                };
            }
            else if (json.TryGetProperty("perspective", out var perspective))
            {
                var yfov = Math.Clamp(Float(perspective, "yfov", 0.8f), 0.001f, 3.1f);
                var aspect = Math.Clamp(Float(perspective, "aspectRatio", 1.5f), 0.01f, 100f);
                const double VerticalAperture = 24.0;
                var near = Math.Max(Float(perspective, "znear", 0.01f), 1e-5f);
                var far = perspective.TryGetProperty("zfar", out var zf) && zf.ValueKind == JsonValueKind.Number ? Math.Max(zf.GetSingle(), near * 2) : 1_000_000f;
                camera = camera with
                {
                    VerticalApertureMm = VerticalAperture,
                    HorizontalApertureMm = VerticalAperture * aspect,
                    FocalLengthMm = VerticalAperture / (2.0 * Math.Tan(yfov / 2.0)),
                    ClippingNear = near,
                    ClippingFar = far,
                };
            }

            _scene.Cameras.Add(camera);
        }

        private Dictionary<int, NodeAnimation> ReadAnimation()
        {
            var result = new Dictionary<int, NodeAnimation>();
            var animations = Array("animations");
            if (animations.Count == 0)
            {
                return result;
            }

            if (animations.Count > 1)
            {
                _scene.Warnings.Add($"The file has {animations.Count} animations; the first one is shown.");
            }

            var animation = animations[0];
            if (!animation.TryGetProperty("channels", out var channels) || !animation.TryGetProperty("samplers", out var samplers)
                || channels.ValueKind != JsonValueKind.Array || samplers.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            var samplerList = samplers.EnumerateArray().ToArray();
            var tracks = new Dictionary<int, NodeTracks>();
            var maxTime = 0f;
            foreach (var channel in channels.EnumerateArray())
            {
                if (!channel.TryGetProperty("target", out var target) || !target.TryGetProperty("node", out var nodeElement))
                {
                    continue;
                }

                var pathName = Str(target, "path");
                if (pathName is not ("translation" or "rotation" or "scale"))
                {
                    WarnOnce("Only translation, rotation and scale animation is shown.");
                    continue;
                }

                var sampler = samplerList[Check(Int(channel, "sampler", -1), samplerList.Length, "animation sampler")];
                var times = ReadAccessor(Int(sampler, "input", -1), 1);
                var components = pathName == "rotation" ? 4 : 3;
                var values = ReadAccessor(Int(sampler, "output", -1), components);
                var interpolation = Str(sampler, "interpolation") ?? "LINEAR";
                var stride = interpolation == "CUBICSPLINE" ? 3 : 1;
                if (times.Length == 0 || values.Length != times.Length * components * stride)
                {
                    throw new InvalidOperationException("an animation sampler has mismatched input and output counts.");
                }

                for (var i = 0; i < times.Length; i++)
                {
                    if (!float.IsFinite(times[i]) || times[i] < 0 || (i > 0 && times[i] < times[i - 1]))
                    {
                        throw new InvalidOperationException("animation times must be finite, non-negative and increasing.");
                    }
                }

                var keys = new float[times.Length * components];
                for (var i = 0; i < times.Length; i++)
                {
                    var source = ((i * stride) + (stride == 3 ? 1 : 0)) * components;
                    System.Array.Copy(values, source, keys, i * components, components);
                }

                var nodeIndex = nodeElement.GetInt32();
                Check(nodeIndex, Array("nodes").Count, "node");
                var node = tracks.TryGetValue(nodeIndex, out var existing) ? existing : tracks[nodeIndex] = new NodeTracks();
                var track = new Track(times, keys, components, interpolation == "STEP");
                switch (pathName)
                {
                    case "translation": node.Translation = track; break;
                    case "rotation": node.Rotation = track; break;
                    default: node.Scale = track; break;
                }

                maxTime = Math.Max(maxTime, times[^1]);
            }

            if (tracks.Count == 0)
            {
                return result;
            }

            var sampleCount = (int)Math.Ceiling(maxTime * SampleRate) + 1;
            if ((long)sampleCount * tracks.Count > MaxSamplesPerScene)
            {
                sampleCount = Math.Max(2, MaxSamplesPerScene / tracks.Count);
                _scene.Warnings.Add("The animation is long; it was sampled at a reduced rate.");
            }

            var timeCodes = new double[sampleCount];
            for (var i = 0; i < sampleCount; i++)
            {
                timeCodes[i] = sampleCount == 1 ? 0 : i * (maxTime * SampleRate) / (sampleCount - 1);
            }

            var nodes = Array("nodes");
            foreach (var (nodeIndex, node) in tracks)
            {
                var (restT, restR, restS) = NodeTrs(nodes[nodeIndex]);
                var locals = new Matrix4x4[sampleCount];
                for (var i = 0; i < sampleCount; i++)
                {
                    var seconds = (float)(timeCodes[i] / SampleRate);
                    var t = node.Translation is { } tt ? ToVector3(tt.Sample(seconds)) : restT;
                    var r = node.Rotation is { } rt ? ToQuaternion(rt.Sample(seconds)) : restR;
                    var s = node.Scale is { } st ? ToVector3(st.Sample(seconds)) : restS;
                    locals[i] = Compose(t, r, s);
                }

                result[nodeIndex] = new NodeAnimation(timeCodes, locals);
            }

            return result;
        }

        private List<JsonElement> Array(string name)
        {
            if (!_arrays.TryGetValue(name, out var items))
            {
                items = _root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array ? [.. array.EnumerateArray()] : [];
                _arrays[name] = items;
            }

            return items;
        }

        private void WarnOnce(string message)
        {
            if (_warned.Add(message))
            {
                _scene.Warnings.Add(message);
            }
        }

        private static int Check(int index, int count, string what)
            => index >= 0 && index < count ? index : throw new InvalidOperationException($"{what} index {index} is out of range.");

        private static string? Str(JsonElement e, string name)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static int Int(JsonElement e, string name, int fallback)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : fallback;

        private static long Long(JsonElement e, string name, long fallback)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : fallback;

        private static float Float(JsonElement e, string name, float fallback)
        {
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number)
            {
                var f = v.GetSingle();
                return float.IsFinite(f) ? f : fallback;
            }

            return fallback;
        }

        private static float[] Floats(JsonElement array, int count)
        {
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != count)
            {
                throw new InvalidOperationException($"expected an array of {count} numbers.");
            }

            var result = new float[count];
            var i = 0;
            foreach (var item in array.EnumerateArray())
            {
                var f = item.GetSingle();
                result[i++] = float.IsFinite(f) ? f : throw new InvalidOperationException("a number is not finite.");
            }

            return result;
        }

        private static float Unit(float value) => Math.Clamp(float.IsFinite(value) ? value : 0f, 0f, 1f);

        private static Vector3 ToVector3(float[] f) => new(f[0], f[1], f[2]);

        private static Quaternion ToQuaternion(float[] f) => new(f[0], f[1], f[2], f[3]);

        private static Vector3[] ToVector3s(float[] values)
        {
            var result = new Vector3[values.Length / 3];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = new Vector3(values[i * 3], values[(i * 3) + 1], values[(i * 3) + 2]);
            }

            return result;
        }

        private static Vector2[] ToFlippedUv(float[] values)
        {
            var result = new Vector2[values.Length / 2];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = new Vector2(values[i * 2], 1f - values[(i * 2) + 1]);
            }

            return result;
        }

        private static Vector4[] ToVector4s(float[] values, int components)
        {
            var result = new Vector4[values.Length / components];
            for (var i = 0; i < result.Length; i++)
            {
                var o = i * components;
                result[i] = components == 4
                    ? new Vector4(values[o], values[o + 1], values[o + 2], values[o + 3])
                    : new Vector4(values[o], values[o + 1], values[o + 2], 1f);
            }

            return result;
        }

        private static bool IsFinite(Matrix4x4 m)
        {
            for (var r = 0; r < 4; r++)
            {
                for (var c = 0; c < 4; c++)
                {
                    if (!float.IsFinite(m[r, c]))
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }

    /// <summary>The typed array an attribute accessor was converted to (one accessor may be used as several kinds).</summary>
    private enum AttributeKind
    {
        Position,
        Vector3,
        Vector4,
        Uv,
    }

    private sealed record Primitive(Vector3[] Positions, Vector3[] Normals, Vector2[]? Uv, Vector4[]? Tangents, Vector4[]? Colors, uint[] Indices, int? Material);

    private sealed class NodeTracks
    {
        public Track? Translation { get; set; }

        public Track? Rotation { get; set; }

        public Track? Scale { get; set; }
    }

    private sealed class Track(float[] times, float[] values, int components, bool step)
    {
        public float[] Sample(float time)
        {
            var result = new float[components];
            var i = System.Array.BinarySearch(times, time);
            int a;
            int b;
            float f;
            if (i >= 0)
            {
                a = b = i;
                f = 0;
            }
            else
            {
                i = ~i;
                if (i == 0)
                {
                    a = b = 0;
                    f = 0;
                }
                else if (i >= times.Length)
                {
                    a = b = times.Length - 1;
                    f = 0;
                }
                else
                {
                    a = i - 1;
                    b = i;
                    f = step ? 0 : (time - times[a]) / (times[b] - times[a]);
                }
            }

            if (components == 4)
            {
                var qa = new Quaternion(values[a * 4], values[(a * 4) + 1], values[(a * 4) + 2], values[(a * 4) + 3]);
                var qb = new Quaternion(values[b * 4], values[(b * 4) + 1], values[(b * 4) + 2], values[(b * 4) + 3]);
                var q = Quaternion.Slerp(qa, qb, f);
                result[0] = q.X;
                result[1] = q.Y;
                result[2] = q.Z;
                result[3] = q.W;
                return result;
            }

            for (var c = 0; c < components; c++)
            {
                result[c] = values[(a * components) + c] + ((values[(b * components) + c] - values[(a * components) + c]) * f);
            }

            return result;
        }
    }
}
