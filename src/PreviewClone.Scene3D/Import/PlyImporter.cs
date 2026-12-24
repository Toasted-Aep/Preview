using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Numerics;
using System.Text;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Scene3D.Import;

/// <summary>
/// Imports PLY (ascii, binary little and big endian) as a triangle mesh (vertex/face with normals, uvs and colours), a point
/// cloud, or 3D Gaussian splats (M4-DESIGN §4): splats are detected by <c>f_dc_*</c>, <c>opacity</c>, <c>scale_*</c> and
/// <c>rot_*</c>; opacity goes through a sigmoid, scale through exp, the quaternion is normalised and read as wxyz → xyzw,
/// and the SH degree follows from the number of <c>f_rest_*</c> properties (stored channel-major). Every count and offset
/// is bounds-checked; malformed input throws <see cref="InvalidDataException"/>.
/// </summary>
internal static class PlyImporter
{
    private const string Format = "PLY";
    private const int MaxHeaderBytes = 64 * 1024;

    /// <summary>Imports a PLY file.</summary>
    /// <param name="data">The file bytes.</param>
    /// <param name="name">The document name (names the root prim).</param>
    /// <param name="budget">The budgets.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The scene.</returns>
    public static ImportedScene Import(byte[] data, string name, SceneBudget budget, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        var header = ParseHeader(data, out var bodyStart);
        var reader = new ValueReader(data, bodyStart, header.Encoding);
        var vertexElement = header.Elements.FirstOrDefault(static e => e.Name == "vertex")
            ?? throw ImportHelpers.Invalid(Format, "there is no vertex element.");
        var isSplat = vertexElement.Has("f_dc_0") && vertexElement.Has("f_dc_1") && vertexElement.Has("f_dc_2")
            && vertexElement.Has("opacity") && vertexElement.Has("scale_0") && vertexElement.Has("scale_1") && vertexElement.Has("scale_2")
            && vertexElement.Has("rot_0") && vertexElement.Has("rot_1") && vertexElement.Has("rot_2") && vertexElement.Has("rot_3");

        var scene = new ImportedScene(Format3D.Ply, UpAxis.Y, 1.0);
        var root = scene.AddNode(ScenePath.Root, Path.GetFileNameWithoutExtension(name), "Xform", Matrix4x4.Identity);

        VertexData? vertices = null;
        List<uint>? triangles = null;
        foreach (var element in header.Elements)
        {
            if (element == vertexElement)
            {
                if (isSplat)
                {
                    ImportHelpers.CheckSplats(budget, element.Count);
                }

                vertices = ReadVertices(reader, element, isSplat, scene.Warnings, ct);
            }
            else if (element.Name == "face" && vertices is not null && !isSplat)
            {
                triangles = ReadFaces(reader, element, vertices.Count, budget, ct);
            }
            else
            {
                SkipElement(reader, element);
            }
        }

        if (vertices is null)
        {
            throw ImportHelpers.Invalid(Format, "the vertex element is missing.");
        }

        if (isSplat)
        {
            var node = scene.AddNode(root.Path, "Splats", ImportedScene.SplatTypeName, Matrix4x4.Identity);
            scene.SplatClouds.Add(vertices.ToSplats(node.Path));
            scene.HasGaussianSplats = true;
        }
        else if (triangles is { Count: > 0 })
        {
            var node = scene.AddNode(root.Path, "Mesh", "Mesh", Matrix4x4.Identity);
            var indices = triangles.ToArray();
            if (vertices.Normals is { } authored)
            {
                ImportHelpers.OrientToNormals(vertices.Positions, indices, authored);
            }

            var normals = vertices.Normals ?? ImportHelpers.ComputeVertexNormals(vertices.Positions, indices);

            // PLY does not say which side of a face is the outside, and scans have holes: draw both sides.
            scene.Meshes.Add(new SceneMesh(node.Path, vertices.Positions, indices, null, normals, vertices.Uv, null, vertices.Colors, doubleSided: true));
        }
        else
        {
            var node = scene.AddNode(root.Path, "Points", "Points", Matrix4x4.Identity);
            ImportHelpers.CheckSplats(budget, vertices.Count);
            var colors = vertices.Colors?.Select(static c => new Vector3(c.X, c.Y, c.Z)).ToArray();
            scene.SplatClouds.Add(ImportHelpers.PointsAsSplats(node.Path, vertices.Positions, colors));
        }

        return scene;
    }

