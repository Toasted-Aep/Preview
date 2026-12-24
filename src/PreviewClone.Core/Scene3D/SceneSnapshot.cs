using System.Numerics;

namespace PreviewClone.Core.Scene3D;

/// <summary>
/// World transforms of the prims of a snapshot. Matrices follow the USD / <see cref="System.Numerics"/> row-vector
/// convention (<c>world = local · parentWorld</c>), so a <c>GfMatrix4d</c> maps element for element.
/// </summary>
public interface ISceneTransforms
{
    /// <summary>Returns the local-to-world matrix of a prim at a time code (identity for unknown paths).</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="timeCode">The time code.</param>
    /// <returns>The world matrix.</returns>
    Matrix4x4 GetWorld(string primPath, double timeCode);

    /// <summary>Returns whether the prim's world transform changes over time (it or an ancestor is animated).</summary>
    /// <param name="primPath">The prim path.</param>
    /// <returns>Whether the transform is time-varying.</returns>
    bool IsTimeVarying(string primPath);

    /// <summary>Gets the paths whose world transform is time-varying (the dirty set re-evaluated when the time changes).</summary>
    IReadOnlyCollection<string> TimeVaryingPaths { get; }
}

/// <summary>An <see cref="ISceneTransforms"/> with fixed world matrices (importers without animation, tests).</summary>
public sealed class StaticSceneTransforms : ISceneTransforms
{
    private readonly Dictionary<string, Matrix4x4> _world;

    /// <summary>Initializes the transforms.</summary>
    /// <param name="world">The world matrix per prim path; missing paths are identity.</param>
    public StaticSceneTransforms(IReadOnlyDictionary<string, Matrix4x4>? world = null)
    {
        _world = world is null ? new(StringComparer.Ordinal) : new(world, StringComparer.Ordinal);
    }

    /// <summary>Gets transforms where every prim is at identity.</summary>
    public static StaticSceneTransforms Identity { get; } = new();

    /// <inheritdoc />
    public IReadOnlyCollection<string> TimeVaryingPaths => [];

    /// <inheritdoc />
    public Matrix4x4 GetWorld(string primPath, double timeCode)
        => _world.TryGetValue(primPath, out var m) ? m : Matrix4x4.Identity;

    /// <inheritdoc />
    public bool IsTimeVarying(string primPath) => false;
}

/// <summary>What changed in a <see cref="SceneChange"/>.</summary>
[Flags]
public enum SceneChangeKind
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>World transforms of the listed prims (and their descendants).</summary>
    Transform = 1,

    /// <summary>Visibility of the listed prims.</summary>
    Visibility = 2,

    /// <summary>Material values or bindings.</summary>
    Material = 4,

    /// <summary>The prim hierarchy or the geometry set (prims, meshes, splats, volumes added, removed or re-extracted by an edit).</summary>
    Topology = 8,

    /// <summary>Cameras added, removed or changed.</summary>
    Cameras = 16,

    /// <summary>Stage-level data (up axis, time range, fork state, warnings).</summary>
    Stage = 32,

    /// <summary>
    /// The vertices of the listed prims were posed again (skinning or point animation during playback). The prim hierarchy is
    /// unchanged, so prim trees need no reload; renderers upload the new meshes.
    /// </summary>
    Geometry = 64,
}

/// <summary>An incremental change of a session's snapshot, so renderers can update only what changed.</summary>
/// <param name="Revision">The snapshot revision after the change.</param>
/// <param name="ChangedPrims">The affected prim paths (empty with <see cref="SceneChangeKind.Stage"/> means everything).</param>
/// <param name="Kind">What changed.</param>
public sealed record SceneChange(long Revision, IReadOnlyList<string> ChangedPrims, SceneChangeKind Kind)
{
    /// <summary>Returns whether the change includes <paramref name="kind"/>.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>Whether the flag is set.</returns>
    public bool Has(SceneChangeKind kind) => (Kind & kind) != 0;
}

