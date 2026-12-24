using System.Buffers.Binary;
using System.Buffers.Text;
using System.Numerics;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Scene3D.Import;

/// <summary>
/// Imports STL (ascii and binary) as one triangle mesh with welded normals (M4-DESIGN §4): identical positions are welded,
/// and each corner gets the area-weighted average of the adjacent facet normals within a crease angle, so curved
/// surfaces shade smoothly while CAD edges stay sharp. STL has no unit; the scene is Z-up millimetres (3D-printing
/// convention). Malformed input throws <see cref="InvalidDataException"/>.
/// </summary>
internal static class StlImporter
{
    /// <summary>The crease angle in degrees: facets meeting at a sharper angle keep separate normals.</summary>
    public const float CreaseAngleDegrees = 40f;

    /// <summary>
    /// Above this many face directions around one vertex (the tip of a finely sliced cone) every face keeps its own normal:
    /// averaging would cost quadratic time and the slices are too thin to show edges.
    /// </summary>
    private const int MaxSmoothedDirections = 256;

    private const string Format = "STL";

    /// <summary>Imports an STL file.</summary>
    /// <param name="data">The file bytes.</param>
    /// <param name="name">The document name.</param>
    /// <param name="budget">The budgets.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The scene.</returns>
    public static ImportedScene Import(byte[] data, string name, SceneBudget budget, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        var triangles = IsBinary(data) ? ReadBinary(data, budget, ct) : ReadAscii(data, budget, ct);
        if (triangles.Count == 0)
        {
            throw ImportHelpers.Invalid(Format, "it contains no triangles.");
        }

        var scene = new ImportedScene(Format3D.Stl, UpAxis.Z, 0.001);
        var root = scene.AddNode(ScenePath.Root, Path.GetFileNameWithoutExtension(name), "Xform", Matrix4x4.Identity);
        var node = scene.AddNode(root.Path, "Mesh", "Mesh", Matrix4x4.Identity);
        var (positions, normals, indices) = Weld(triangles, ct);

        // Many STL files wind their triangles the wrong way round or are not closed: draw both sides.
        scene.Meshes.Add(new SceneMesh(node.Path, positions, indices, null, normals, doubleSided: true));
        return scene;
    }