    private static PlyHeader ParseHeader(byte[] data, out int bodyStart)
    {
        if (data.Length < 4 || data[0] != 'p' || data[1] != 'l' || data[2] != 'y' || (data[3] != '\n' && data[3] != '\r'))
        {
            throw ImportHelpers.Invalid(Format, "the \"ply\" signature is missing.");
        }

        var limit = Math.Min(data.Length, MaxHeaderBytes);
        var span = data.AsSpan(0, limit);
        var marker = "end_header"u8;
        var end = span.IndexOf(marker);
        if (end < 0)
        {
            throw ImportHelpers.Invalid(Format, "end_header is missing.");
        }

        var lineEnd = span[end..].IndexOf((byte)'\n');
        if (lineEnd < 0)
        {
            throw ImportHelpers.Invalid(Format, "the header is truncated.");
        }

        bodyStart = end + lineEnd + 1;
        var text = Encoding.ASCII.GetString(data, 0, end);
        var header = new PlyHeader();
        PlyElement? current = null;
        var sawFormat = false;
        foreach (var rawLine in text.Split('\n'))
        {
            var parts = rawLine.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts[0] is "ply" or "comment" or "obj_info")
            {
                continue;
            }

            switch (parts[0])
            {
                case "format" when parts.Length >= 2:
                    header.Encoding = parts[1] switch
                    {
                        "ascii" => PlyEncoding.Ascii,
                        "binary_little_endian" => PlyEncoding.BinaryLittleEndian,
                        "binary_big_endian" => PlyEncoding.BinaryBigEndian,
                        _ => throw ImportHelpers.Invalid(Format, $"unknown format \"{parts[1]}\"."),
                    };
                    sawFormat = true;
                    break;
                case "element" when parts.Length >= 3:
                    if (!long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 0 || count > int.MaxValue)
                    {
                        throw ImportHelpers.Invalid(Format, $"element {parts[1]} has an invalid count.");
                    }

                    if (header.Elements.Count >= 64)
                    {
                        throw ImportHelpers.Invalid(Format, "too many elements.");
                    }

                    current = new PlyElement(parts[1], (int)count);
                    header.Elements.Add(current);
                    break;
                case "property" when current is not null && parts.Length >= 3:
                    if (current.Properties.Count >= 1024)
                    {
                        throw ImportHelpers.Invalid(Format, "too many properties.");
                    }

                    if (parts[1] == "list")
                    {
                        if (parts.Length < 5)
                        {
                            throw ImportHelpers.Invalid(Format, "a list property is incomplete.");
                        }

                        current.Properties.Add(new PlyProperty(parts[4], ParseType(parts[3]), true, ParseType(parts[2])));
                    }
                    else
                    {
                        current.Properties.Add(new PlyProperty(parts[2], ParseType(parts[1]), false, PlyType.UInt8));
                    }

                    break;
                default:
                    throw ImportHelpers.Invalid(Format, $"unexpected header line \"{rawLine.Trim()}\".");
            }
        }

        if (!sawFormat)
        {
            throw ImportHelpers.Invalid(Format, "the format line is missing.");
        }

        // Binary bodies must be large enough for every fixed-size element (lists need at least their count field).
        if (header.Encoding != PlyEncoding.Ascii)
        {
            long minimum = 0;
            foreach (var element in header.Elements)
            {
                minimum += (long)element.Count * element.Properties.Sum(static p => p.IsList ? Size(p.CountType) : Size(p.Type));
            }

            if (minimum > data.Length - bodyStart)
            {
                throw ImportHelpers.Invalid(Format, "the file is truncated.");
            }
        }
        else
        {
            foreach (var element in header.Elements)
            {
                if ((long)element.Count * element.Properties.Count * 2 > data.Length - bodyStart + 1)
                {
                    throw ImportHelpers.Invalid(Format, "the file is truncated.");
                }
            }
        }

