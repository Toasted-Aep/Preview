using System.Numerics;

namespace PreviewClone.Core.Scene3D;

/// <summary>The dimensions of a dense voxel grid.</summary>
/// <param name="X">Voxels along X.</param>
/// <param name="Y">Voxels along Y.</param>
/// <param name="Z">Voxels along Z.</param>
public readonly record struct VolumeDimensions(int X, int Y, int Z)
{
    /// <summary>Gets the total voxel count.</summary>
    public long VoxelCount => (long)X * Y * Z;

    /// <summary>Gets a value indicating whether every dimension is positive.</summary>
    public bool IsValid => X > 0 && Y > 0 && Z > 0;
}

/// <summary>The default volume shading (<c>UsdVol</c> volume material fallback).</summary>
/// <param name="DensityScale">The multiplier applied to the density grid (extinction per stage unit).</param>
/// <param name="Albedo">The single-scattering albedo in [0, 1].</param>
/// <param name="Emission">The linear emission colour (multiplied by the emission grid when present).</param>
public sealed record VolumeMaterial(float DensityScale, Vector3 Albedo, Vector3 Emission)
{
    /// <summary>Gets the default material: density ×1, white albedo 0.8, no emission.</summary>
    public static VolumeMaterial Default { get; } = new(1f, new Vector3(0.8f), Vector3.Zero);
}

/// <summary>
/// A dense, down-sampled voxel volume (from OpenVDB). Voxel <c>(x, y, z)</c> is at <c>Density[x + X·(y + Y·z)]</c>; the
/// voxel centre in index space is <c>(x+0.5, y+0.5, z+0.5)</c> and <see cref="WorldFromIndex"/> maps index space to the
/// prim's local space. Grids are loaded lazily.
/// </summary>
public sealed class SceneVolume
{
    private readonly Func<float[]> _density;
    private readonly Func<float[]>? _emission;

    /// <summary>Initializes a volume.</summary>
    /// <param name="primPath">The volume prim path.</param>
    /// <param name="dimensions">The grid dimensions.</param>
    /// <param name="density">Returns the density grid (<c>dimensions.VoxelCount</c> floats); called lazily.</param>
    /// <param name="worldFromIndex">The index-space → local-space matrix (row-vector convention).</param>
    /// <param name="emission">Returns the scalar emission grid of the same size, or <see langword="null"/>.</param>
    /// <param name="material">The default material, or <see langword="null"/> for <see cref="VolumeMaterial.Default"/>.</param>
    /// <exception cref="ArgumentException">The dimensions are invalid or the matrix is singular.</exception>
    public SceneVolume(
        string primPath,
        VolumeDimensions dimensions,
        Func<float[]> density,
        Matrix4x4 worldFromIndex,
        Func<float[]>? emission = null,
        VolumeMaterial? material = null)
    {
        PrimPath = ScenePath.Validate(primPath, nameof(primPath));
        if (!dimensions.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(dimensions), dimensions, "Every volume dimension must be positive.");
        }

        ArgumentNullException.ThrowIfNull(density);
        if (!Matrix4x4.Invert(worldFromIndex, out _))
        {
            throw new ArgumentException("The index-to-world matrix is singular.", nameof(worldFromIndex));
        }

        Dimensions = dimensions;
        _density = density;
        _emission = emission;
        WorldFromIndex = worldFromIndex;
        Material = material ?? VolumeMaterial.Default;
        VoxelSizeWorld = new Vector3(
            new Vector3(worldFromIndex.M11, worldFromIndex.M12, worldFromIndex.M13).Length(),
            new Vector3(worldFromIndex.M21, worldFromIndex.M22, worldFromIndex.M23).Length(),
            new Vector3(worldFromIndex.M31, worldFromIndex.M32, worldFromIndex.M33).Length());
        Bounds = new BoundingBox3D(Vector3.Zero, new Vector3(dimensions.X, dimensions.Y, dimensions.Z)).Transform(worldFromIndex);
    }

    /// <summary>Initializes a volume from an in-memory density grid.</summary>
    /// <param name="primPath">The volume prim path.</param>
    /// <param name="dimensions">The grid dimensions.</param>
    /// <param name="density">The density grid.</param>
    /// <param name="worldFromIndex">The index-space → local-space matrix.</param>
    /// <param name="emission">The emission grid, or <see langword="null"/>.</param>
    /// <param name="material">The default material.</param>
    /// <exception cref="ArgumentException">A grid has the wrong length.</exception>
    public SceneVolume(string primPath, VolumeDimensions dimensions, float[] density, Matrix4x4 worldFromIndex, float[]? emission = null, VolumeMaterial? material = null)
        : this(primPath, dimensions, ReturnChecked(density, dimensions, nameof(density)), worldFromIndex, emission is null ? null : ReturnChecked(emission, dimensions, nameof(emission)), material)
    {
    }

    /// <summary>Gets the prim path.</summary>
    public string PrimPath { get; }

    /// <summary>Gets the grid dimensions.</summary>
    public VolumeDimensions Dimensions { get; }

    /// <summary>Gets the index-space → local-space matrix.</summary>
    public Matrix4x4 WorldFromIndex { get; }

    /// <summary>Gets the size of one voxel in local units along each index axis.</summary>
    public Vector3 VoxelSizeWorld { get; }

    /// <summary>Gets a value indicating whether an emission grid exists.</summary>
    public bool HasEmission => _emission is not null;

    /// <summary>Gets the default material.</summary>
    public VolumeMaterial Material { get; }

    /// <summary>Gets the local bounds of the grid.</summary>
    public BoundingBox3D Bounds { get; }

    /// <summary>Gets the grid size in bytes (density plus emission, 4 bytes per voxel each).</summary>
    public long ByteSize => Dimensions.VoxelCount * sizeof(float) * (HasEmission ? 2 : 1);

    /// <summary>Loads the density grid.</summary>
    /// <returns>The grid.</returns>
    /// <exception cref="InvalidOperationException">The provider returned a grid of the wrong length.</exception>
    public float[] LoadDensity() => Check(_density(), "density");

    /// <summary>Loads the emission grid, or returns <see langword="null"/> when there is none.</summary>
    /// <returns>The grid.</returns>
    public float[]? LoadEmission() => _emission is null ? null : Check(_emission(), "emission");

    private float[] Check(float[] grid, string name)
        => grid is not null && grid.LongLength == Dimensions.VoxelCount
            ? grid
            : throw new InvalidOperationException($"The {name} grid of {PrimPath} has {grid?.LongLength ?? 0} voxels; {Dimensions.VoxelCount} expected.");

    private static Func<float[]> ReturnChecked(float[] grid, VolumeDimensions dimensions, string name)
    {
        ArgumentNullException.ThrowIfNull(grid, name);
        return grid.LongLength == dimensions.VoxelCount
            ? () => grid
            : throw new ArgumentException($"The grid has {grid.LongLength} voxels; {dimensions.VoxelCount} expected.", name);
    }
}