    /// <summary>Returns whether bytes look like binary STL (the size matches the triangle count).</summary>
    /// <param name="data">The bytes.</param>
    /// <returns>Whether the file is binary.</returns>
    public static bool IsBinary(ReadOnlySpan<byte> data)
    {
        if (data.Length < 84)
        {
            return false;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(data[80..]);
        if (84 + (50L * count) == data.Length)
        {
            return true;
        }

        var trimmed = data.TrimStart(" \t\r\n"u8);
        return !trimmed.StartsWith("solid"u8);
    }

    private static List<Vector3> ReadBinary(byte[] data, SceneBudget budget, CancellationToken ct)
    {
        if (data.Length < 84)
        {
            throw ImportHelpers.Invalid(Format, "the file is truncated.");
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(80));
        if (84 + (50L * count) > data.Length)
        {
            throw ImportHelpers.Invalid(Format, $"{count} triangles do not fit in {data.Length} bytes.");
        }

        ImportHelpers.CheckTriangles(budget, count);
        var result = new List<Vector3>((int)count * 3);
        for (var i = 0; i < count; i++)
        {
            CheckCancelled(i, ct);
            var record = data.AsSpan(84 + (50 * i), 50);
            for (var corner = 0; corner < 3; corner++)
            {
                var offset = 12 + (corner * 12);
                result.Add(Finite(new Vector3(
                    BinaryPrimitives.ReadSingleLittleEndian(record[offset..]),
                    BinaryPrimitives.ReadSingleLittleEndian(record[(offset + 4)..]),
                    BinaryPrimitives.ReadSingleLittleEndian(record[(offset + 8)..]))));
            }
        }

        return result;
    }

    private static List<Vector3> ReadAscii(byte[] data, SceneBudget budget, CancellationToken ct)
    {
        var result = new List<Vector3>();
        var span = data.AsSpan();
        var position = 0;
        var sawSolid = false;
        while (NextToken(span, ref position) is { Length: > 0 } token)
        {
            if (token.SequenceEqual("solid"u8))
            {
                sawSolid = true;
                SkipLine(span, ref position);
            }
            else if (token.SequenceEqual("vertex"u8))
            {
                result.Add(Finite(new Vector3(ReadFloat(span, ref position), ReadFloat(span, ref position), ReadFloat(span, ref position))));
                if (result.Count % 3 == 0 && (result.Count / 3 & 0xFFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    ImportHelpers.CheckTriangles(budget, result.Count / 3);
                }
            }
            else if (token.SequenceEqual("endsolid"u8))
            {
                SkipLine(span, ref position);
            }
        }

        if (!sawSolid)
        {
            throw ImportHelpers.Invalid(Format, "the \"solid\" keyword is missing.");
        }

        if (result.Count % 3 != 0)
        {
            throw ImportHelpers.Invalid(Format, "a facet does not have three vertices.");
        }

        ImportHelpers.CheckTriangles(budget, result.Count / 3);
        return result;
    }

    /// <summary>
    /// Welds equal positions and splits each welded vertex by smoothed normal. The faces around a vertex are grouped by
    /// direction first, so a vertex shared by very many coplanar triangles (the centre of a cylinder cap) costs linear time.
    /// </summary>
    private static (Vector3[] Positions, Vector3[] Normals, uint[] Indices) Weld(List<Vector3> corners, CancellationToken ct)
    {
        var weldIndex = new Dictionary<Vector3, int>();
        var welded = new int[corners.Count];
        for (var i = 0; i < corners.Count; i++)
        {
            CheckCancelled(i, ct);
            if (!weldIndex.TryGetValue(corners[i], out var id))
            {
                id = weldIndex.Count;
                weldIndex.Add(corners[i], id);
            }

            welded[i] = id;
        }

        // Corners per welded vertex (compressed rows).
        var starts = new int[weldIndex.Count + 1];
        foreach (var id in welded)
        {
            starts[id + 1]++;
        }

        for (var v = 0; v < weldIndex.Count; v++)
        {
            starts[v + 1] += starts[v];
        }

        weldIndex = null!;
        var fill = starts.AsSpan(0, starts.Length - 1).ToArray();
        var around = new int[corners.Count];
        for (var corner = 0; corner < welded.Length; corner++)
        {
            around[fill[welded[corner]]++] = corner;
        }

        var cosCrease = MathF.Cos(CreaseAngleDegrees * MathF.PI / 180f);
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var indices = new uint[corners.Count];
        var groups = new List<(Vector3 Normal, Vector3 Weighted)>();
        var groupOf = new List<int>();
        for (var v = 0; v < fill.Length; v++)
        {
            CheckCancelled(v, ct);
            var row = around.AsSpan(starts[v], starts[v + 1] - starts[v]);
            GroupFaces(corners, row, groups, groupOf);
            var first = positions.Count;
            var smooth = groups.Count <= MaxSmoothedDirections;
            var vertexOf = new uint[groups.Count];
            for (var g = 0; g < groups.Count; g++)
            {
                var sum = Vector3.Zero;
                if (smooth)
                {
                    foreach (var other in groups)
                    {
                        if (Vector3.Dot(other.Normal, groups[g].Normal) >= cosCrease)
                        {
                            sum += other.Weighted;
                        }
                    }
                }
                else
                {
                    sum = groups[g].Weighted;
                }

                var length = sum.Length();
                var normal = length > 1e-30f && float.IsFinite(length) ? sum / length : groups[g].Normal == Vector3.Zero ? Vector3.UnitZ : groups[g].Normal;
                var index = smooth ? normals.IndexOf(normal, first) : -1;
                if (index < 0)
                {
                    index = positions.Count;
                    positions.Add(corners[row[0]]);
                    normals.Add(normal);
                }

                vertexOf[g] = (uint)index;
            }

            for (var i = 0; i < row.Length; i++)
            {
                indices[row[i]] = vertexOf[groupOf[i]];
            }
        }

        return ([.. positions], [.. normals], indices);
    }

    /// <summary>Groups the faces of a vertex's corners by face direction (within about 0.05°).</summary>
    private static void GroupFaces(List<Vector3> corners, ReadOnlySpan<int> row, List<(Vector3 Normal, Vector3 Weighted)> groups, List<int> groupOf)
    {
        groups.Clear();
        groupOf.Clear();
        var lookup = row.Length > 16 ? new Dictionary<(int X, int Y, int Z), int>() : null;
        foreach (var corner in row)
        {
            var t = corner / 3 * 3;
            var a = corners[t];
            var weighted = Vector3.Cross(corners[t + 1] - a, corners[t + 2] - a);
            var length = weighted.Length();
            var normal = length > 1e-30f && float.IsFinite(length) ? weighted / length : Vector3.Zero;
            var key = Key(normal);
            var group = -1;
            if (lookup is not null)
            {
                group = lookup.GetValueOrDefault(key, -1);
            }
            else
            {
                for (var g = 0; g < groups.Count && group < 0; g++)
                {
                    group = Key(groups[g].Normal) == key ? g : -1;
                }
            }

            if (group < 0)
            {
                group = groups.Count;
                groups.Add((normal, weighted));
                lookup?.Add(key, group);
            }
            else
            {
                groups[group] = (groups[group].Normal, groups[group].Weighted + weighted);
            }

            groupOf.Add(group);
        }

        static (int X, int Y, int Z) Key(Vector3 n)
            => ((int)MathF.Round(n.X * 1024f), (int)MathF.Round(n.Y * 1024f), (int)MathF.Round(n.Z * 1024f));
    }

    private static void CheckCancelled(int i, CancellationToken ct)
    {
        if ((i & 0xFFFF) == 0)
        {
            ct.ThrowIfCancellationRequested();
        }
    }

    private static Vector3 Finite(Vector3 v)
        => ImportHelpers.IsFinite(v) ? v : throw ImportHelpers.Invalid(Format, "a vertex is not finite.");

    private static ReadOnlySpan<byte> NextToken(ReadOnlySpan<byte> span, ref int position)
    {
        while (position < span.Length && span[position] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            position++;
        }

        var start = position;
        while (position < span.Length && span[position] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
        {
            position++;
        }

        return span[start..position];
    }

    private static void SkipLine(ReadOnlySpan<byte> span, ref int position)
    {
        while (position < span.Length && span[position] != '\n')
        {
            position++;
        }
    }

    private static float ReadFloat(ReadOnlySpan<byte> span, ref int position)
    {
        var token = NextToken(span, ref position);
        if (token.IsEmpty || !Utf8Parser.TryParse(token, out float value, out var consumed) || consumed != token.Length)
        {
            throw ImportHelpers.Invalid(Format, "a vertex coordinate is not a number.");
        }

        return value;
    }
}
