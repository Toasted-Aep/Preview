using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>The interleaved mesh vertex (64 bytes; matches the mesh input layout).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MeshVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector2 Uv;
    public Vector4 Tangent;
    public Vector4 Color;
}

/// <summary>The packed per-splat record of the projection shader (40 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SplatRecord
{
    public Vector3 Position;
    public float Opacity;
    public Vector3 CovA;
    public Vector3 CovB;
}

/// <summary>CPU preparation of GPU geometry: interleaving, generated normals and tangents, packed splats.</summary>
internal static class MeshBuilder
{
    /// <summary>Builds the interleaved vertices of a mesh (smooth normals and UV tangents are generated when absent).</summary>
    public static MeshVertex[] BuildVertices(SceneMesh mesh)
    {
        var positions = mesh.Positions;
        var count = positions.Length;
        var normals = mesh.Normals ?? ComputeNormals(positions, mesh.Indices);
        var tangents = mesh.Tangents ?? (mesh.Uv0 is { } uv ? ComputeTangents(positions, normals, uv, mesh.Indices) : null);
        var vertices = new MeshVertex[count];
        for (var i = 0; i < count; i++)
        {
            ref var v = ref vertices[i];
            v.Position = positions[i];
            v.Normal = normals[i];
            v.Uv = mesh.Uv0?[i] ?? Vector2.Zero;
            v.Tangent = tangents?[i] ?? Vector4.Zero;
            v.Color = mesh.Colors?[i] ?? Vector4.One;
        }

        return vertices;
    }

    /// <summary>Returns area-weighted smooth vertex normals.</summary>
    public static Vector3[] ComputeNormals(Vector3[] positions, uint[] indices)
    {
        var normals = new Vector3[positions.Length];
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var a = indices[t];
            var b = indices[t + 1];
            var c = indices[t + 2];
            var n = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            normals[a] += n;
            normals[b] += n;
            normals[c] += n;
        }

        for (var i = 0; i < normals.Length; i++)
        {
            var length = normals[i].Length();
            normals[i] = length > 1e-20f ? normals[i] / length : Vector3.UnitY;
        }

        return normals;
    }

    /// <summary>Returns per-vertex tangents (xyz along +u, w = bitangent sign along +v).</summary>
    public static Vector4[] ComputeTangents(Vector3[] positions, Vector3[] normals, Vector2[] uv, uint[] indices)
    {
        var tan = new Vector3[positions.Length];
        var bit = new Vector3[positions.Length];
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var a = indices[t];
            var b = indices[t + 1];
            var c = indices[t + 2];
            var e1 = positions[b] - positions[a];
            var e2 = positions[c] - positions[a];
            var d1 = uv[b] - uv[a];
            var d2 = uv[c] - uv[a];
            var det = (d1.X * d2.Y) - (d2.X * d1.Y);
            if (MathF.Abs(det) < 1e-20f)
            {
                continue;
            }

            var r = 1f / det;
            var sdir = ((e1 * d2.Y) - (e2 * d1.Y)) * r;
            var tdir = ((e2 * d1.X) - (e1 * d2.X)) * r;
            tan[a] += sdir;
            tan[b] += sdir;
            tan[c] += sdir;
            bit[a] += tdir;
            bit[b] += tdir;
            bit[c] += tdir;
        }

        var result = new Vector4[positions.Length];
        for (var i = 0; i < result.Length; i++)
        {
            var n = normals[i];
            var t = tan[i] - (n * Vector3.Dot(n, tan[i]));
            var length = t.Length();
            if (length < 1e-20f)
            {
                continue;
            }

            t /= length;
            var w = Vector3.Dot(Vector3.Cross(n, t), bit[i]) < 0f ? -1f : 1f;
            result[i] = new Vector4(t, w);
        }

        return result;
    }

    /// <summary>Packs a splat cloud: positions, opacities and prim-local covariances, plus SH coefficients as halves.</summary>
    public static (SplatRecord[] Records, Half[] Sh, int Stride) PackSplats(SceneSplatCloud cloud)
    {
        var count = cloud.Count;
        var records = new SplatRecord[count];
        var coefficients = SplatMath.ShCoefficientCount(cloud.ShDegree) * 3;
        var stride = (coefficients + 1) & ~1;
        var sh = new Half[(long)count * stride];
        Parallel.For(0, count, i =>
        {
            var cov = SplatMath.Covariance3D(cloud.Scales[i], cloud.Rotations[i]);
            records[i] = new SplatRecord
            {
                Position = cloud.Positions[i],
                Opacity = cloud.Opacities[i],
                CovA = new Vector3(cov.XX, cov.XY, cov.XZ),
                CovB = new Vector3(cov.YY, cov.YZ, cov.ZZ),
            };
            var source = cloud.GetShCoefficients(i);
            var offset = (long)i * stride;
            for (var k = 0; k < coefficients; k++)
            {
                sh[offset + k] = (Half)source[k];
            }
        });
        return (records, sh, stride);
    }
}
