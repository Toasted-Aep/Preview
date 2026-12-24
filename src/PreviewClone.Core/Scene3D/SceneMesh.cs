using System.Numerics;

namespace PreviewClone.Core.Scene3D;

/// <summary>A contiguous index range of a <see cref="SceneMesh"/> drawn with one material (a GeomSubset or the whole mesh).</summary>
/// <param name="StartIndex">The first index (a multiple of 3).</param>
/// <param name="IndexCount">The number of indices (a multiple of 3).</param>
/// <param name="MaterialPath">The bound material path, or <see langword="null"/> for the default material.</param>
/// <param name="SubsetPath">The GeomSubset prim path, or <see langword="null"/> when the part is the whole mesh.</param>
public sealed record MeshPart(int StartIndex, int IndexCount, string? MaterialPath = null, string? SubsetPath = null);

/// <summary>
/// A triangulated mesh in the prim's local space (subdivision already refined natively, M4-DESIGN §1). Attribute arrays are
/// per vertex and parallel to <see cref="Positions"/>; <see cref="Indices"/> lists triangles. The arrays are shared, not
/// copied: producers must not mutate them after construction.
/// </summary>
public sealed class SceneMesh
{
    /// <summary>Initializes and validates a mesh.</summary>
    /// <param name="primPath">The mesh prim path.</param>
    /// <param name="positions">The vertex positions.</param>
    /// <param name="indices">The triangle indices (count a multiple of 3, every index &lt; vertex count).</param>
    /// <param name="parts">The material parts (covering ranges of <paramref name="indices"/>); empty means one part for the whole mesh.</param>
    /// <param name="normals">Per-vertex normals, or <see langword="null"/>.</param>
    /// <param name="uv0">Per-vertex primary texture coordinates, or <see langword="null"/>.</param>
    /// <param name="tangents">Per-vertex tangents (xyz + handedness w), or <see langword="null"/>.</param>
    /// <param name="colors">Per-vertex linear RGBA colours, or <see langword="null"/>.</param>
    /// <param name="doubleSided">Whether back faces are rendered.</param>
    /// <exception cref="ArgumentException">The arrays are inconsistent.</exception>
    public SceneMesh(
        string primPath,
        Vector3[] positions,
        uint[] indices,
        IReadOnlyList<MeshPart>? parts = null,
        Vector3[]? normals = null,
        Vector2[]? uv0 = null,
        Vector4[]? tangents = null,
        Vector4[]? colors = null,
        bool doubleSided = false)
    {
        PrimPath = ScenePath.Validate(primPath, nameof(primPath));
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(indices);
        if (indices.Length % 3 != 0)
        {
            throw new ArgumentException("The index count must be a multiple of 3.", nameof(indices));
        }

        var vertexCount = (uint)positions.Length;
        foreach (var index in indices)
        {
            if (index >= vertexCount)
            {
                throw new ArgumentException($"Index {index} is out of range for {vertexCount} vertices.", nameof(indices));
            }
        }

        CheckParallel(normals, positions.Length, nameof(normals));
        CheckParallel(uv0, positions.Length, nameof(uv0));
        CheckParallel(tangents, positions.Length, nameof(tangents));
        CheckParallel(colors, positions.Length, nameof(colors));

        parts ??= [];
        foreach (var part in parts)
        {
            ArgumentNullException.ThrowIfNull(part, nameof(parts));
            if (part.StartIndex < 0 || part.IndexCount < 0 || part.StartIndex % 3 != 0 || part.IndexCount % 3 != 0
                || (long)part.StartIndex + part.IndexCount > indices.Length)
            {
                throw new ArgumentException($"Part [{part.StartIndex}, +{part.IndexCount}) is not a triangle range of the indices.", nameof(parts));
            }

            if (part.MaterialPath is not null)
            {
                ScenePath.Validate(part.MaterialPath, nameof(parts));
            }

            if (part.SubsetPath is not null)
            {
                ScenePath.Validate(part.SubsetPath, nameof(parts));
            }
        }

        Positions = positions;
        Indices = indices;
        Parts = parts.Count > 0 ? parts : [new MeshPart(0, indices.Length)];
        Normals = normals;
        Uv0 = uv0;
        Tangents = tangents;
        Colors = colors;
        DoubleSided = doubleSided;
        Bounds = BoundingBox3D.FromPoints(positions);
    }

    /// <summary>Gets the mesh prim path.</summary>
    public string PrimPath { get; }

    /// <summary>Gets the vertex positions (local space).</summary>
    public Vector3[] Positions { get; }

    /// <summary>Gets the per-vertex normals, or <see langword="null"/>.</summary>
    public Vector3[]? Normals { get; }

    /// <summary>Gets the primary texture coordinates (USD <c>st</c>, origin bottom-left), or <see langword="null"/>.</summary>
    public Vector2[]? Uv0 { get; }

    /// <summary>Gets the per-vertex tangents (xyz, w = bitangent sign), or <see langword="null"/>.</summary>
    public Vector4[]? Tangents { get; }

    /// <summary>Gets the per-vertex linear RGBA colours (<c>displayColor</c>/<c>displayOpacity</c>), or <see langword="null"/>.</summary>
    public Vector4[]? Colors { get; }

    /// <summary>Gets the triangle indices.</summary>
    public uint[] Indices { get; }

    /// <summary>Gets the material parts (at least one).</summary>
    public IReadOnlyList<MeshPart> Parts { get; }

    /// <summary>Gets a value indicating whether back faces are rendered.</summary>
    public bool DoubleSided { get; }

    /// <summary>Gets the local bounds of the positions.</summary>
    public BoundingBox3D Bounds { get; }

    /// <summary>Gets the number of triangles.</summary>
    public int TriangleCount => Indices.Length / 3;

    /// <summary>
    /// Gets the per-instance transforms relative to the prim (an expanded <c>PointInstancer</c>: the mesh is drawn once per
    /// matrix, each applied before the prim's world transform), or <see langword="null"/> for a single instance.
    /// </summary>
    public IReadOnlyList<Matrix4x4>? InstanceTransforms { get; init; }

    /// <summary>Gets the number of drawn instances (1 without <see cref="InstanceTransforms"/>).</summary>
    public int InstanceCount => InstanceTransforms?.Count ?? 1;

    private static void CheckParallel<T>(T[]? array, int vertexCount, string name)
    {
        if (array is not null && array.Length != vertexCount)
        {
            throw new ArgumentException($"{name} has {array.Length} elements; {vertexCount} vertices expected.", name);
        }
    }
}
