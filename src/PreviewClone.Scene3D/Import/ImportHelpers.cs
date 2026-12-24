using System.Numerics;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Scene3D.Import;

/// <summary>Shared bounds checks and geometry helpers of the managed importers.</summary>
internal static class ImportHelpers
{
    /// <summary>The largest file a managed importer reads into memory (bytes).</summary>
    public const long MaxFileBytes = 2L * 1024 * 1024 * 1024 - 64;

    /// <summary>Throws <see cref="InvalidDataException"/> with a message prefixed by the format.</summary>
    /// <param name="format">The format name.</param>
    /// <param name="message">The problem.</param>
    /// <returns>Never returns.</returns>
    public static InvalidDataException Invalid(string format, string message) => new($"Not a valid {format} file: {message}");

    /// <summary>Reads a whole stream into memory, refusing inputs over <see cref="MaxFileBytes"/>.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The bytes.</returns>
    public static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken ct)
    {
        if (stream.CanSeek && stream.Length - stream.Position > MaxFileBytes)
        {
            throw new InvalidDataException("The file is too large to import.");
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxFileBytes)
            {
                throw new InvalidDataException("The file is too large to import.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>Throws when a triangle count exceeds the budget.</summary>
    /// <param name="budget">The budget.</param>
    /// <param name="triangles">The triangle count.</param>
    public static void CheckTriangles(SceneBudget budget, long triangles)
    {
        if (budget.CheckTriangles(triangles) is { } violation)
        {
            throw new InvalidDataException(violation.Message);
        }
    }

    /// <summary>Throws when a splat count exceeds the budget.</summary>
    /// <param name="budget">The budget.</param>
    /// <param name="splats">The splat count.</param>
    public static void CheckSplats(SceneBudget budget, long splats)
    {
        if (budget.CheckSplats(splats) is { } violation)
        {
            throw new InvalidDataException(violation.Message);
        }
    }

    /// <summary>Winds every triangle so that its front faces the way its vertex normals point.</summary>
    /// <param name="positions">The positions.</param>
    /// <param name="indices">The triangle indices, changed in place.</param>
    /// <param name="normals">The vertex normals of the file.</param>
    public static void OrientToNormals(Vector3[] positions, uint[] indices, Vector3[] normals)
    {
        for (var i = 0; i + 2 < indices.Length; i += 3)
        {
            var (a, b, c) = (indices[i], indices[i + 1], indices[i + 2]);
            var face = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            if (Vector3.Dot(face, normals[a] + normals[b] + normals[c]) < 0f)
            {
                (indices[i + 1], indices[i + 2]) = (c, b);
            }
        }
    }

    /// <summary>Computes area-weighted smooth vertex normals.</summary>
    /// <param name="positions">The positions.</param>
    /// <param name="indices">Triangle indices (validated).</param>
    /// <returns>Unit normals (+Z for unused or degenerate vertices).</returns>
    public static Vector3[] ComputeVertexNormals(Vector3[] positions, uint[] indices)
    {
        var normals = new Vector3[positions.Length];
        for (var i = 0; i + 2 < indices.Length; i += 3)
        {
            var a = indices[i];
            var b = indices[i + 1];
            var c = indices[i + 2];
            var n = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            if (float.IsFinite(n.X) && float.IsFinite(n.Y) && float.IsFinite(n.Z))
            {
                normals[a] += n;
                normals[b] += n;
                normals[c] += n;
            }
        }

        for (var i = 0; i < normals.Length; i++)
        {
            var length = normals[i].Length();
            normals[i] = length > 1e-20f && float.IsFinite(length) ? normals[i] / length : Vector3.UnitZ;
        }

        return normals;
    }

    /// <summary>Converts an 8-bit sRGB-encoded value to linear.</summary>
    /// <param name="value">The value (0..255).</param>
    /// <returns>Linear 0..1.</returns>
    public static float SrgbToLinear(double value)
    {
        var c = (float)Math.Clamp(value / 255.0, 0.0, 1.0);
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    /// <summary>Converts linear RGB colours into degree-0 splats (point clouds without splat data).</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="positions">The positions.</param>
    /// <param name="colors">Linear colours (or null for mid grey).</param>
    /// <returns>A splat cloud of small isotropic opaque splats.</returns>
    public static SceneSplatCloud PointsAsSplats(string primPath, Vector3[] positions, Vector3[]? colors)
    {
        var bounds = BoundingBox3D.FromPoints(positions);
        var radius = Math.Max(bounds.Radius * 0.004f, 1e-4f);
        var scales = new Vector3[positions.Length];
        var rotations = new Quaternion[positions.Length];
        var opacities = new float[positions.Length];
        var sh = new float[positions.Length * 3];
        for (var i = 0; i < positions.Length; i++)
        {
            scales[i] = new Vector3(radius);
            rotations[i] = Quaternion.Identity;
            opacities[i] = 1f;
            var dc = ((colors?[i] ?? new Vector3(0.5f)) - new Vector3(0.5f)) / SplatMath.ShC0;
            sh[i * 3] = dc.X;
            sh[(i * 3) + 1] = dc.Y;
            sh[(i * 3) + 2] = dc.Z;
        }

        return new SceneSplatCloud(primPath, positions, scales, rotations, opacities, 0, sh);
    }

    /// <summary>Returns whether a vector is finite.</summary>
    /// <param name="v">The vector.</param>
    /// <returns>Whether every component is finite.</returns>
    public static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