        return header;
    }

    private static PlyType ParseType(string type) => type switch
    {
        "char" or "int8" => PlyType.Int8,
        "uchar" or "uint8" => PlyType.UInt8,
        "short" or "int16" => PlyType.Int16,
        "ushort" or "uint16" => PlyType.UInt16,
        "int" or "int32" => PlyType.Int32,
        "uint" or "uint32" => PlyType.UInt32,
        "float" or "float32" => PlyType.Float32,
        "double" or "float64" => PlyType.Float64,
        _ => throw ImportHelpers.Invalid(Format, $"unknown property type \"{type}\"."),
    };

    private static int Size(PlyType type) => type switch
    {
        PlyType.Int8 or PlyType.UInt8 => 1,
        PlyType.Int16 or PlyType.UInt16 => 2,
        PlyType.Int32 or PlyType.UInt32 or PlyType.Float32 => 4,
        _ => 8,
    };

    private static VertexData ReadVertices(ValueReader reader, PlyElement element, bool isSplat, List<string> warnings, CancellationToken ct)
    {
        var props = element.Properties;
        var slot = new int[props.Count];
        Array.Fill(slot, -1);
        var restCount = 0;
        for (var i = 0; i < props.Count; i++)
        {
            var name = props[i].Name;
            slot[i] = name switch
            {
                "x" => Slot.X, "y" => Slot.Y, "z" => Slot.Z,
                "nx" => Slot.Nx, "ny" => Slot.Ny, "nz" => Slot.Nz,
                "u" or "s" or "texture_u" or "texture_s" => Slot.U,
                "v" or "t" or "texture_v" or "texture_t" => Slot.V,
                "red" or "r" or "diffuse_red" => Slot.R,
                "green" or "g" or "diffuse_green" => Slot.G,
                "blue" or "b" or "diffuse_blue" => Slot.B,
                "alpha" or "a" => Slot.A,
                "opacity" => Slot.Opacity,
                "f_dc_0" => Slot.Dc0, "f_dc_1" => Slot.Dc1, "f_dc_2" => Slot.Dc2,
                "scale_0" => Slot.S0, "scale_1" => Slot.S1, "scale_2" => Slot.S2,
                "rot_0" => Slot.Q0, "rot_1" => Slot.Q1, "rot_2" => Slot.Q2, "rot_3" => Slot.Q3,
                _ => -1,
            };
            if (name.StartsWith("f_rest_", StringComparison.Ordinal)
                && int.TryParse(name.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var restIndex)
                && restIndex is >= 0 and < 1024)
            {
                slot[i] = Slot.RestBase + restIndex;
                restCount = Math.Max(restCount, restIndex + 1);
            }
        }

        if (!props.Any(static p => p.Name == "x") || !props.Any(static p => p.Name == "y") || !props.Any(static p => p.Name == "z"))
        {
            throw ImportHelpers.Invalid(Format, "vertices have no x/y/z.");
        }

        // f_rest values are stored channel by channel (all red, all green, all blue coefficients): the file's own count per
        // channel locates them, also when only a part of them is used.
        var degree = 0;
        var restStride = restCount / 3;
        if (isSplat)
        {
            if (SplatMath.DegreeFromRestCount(restCount) is { } exact)
            {
                degree = exact;
            }
            else if (restCount % 3 != 0)
            {
                warnings.Add($"The splats have {restCount} f_rest values, which is not a multiple of three; only their base colour is shown.");
            }
            else
            {
                while (degree < SplatMath.MaxShDegree && 3 * (SplatMath.ShCoefficientCount(degree + 1) - 1) <= restCount)
                {
                    degree++;
                }

                warnings.Add($"The splats have {restCount} f_rest values, which is not a standard SH layout; SH degree {degree} is used.");
            }
        }

        var hasNormals = props.Any(static p => p.Name == "nx");
        var hasUv = slot.Contains(Slot.U) && slot.Contains(Slot.V);
        var hasColor = slot.Contains(Slot.R) && slot.Contains(Slot.G) && slot.Contains(Slot.B);
        var colorIsByte = hasColor && props.First(p => slot[props.IndexOf(p)] == Slot.R).Type is PlyType.UInt8 or PlyType.Int8;
        var count = element.Count;
        var data = new VertexData(count, isSplat, degree, hasNormals && !isSplat, hasUv && !isSplat, hasColor && !isSplat);
        var k = SplatMath.ShCoefficientCount(degree);
        var restPerChannel = k - 1;
        Span<double> v = stackalloc double[Slot.RestBase];
        for (var i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            v.Clear();
            v[Slot.A] = colorIsByte ? 255 : 1;
            for (var p = 0; p < props.Count; p++)
            {
                var prop = props[p];
                if (prop.IsList)
                {
                    var n = reader.ReadListCount(prop.CountType);
                    for (var j = 0; j < n; j++)
                    {
                        reader.Read(prop.Type);
                    }

                    continue;
                }

                var value = reader.Read(prop.Type);
                var s = slot[p];
                if (s >= Slot.RestBase)
                {
                    var rest = s - Slot.RestBase;
                    if (isSplat && restStride > 0 && rest % restStride < restPerChannel)
                    {
                        var channel = rest / restStride;
                        var coefficient = 1 + (rest % restStride);
                        data.Sh![(((long)i * k) + coefficient) * 3 + channel] = (float)value;
                    }
                }
                else if (s >= 0)
                {
                    v[s] = value;
                }
            }

            data.Positions[i] = new Vector3((float)v[Slot.X], (float)v[Slot.Y], (float)v[Slot.Z]);
            if (data.Normals is not null)
            {
                data.Normals[i] = SafeNormal(new Vector3((float)v[Slot.Nx], (float)v[Slot.Ny], (float)v[Slot.Nz]));
            }

            if (data.Uv is not null)
            {
                data.Uv[i] = new Vector2((float)v[Slot.U], (float)v[Slot.V]);
            }

            if (data.Colors is not null)
            {
                data.Colors[i] = colorIsByte
                    ? new Vector4(ImportHelpers.SrgbToLinear(v[Slot.R]), ImportHelpers.SrgbToLinear(v[Slot.G]), ImportHelpers.SrgbToLinear(v[Slot.B]), (float)Math.Clamp(v[Slot.A] / 255.0, 0, 1))
                    : new Vector4((float)v[Slot.R], (float)v[Slot.G], (float)v[Slot.B], (float)v[Slot.A]);
            }

            if (isSplat)
            {
                var sh = data.Sh!;
                var baseIndex = (long)i * k * 3;
                sh[baseIndex] = Finite(v[Slot.Dc0]);
                sh[baseIndex + 1] = Finite(v[Slot.Dc1]);
                sh[baseIndex + 2] = Finite(v[Slot.Dc2]);
                data.Opacities![i] = SplatMath.Sigmoid(Finite(v[Slot.Opacity]));
                data.Scales![i] = new Vector3(Exp(v[Slot.S0]), Exp(v[Slot.S1]), Exp(v[Slot.S2]));
                var q = new Quaternion((float)v[Slot.Q1], (float)v[Slot.Q2], (float)v[Slot.Q3], (float)v[Slot.Q0]);
                var length = q.Length();
                data.Rotations![i] = length > 1e-12f && float.IsFinite(length) ? Quaternion.Normalize(q) : Quaternion.Identity;
                if (!ImportHelpers.IsFinite(data.Positions[i]))
                {
                    data.Positions[i] = Vector3.Zero;
                    data.Opacities[i] = 0f;
                }
            }
        }

        if (isSplat)
        {
            for (var i = 0; i < data.Sh!.Length; i++)
            {
                if (!float.IsFinite(data.Sh[i]))
                {
                    data.Sh[i] = 0f;
                }
            }
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                if (!ImportHelpers.IsFinite(data.Positions[i]))
                {
                    throw ImportHelpers.Invalid(Format, $"vertex {i} is not finite.");
                }
            }
        }

        return data;

        static float Finite(double value) => double.IsFinite(value) ? (float)value : 0f;

        static float Exp(double value)
        {
            var e = Math.Exp(Math.Clamp(value, -60, 60));
            return (float)e;
        }

        static Vector3 SafeNormal(Vector3 n)
        {
            var length = n.Length();
            return length > 1e-20f && float.IsFinite(length) ? n / length : Vector3.UnitZ;
        }
    }

    private static List<uint> ReadFaces(ValueReader reader, PlyElement element, int vertexCount, SceneBudget budget, CancellationToken ct)
    {
        var listIndex = element.Properties.FindIndex(static p => p.IsList && p.Name is "vertex_indices" or "vertex_index");
        var triangles = new List<uint>();
        long triangleCount = 0;
        for (var i = 0; i < element.Count; i++)
        {
            if ((i & 0xFFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            for (var p = 0; p < element.Properties.Count; p++)
            {
                var prop = element.Properties[p];
                if (!prop.IsList)
                {
                    reader.Read(prop.Type);
                    continue;
                }

                var n = reader.ReadListCount(prop.CountType);
                if (p != listIndex)
                {
                    for (var j = 0; j < n; j++)
                    {
                        reader.Read(prop.Type);
                    }

                    continue;
                }

                if (n < 3)
                {
                    for (var j = 0; j < n; j++)
                    {
                        reader.Read(prop.Type);
                    }

                    continue;
                }

                var first = ReadIndex(reader, prop.Type, vertexCount);
                var previous = ReadIndex(reader, prop.Type, vertexCount);
                for (var j = 2; j < n; j++)
                {
                    var current = ReadIndex(reader, prop.Type, vertexCount);
                    triangles.Add(first);
                    triangles.Add(previous);
                    triangles.Add(current);
                    previous = current;
                    triangleCount++;
                }

                if ((triangleCount & 0xFFFF) == 0)
                {
                    ImportHelpers.CheckTriangles(budget, triangleCount);
                }
            }
        }

        ImportHelpers.CheckTriangles(budget, triangleCount);
        return triangles;
    }

    private static uint ReadIndex(ValueReader reader, PlyType type, int vertexCount)
    {
        var value = reader.Read(type);
        if (!(value >= 0 && value < vertexCount) || value != Math.Floor(value))
        {
            throw ImportHelpers.Invalid(Format, $"face index {value} is out of range.");
        }

        return (uint)value;
    }

    private static void SkipElement(ValueReader reader, PlyElement element)
    {
        if (reader.Encoding != PlyEncoding.Ascii && element.Properties.All(static p => !p.IsList))
        {
            reader.Skip((long)element.Count * element.Properties.Sum(static p => Size(p.Type)));
            return;
        }

        for (var i = 0; i < element.Count; i++)
        {
            foreach (var prop in element.Properties)
            {
                var n = prop.IsList ? reader.ReadListCount(prop.CountType) : 1;
                for (var j = 0; j < n; j++)
                {
                    reader.Read(prop.Type);
                }
            }
        }
    }

    private enum PlyEncoding
    {
        Ascii,
        BinaryLittleEndian,
        BinaryBigEndian,
    }

    private enum PlyType
    {
        Int8,
        UInt8,
        Int16,
        UInt16,
        Int32,
        UInt32,
        Float32,
        Float64,
    }

    private static class Slot
    {
        public const int X = 0, Y = 1, Z = 2, Nx = 3, Ny = 4, Nz = 5, U = 6, V = 7, R = 8, G = 9, B = 10, A = 11;
        public const int Opacity = 12, Dc0 = 13, Dc1 = 14, Dc2 = 15, S0 = 16, S1 = 17, S2 = 18, Q0 = 19, Q1 = 20, Q2 = 21, Q3 = 22;
        public const int RestBase = 23;
    }

    private sealed class PlyHeader
    {
        public PlyEncoding Encoding { get; set; }

        public List<PlyElement> Elements { get; } = [];
    }

    private sealed class PlyElement(string name, int count)
    {
        public string Name { get; } = name;

        public int Count { get; } = count;

        public List<PlyProperty> Properties { get; } = [];

        public bool Has(string property) => Properties.Any(p => !p.IsList && p.Name == property);
    }

    private sealed record PlyProperty(string Name, PlyType Type, bool IsList, PlyType CountType);

    private sealed class VertexData
    {
        public VertexData(int count, bool splat, int degree, bool normals, bool uv, bool colors)
        {
            Count = count;
            Degree = degree;
            Positions = new Vector3[count];
            Normals = normals ? new Vector3[count] : null;
            Uv = uv ? new Vector2[count] : null;
            Colors = colors ? new Vector4[count] : null;
            if (splat)
            {
                Scales = new Vector3[count];
                Rotations = new Quaternion[count];
                Opacities = new float[count];
                Sh = new float[(long)count * SplatMath.ShCoefficientCount(degree) * 3];
            }
        }

        public int Count { get; }

        public int Degree { get; }

        public Vector3[] Positions { get; }

        public Vector3[]? Normals { get; }

        public Vector2[]? Uv { get; }

        public Vector4[]? Colors { get; }

        public Vector3[]? Scales { get; }

        public Quaternion[]? Rotations { get; }

        public float[]? Opacities { get; }

        public float[]? Sh { get; }

        public SceneSplatCloud ToSplats(string primPath) => new(primPath, Positions, Scales!, Rotations!, Opacities!, Degree, Sh!);
    }

    private sealed class ValueReader(byte[] data, int start, PlyEncoding encoding)
    {
        private int _position = start;

        public PlyEncoding Encoding { get; } = encoding;

        public void Skip(long bytes)
        {
            if (bytes > data.Length - _position)
            {
                throw Truncated();
            }

            _position += (int)bytes;
        }

        public int ReadListCount(PlyType type)
        {
            var value = Read(type);
            if (!(value >= 0 && value <= 1 << 20) || value != Math.Floor(value))
            {
                throw ImportHelpers.Invalid(Format, $"list length {value} is invalid.");
            }

            return (int)value;
        }

        public double Read(PlyType type)
        {
            if (Encoding == PlyEncoding.Ascii)
            {
                return ReadAscii();
            }

            var size = Size(type);
            if (size > data.Length - _position)
            {
                throw Truncated();
            }

            var span = data.AsSpan(_position, size);
            _position += size;
            var little = Encoding == PlyEncoding.BinaryLittleEndian;
            return type switch
            {
                PlyType.Int8 => (sbyte)span[0],
                PlyType.UInt8 => span[0],
                PlyType.Int16 => little ? BinaryPrimitives.ReadInt16LittleEndian(span) : BinaryPrimitives.ReadInt16BigEndian(span),
                PlyType.UInt16 => little ? BinaryPrimitives.ReadUInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16BigEndian(span),
                PlyType.Int32 => little ? BinaryPrimitives.ReadInt32LittleEndian(span) : BinaryPrimitives.ReadInt32BigEndian(span),
                PlyType.UInt32 => little ? BinaryPrimitives.ReadUInt32LittleEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span),
                PlyType.Float32 => little ? BinaryPrimitives.ReadSingleLittleEndian(span) : BinaryPrimitives.ReadSingleBigEndian(span),
                _ => little ? BinaryPrimitives.ReadDoubleLittleEndian(span) : BinaryPrimitives.ReadDoubleBigEndian(span),
            };
        }

        private double ReadAscii()
        {
            while (_position < data.Length && data[_position] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                _position++;
            }

            if (_position >= data.Length)
            {
                throw Truncated();
            }

            var end = _position;
            while (end < data.Length && end - _position < 64 && data[end] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                end++;
            }

            if (!Utf8Parser.TryParse(data.AsSpan(_position, end - _position), out double value, out var consumed) || consumed != end - _position)
            {
                throw ImportHelpers.Invalid(Format, $"\"{System.Text.Encoding.ASCII.GetString(data, _position, Math.Min(end - _position, 32))}\" is not a number.");
            }

            _position = end;
            return value;
        }

        private static InvalidDataException Truncated() => ImportHelpers.Invalid(Format, "the file is truncated.");
    }
}
