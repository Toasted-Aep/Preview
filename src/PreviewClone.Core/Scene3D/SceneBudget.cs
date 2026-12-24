using System.Globalization;

namespace PreviewClone.Core.Scene3D;

/// <summary>The resource a <see cref="SceneBudgetViolation"/> concerns.</summary>
public enum SceneBudgetKind
{
    /// <summary>Triangles over all mesh instances.</summary>
    Triangles,

    /// <summary>Gaussian splats.</summary>
    Splats,

    /// <summary>Dense volume voxels per axis.</summary>
    VolumeVoxels,

    /// <summary>Dense volume bytes.</summary>
    VolumeBytes,

    /// <summary>Texture width or height.</summary>
    TextureDimension,

    /// <summary>Total decoded texture bytes.</summary>
    TextureBytes,

    /// <summary>Layers in the stage.</summary>
    Layers,

    /// <summary>Vertices over all imported meshes.</summary>
    Vertices,
}

/// <summary>A budget that was exceeded; the content is reduced (never a crash) and the message is shown as a warning.</summary>
/// <param name="Kind">The resource.</param>
/// <param name="Actual">The requested amount.</param>
/// <param name="Limit">The budget.</param>
/// <param name="Message">The user-facing warning.</param>
public sealed record SceneBudgetViolation(SceneBudgetKind Kind, long Actual, long Limit, string Message);