/// <summary>
/// The render-agnostic snapshot every renderer consumes (M4-DESIGN §1). Produced by the native engine and by the managed
/// importers. Immutable: an edit produces a new snapshot with a higher <see cref="Revision"/>.
/// </summary>
public sealed class SceneSnapshot
{
    private readonly Dictionary<string, ScenePrimInfo> _prims;
    private readonly Dictionary<string, ScenePbrMaterial> _materials;

    /// <summary>Initializes and validates a snapshot.</summary>
    /// <param name="stageInfo">The stage information.</param>
    /// <param name="prims">The prims (unique paths).</param>
    /// <param name="meshes">The meshes.</param>
    /// <param name="materials">The materials (unique paths).</param>
    /// <param name="cameras">The cameras.</param>
    /// <param name="lights">The lights.</param>
    /// <param name="splatClouds">The splat clouds.</param>
    /// <param name="volumes">The volumes.</param>
    /// <param name="transforms">The world transforms.</param>
    /// <param name="revision">The revision (non-negative; increases with every change).</param>
    /// <exception cref="ArgumentException">Paths are duplicated or an argument is invalid.</exception>
    public SceneSnapshot(
        SceneStageInfo stageInfo,
        IReadOnlyList<ScenePrimInfo> prims,
        IReadOnlyList<SceneMesh> meshes,
        IReadOnlyList<ScenePbrMaterial> materials,
        IReadOnlyList<SceneCamera> cameras,
        IReadOnlyList<SceneLight> lights,
        IReadOnlyList<SceneSplatCloud> splatClouds,
        IReadOnlyList<SceneVolume> volumes,
        ISceneTransforms transforms,
        long revision)
    {
        ArgumentNullException.ThrowIfNull(stageInfo);
        ArgumentNullException.ThrowIfNull(prims);
        ArgumentNullException.ThrowIfNull(meshes);
        ArgumentNullException.ThrowIfNull(materials);
        ArgumentNullException.ThrowIfNull(cameras);
        ArgumentNullException.ThrowIfNull(lights);
        ArgumentNullException.ThrowIfNull(splatClouds);
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(transforms);
        ArgumentOutOfRangeException.ThrowIfNegative(revision);

        _prims = new Dictionary<string, ScenePrimInfo>(prims.Count, StringComparer.Ordinal);
        foreach (var prim in prims)
        {
            ArgumentNullException.ThrowIfNull(prim, nameof(prims));
            if (!_prims.TryAdd(prim.Path, prim))
            {
                throw new ArgumentException($"Prim {prim.Path} is listed twice.", nameof(prims));
            }
        }

        _materials = new Dictionary<string, ScenePbrMaterial>(materials.Count, StringComparer.Ordinal);
        foreach (var material in materials)
        {
            ArgumentNullException.ThrowIfNull(material, nameof(materials));
            if (!_materials.TryAdd(material.Path, material))
            {
                throw new ArgumentException($"Material {material.Path} is listed twice.", nameof(materials));
            }
        }

        StageInfo = stageInfo;
        Prims = prims;
        Meshes = meshes;
        Materials = materials;
        Cameras = cameras;
        Lights = lights;
        SplatClouds = splatClouds;
        Volumes = volumes;
        Transforms = transforms;
        Revision = revision;
    }

    /// <summary>Gets the stage information.</summary>
    public SceneStageInfo StageInfo { get; }

    /// <summary>Gets the prims.</summary>
    public IReadOnlyList<ScenePrimInfo> Prims { get; }

    /// <summary>Gets the meshes.</summary>
    public IReadOnlyList<SceneMesh> Meshes { get; }

    /// <summary>Gets the materials.</summary>
    public IReadOnlyList<ScenePbrMaterial> Materials { get; }

    /// <summary>Gets the cameras.</summary>
    public IReadOnlyList<SceneCamera> Cameras { get; }

    /// <summary>Gets the lights.</summary>
    public IReadOnlyList<SceneLight> Lights { get; }

    /// <summary>Gets the splat clouds.</summary>
    public IReadOnlyList<SceneSplatCloud> SplatClouds { get; }

    /// <summary>Gets the volumes.</summary>
    public IReadOnlyList<SceneVolume> Volumes { get; }

    /// <summary>Gets the world transforms.</summary>
    public ISceneTransforms Transforms { get; }

    /// <summary>Gets the revision.</summary>
    public long Revision { get; }

    /// <summary>Gets the total triangle count over all mesh instances.</summary>
    public long TriangleCount
    {
        get
        {
            long total = 0;
            foreach (var mesh in Meshes)
            {
                total += (long)mesh.TriangleCount * mesh.InstanceCount;
            }

            return total;
        }
    }

    /// <summary>Gets the total splat count.</summary>
    public long SplatCount => SplatClouds.Sum(static c => (long)c.Count);

    /// <summary>Returns the prim at <paramref name="path"/>, or <see langword="null"/>.</summary>
    /// <param name="path">The prim path.</param>
    /// <returns>The prim.</returns>
    public ScenePrimInfo? FindPrim(string path) => _prims.GetValueOrDefault(path);

    /// <summary>Returns the material at <paramref name="path"/>, or <see langword="null"/>.</summary>
    /// <param name="path">The material path.</param>
    /// <returns>The material.</returns>
    public ScenePbrMaterial? FindMaterial(string path) => _materials.GetValueOrDefault(path);

    /// <summary>Returns the direct children of <paramref name="path"/> among <see cref="Prims"/>, in snapshot order.</summary>
    /// <param name="path">The parent path (<see cref="ScenePath.Root"/> for top-level prims).</param>
    /// <returns>The children.</returns>
    public IReadOnlyList<ScenePrimInfo> GetChildren(string path) => Prims.Where(p => p.ParentPath == path).ToArray();

    /// <summary>
    /// Returns whether a prim is effectively visible: it and every listed ancestor are active and not
    /// <see cref="PrimVisibility.Invisible"/> (unknown paths count as visible).
    /// </summary>
    /// <param name="path">The prim path.</param>
    /// <returns>Whether the prim is visible.</returns>
    public bool IsEffectivelyVisible(string path)
    {
        for (var current = path; current is not null && current != ScenePath.Root; current = ScenePath.GetParent(current))
        {
            if (_prims.TryGetValue(current, out var prim) && (prim.Visibility == PrimVisibility.Invisible || !prim.IsActive))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Returns the world-space bounds of the given prims and their descendants (meshes, splats, volumes) at a time code, or of
    /// the whole scene when <paramref name="primPaths"/> is <see langword="null"/>. Invisible geometry is skipped.
    /// </summary>
    /// <param name="timeCode">The time code.</param>
    /// <param name="primPaths">The prims, or <see langword="null"/> for everything.</param>
    /// <returns>The bounds (<see cref="BoundingBox3D.Empty"/> when nothing matches).</returns>
    public BoundingBox3D ComputeWorldBounds(double timeCode, IReadOnlyCollection<string>? primPaths = null)
    {
        var bounds = BoundingBox3D.Empty;
        foreach (var mesh in Meshes)
        {
            if (Selected(mesh.PrimPath))
            {
                var world = Transforms.GetWorld(mesh.PrimPath, timeCode);
                if (mesh.InstanceTransforms is { } instances)
                {
                    foreach (var instance in instances)
                    {
                        bounds = bounds.Union(mesh.Bounds.Transform(instance * world));
                    }
                }
                else
                {
                    bounds = bounds.Union(mesh.Bounds.Transform(world));
                }
            }
        }

        foreach (var cloud in SplatClouds)
        {
            if (Selected(cloud.PrimPath))
            {
                bounds = bounds.Union(cloud.Bounds.Transform(Transforms.GetWorld(cloud.PrimPath, timeCode)));
            }
        }

        foreach (var volume in Volumes)
        {
            if (Selected(volume.PrimPath))
            {
                bounds = bounds.Union(volume.Bounds.Transform(Transforms.GetWorld(volume.PrimPath, timeCode)));
            }
        }

        return bounds;

        bool Selected(string geometryPath)
            => IsEffectivelyVisible(geometryPath)
               && (primPaths is null || primPaths.Any(p => ScenePath.IsDescendantOf(geometryPath, p, includeSelf: true)));
    }
}