/// <summary>
/// The 3D resource budgets of M4-DESIGN §0 ("budgets with warnings, no crashes"): 50 M triangles, 10 M splats, dense volumes
/// ≤ 512 MB and ≤ 512³ voxels after down-sampling, textures ≤ 16384² and ≤ 1 GB decoded in total, ≤ 2000 layers.
/// </summary>
/// <param name="MaxTriangles">The triangle budget.</param>
/// <param name="MaxSplats">The splat budget.</param>
/// <param name="MaxDenseVolumeBytes">The dense volume byte budget (per volume, density plus emission).</param>
/// <param name="MaxVolumeVoxelsPerAxis">The per-axis voxel budget of a dense volume.</param>
/// <param name="MaxTextureDimension">The largest texture width or height.</param>
/// <param name="MaxDecodedTextureBytes">The total decoded texture byte budget.</param>
/// <param name="MaxLayers">The layer budget.</param>
/// <param name="MaxVertices">The vertex budget of a managed import (three per triangle of the triangle budget).</param>
public sealed record SceneBudget(
    long MaxTriangles = 50_000_000,
    long MaxSplats = 10_000_000,
    long MaxDenseVolumeBytes = 512L * 1024 * 1024,
    int MaxVolumeVoxelsPerAxis = 512,
    int MaxTextureDimension = 16384,
    long MaxDecodedTextureBytes = 1L * 1024 * 1024 * 1024,
    int MaxLayers = 2000,
    long MaxVertices = 150_000_000)
{
    /// <summary>Gets the budgets of M4-DESIGN §0.</summary>
    public static SceneBudget Default { get; } = new();

    /// <summary>Checks a triangle count.</summary>
    /// <param name="triangles">The count.</param>
    /// <returns>The violation, or <see langword="null"/>.</returns>
    public SceneBudgetViolation? CheckTriangles(long triangles)
        => Check(SceneBudgetKind.Triangles, triangles, MaxTriangles, "The scene has {0} triangles; only the first {1} are shown.");

    /// <summary>Checks a vertex count.</summary>
    /// <param name="vertices">The count.</param>
    /// <returns>The violation, or <see langword="null"/>.</returns>
    public SceneBudgetViolation? CheckVertices(long vertices)
        => Check(SceneBudgetKind.Vertices, vertices, MaxVertices, "The scene has {0} vertices; the limit is {1}.");

    /// <summary>Checks a splat count.</summary>
    /// <param name="splats">The count.</param>
    /// <returns>The violation, or <see langword="null"/>.</returns>
    public SceneBudgetViolation? CheckSplats(long splats)
        => Check(SceneBudgetKind.Splats, splats, MaxSplats, "The scene has {0} splats; only the first {1} are shown.");

    /// <summary>Checks a layer count.</summary>
    /// <param name="layers">The count.</param>
    /// <returns>The violation, or <see langword="null"/>.</returns>
    public SceneBudgetViolation? CheckLayers(int layers)
        => Check(SceneBudgetKind.Layers, layers, MaxLayers, "The stage has {0} layers; layers beyond {1} were not loaded.");

    /// <summary>Checks a texture's size.</summary>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <returns>The violation (the texture is down-sampled), or <see langword="null"/>.</returns>
    public SceneBudgetViolation? CheckTextureDimension(int width, int height)
        => Check(SceneBudgetKind.TextureDimension, Math.Max(width, height), MaxTextureDimension, "A texture of {0} pixels was reduced to {1} pixels.");

    /// <summary>Checks the total decoded texture bytes.</summary>
    /// <param name="bytes">The total.</param>
    /// <returns>The violation, or <see langword="null"/>.</returns>
    public SceneBudgetViolation? CheckTextureBytes(long bytes)
        => Check(SceneBudgetKind.TextureBytes, bytes, MaxDecodedTextureBytes, "Textures need {0} bytes; textures beyond {1} bytes are shown untextured.");

    /// <summary>Evaluates a snapshot's triangle, splat, layer and volume budgets.</summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <returns>The violations (empty when within budget).</returns>
    public IReadOnlyList<SceneBudgetViolation> Evaluate(SceneSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var violations = new List<SceneBudgetViolation>();
        Add(CheckTriangles(snapshot.TriangleCount));
        Add(CheckSplats(snapshot.SplatCount));
        Add(CheckLayers(snapshot.StageInfo.LayerCount));
        foreach (var volume in snapshot.Volumes)
        {
            var d = volume.Dimensions;
            Add(Check(SceneBudgetKind.VolumeVoxels, Math.Max(d.X, Math.Max(d.Y, d.Z)), MaxVolumeVoxelsPerAxis, "A volume of {0} voxels per axis exceeds the {1} voxel budget."));
            Add(Check(SceneBudgetKind.VolumeBytes, volume.ByteSize, MaxDenseVolumeBytes, "A volume needs {0} bytes; the budget is {1} bytes."));
        }

        return violations;

        void Add(SceneBudgetViolation? violation)
        {
            if (violation is not null)
            {
                violations.Add(violation);
            }
        }
    }

    /// <summary>
    /// Returns the smallest integer down-sampling factor (≥ 1) that brings a dense grid within the per-axis voxel budget and
    /// the byte budget.
    /// </summary>
    /// <param name="dimensions">The source grid dimensions.</param>
    /// <param name="bytesPerVoxel">The bytes per voxel (4 for density, 8 with emission).</param>
    /// <returns>The factor.</returns>
    public int VolumeDownsampleFactor(VolumeDimensions dimensions, int bytesPerVoxel = sizeof(float))
    {
        if (!dimensions.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(dimensions));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerVoxel);
        var largest = Math.Max(dimensions.X, Math.Max(dimensions.Y, dimensions.Z));
        var factor = Math.Max(1, (int)Math.Ceiling(largest / (double)MaxVolumeVoxelsPerAxis));
        while (DownsampledDimensions(dimensions, factor).VoxelCount * bytesPerVoxel > MaxDenseVolumeBytes)
        {
            factor++;
        }

        return factor;
    }

    /// <summary>Returns the grid dimensions after down-sampling by a factor (each axis rounded up).</summary>
    /// <param name="dimensions">The source dimensions.</param>
    /// <param name="factor">The factor (≥ 1).</param>
    /// <returns>The reduced dimensions.</returns>
    public static VolumeDimensions DownsampledDimensions(VolumeDimensions dimensions, int factor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(factor);
        return new VolumeDimensions(Ceil(dimensions.X), Ceil(dimensions.Y), Ceil(dimensions.Z));

        int Ceil(int value) => (value + factor - 1) / factor;
    }

    /// <summary>Returns a texture size within <see cref="MaxTextureDimension"/>, keeping the aspect ratio.</summary>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <returns>The size to decode at.</returns>
    public (int Width, int Height) FitTexture(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var largest = Math.Max(width, height);
        if (largest <= MaxTextureDimension)
        {
            return (width, height);
        }

        var scale = MaxTextureDimension / (double)largest;
        return (Math.Max(1, (int)Math.Floor(width * scale)), Math.Max(1, (int)Math.Floor(height * scale)));
    }

    private static SceneBudgetViolation? Check(SceneBudgetKind kind, long actual, long limit, string format)
        => actual <= limit
            ? null
            : new SceneBudgetViolation(kind, actual, limit, string.Format(CultureInfo.InvariantCulture, format, actual.ToString("N0", CultureInfo.InvariantCulture), limit.ToString("N0", CultureInfo.InvariantCulture)));
}
