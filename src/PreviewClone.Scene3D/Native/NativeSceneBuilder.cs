using System.Numerics;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Scene3D.Native;

/// <summary>
/// Builds and incrementally refreshes the <see cref="SceneSnapshot"/> of one native stage (worker thread only). It keeps the
/// extracted objects between refreshes so unchanged meshes, splat clouds and volumes are reused by reference (renderers
/// cache GPU resources per object), and re-extracts only time-varying geometry on time changes.
/// </summary>
internal sealed class NativeSceneBuilder
{
    /// <summary>The most prims listed in a snapshot; deeper hierarchies stay available through lazy child queries.</summary>
    public const int MaxSnapshotPrims = 200_000;

    private readonly NativeStage _stage;
    private readonly SceneBudget _budget;
    private readonly Dictionary<string, byte[]> _assetCache;
    private readonly List<ScenePrimInfo> _prims = [];
    private readonly Dictionary<string, int> _primIndex = new(StringComparer.Ordinal);
    private List<MeshEntry> _meshes = [];
    private List<ScenePbrMaterial> _materials = [];
    private List<SceneCamera> _cameras = [];
    private List<SceneLight> _lights = [];
    private List<PointsEntry> _points = [];
    private List<VolumeEntry> _volumes = [];
    private readonly Dictionary<string, string> _alias = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Matrix4x4> _world = new(StringComparer.Ordinal);
    private HashSet<string> _varyingTransforms = new(StringComparer.Ordinal);
    private HashSet<string> _varyingGeometry = new(StringComparer.Ordinal);
    private List<string> _extractionWarnings = [];
    private List<string> _hierarchyWarnings = [];
    private long _textureBytes;

    /// <summary>Initializes a new instance of the <see cref="NativeSceneBuilder"/> class.</summary>
    /// <param name="stage">The stage.</param>
    /// <param name="budget">The budgets.</param>
    /// <param name="assetCache">Texture bytes per resolved path (shared across rebuilds of the session).</param>
    public NativeSceneBuilder(NativeStage stage, SceneBudget budget, Dictionary<string, byte[]> assetCache)
    {
        _stage = stage;
        _budget = budget;
        _assetCache = assetCache;
    }

    /// <summary>Gets or sets the subdivision refine level.</summary>
    public int RefineLevel { get; set; } = 1;

    /// <summary>Gets a value indicating whether the stage holds 3D Gaussian splats.</summary>
    public bool HasGaussianSplats { get; private set; }

    /// <summary>Gets the stage metadata of the last rebuild.</summary>
    public Pv3dStageInfo Info { get; private set; }

    /// <summary>Gets the prim paths whose transforms vary over time.</summary>
    public IReadOnlyCollection<string> VaryingTransforms => _varyingTransforms;

    /// <summary>Gets the prim paths whose geometry varies over time.</summary>
    public IReadOnlyCollection<string> VaryingGeometry => _varyingGeometry;

    /// <summary>Rebuilds everything (hierarchy, extraction, transforms).</summary>
    /// <param name="timeCode">The time code.</param>
    /// <param name="reuseGeometry">Whether unchanged geometry objects may be reused.</param>
    public void Rebuild(double timeCode, bool reuseGeometry)
    {
        Info = _stage.GetInfo();
        ReadHierarchy(timeCode);
        Extract(timeCode, reuseGeometry);
        UpdateTransforms(timeCode);
    }

    /// <summary>Re-extracts render data (materials, cameras, lights; geometry reused when unchanged) and transforms.</summary>
    /// <param name="timeCode">The time code.</param>
    public void RefreshContent(double timeCode)
    {
        Extract(timeCode, reuseGeometry: true);
        UpdateTransforms(timeCode);
    }

    /// <summary>Re-reads the summaries of some prims (visibility, bindings).</summary>
    /// <param name="paths">The prims.</param>
    /// <param name="timeCode">The time code.</param>
    public void RefreshPrims(IEnumerable<string> paths, double timeCode)
    {
        foreach (var path in paths)
        {
            if (_primIndex.TryGetValue(path, out var index))
            {
                _prims[index] = _stage.GetPrimInfo(path, timeCode, out _);
            }
        }
    }

    /// <summary>Recomputes every world matrix at a time code.</summary>
    /// <param name="timeCode">The time code.</param>
    public void UpdateTransforms(double timeCode)
    {
        var paths = new List<string>(_prims.Count + _alias.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prim in _prims)
        {
            if (seen.Add(prim.Path))
            {
                paths.Add(prim.Path);
            }
        }

        foreach (var path in _alias.Values.Concat(_meshes.Select(static m => m.Mesh.PrimPath)).Concat(_points.Select(static p => p.Cloud.PrimPath))
                     .Concat(_volumes.Select(static v => v.Volume.PrimPath)).Concat(_cameras.Select(static c => c.Path)).Concat(_lights.Select(static l => l.Path)))
        {
            if (seen.Add(path))
            {
                paths.Add(path);
            }
        }

        var matrices = _stage.GetWorldTransforms(paths, timeCode);
        _world.Clear();
        for (var i = 0; i < paths.Count; i++)
        {
            _world[paths[i]] = matrices[i];
        }
    }

    /// <summary>Re-extracts time-varying geometry and transforms at a new time code.</summary>
    /// <param name="timeCode">The time code.</param>
    /// <returns>The changed prim paths and whether geometry changed, or <see langword="null"/> when nothing varies.</returns>
    public (IReadOnlyList<string> Changed, bool Geometry)? MoveToTime(double timeCode)
    {
        if (_varyingTransforms.Count == 0 && _varyingGeometry.Count == 0)
        {
            return null;
        }

        var changed = new List<string>(_varyingTransforms);
        var geometry = false;
        if (_varyingGeometry.Count > 0)
        {
            using var extraction = _stage.Extract(timeCode, RefineLevel, 0, _varyingGeometry);
            var materialPaths = MaterialIndexPaths(extraction);
            var ordinals = new Dictionary<(string, string), int>();
            for (uint i = 0; i < extraction.Counts.mesh_count; i++)
            {
                var header = extraction.GetMeshHeader(i);
                if (!ScenePath.IsValidPrimPath(header.PrimPath))
                {
                    continue;
                }

                var key = NextKey(ordinals, header.PrimPath, header.TransformPath);
                var index = _meshes.FindIndex(m => m.Key == key);
                if (index >= 0)
                {
                    _meshes[index] = new MeshEntry(key, extraction.ReadMesh(header, m => m >= 0 && m < materialPaths.Length ? materialPaths[m] : null), header.Info);
                    changed.Add(header.PrimPath);
                    geometry = true;
                }
            }

            for (uint i = 0; i < extraction.Counts.points_count; i++)
            {
                var info = extraction.GetPointsInfo(i, out var path);
                var index = _points.FindIndex(p => p.Cloud.PrimPath == path);
                if (index >= 0 && ScenePath.IsValidPrimPath(path))
                {
                    _points[index] = new PointsEntry(extraction.ReadPoints(i, path, info), info.count);
                    changed.Add(path);
                    geometry = true;
                }
            }
        }

        UpdateTransforms(timeCode);
        return (changed, geometry);
    }

    /// <summary>Creates the snapshot of the current state.</summary>
    /// <param name="sourceFormat">The document format.</param>
    /// <param name="sessionWarnings">Warnings added by the session (conversions, saves).</param>
    /// <param name="revision">The revision.</param>
    /// <returns>The snapshot.</returns>
    public SceneSnapshot CreateSnapshot(Format3D sourceFormat, IReadOnlyList<string> sessionWarnings, long revision)
    {
        var info = Info;
        var warnings = new List<string>();
        foreach (var warning in _stage.GetWarnings().Concat(_hierarchyWarnings).Concat(_extractionWarnings).Concat(sessionWarnings))
        {
            if (!warnings.Contains(warning))
            {
                warnings.Add(warning);
            }
        }

        // UsdStage::GetUsedLayers (pv3d layer_count) includes the stage's anonymous session layer; the Inspector counts
        // file layers only (root + sublayers + references + payloads).
        var layers = (int)Math.Max(1, (long)info.layer_count - 1);
        if (_budget.CheckLayers(layers) is { } layerViolation && !warnings.Contains(layerViolation.Message))
        {
            warnings.Add(layerViolation.Message);
        }

        var defaultPrim = _stage.GetDefaultPrim();
        if (defaultPrim.Length > 0 && !defaultPrim.StartsWith('/'))
        {
            defaultPrim = "/" + defaultPrim;
        }

        var stageInfo = new SceneStageInfo(
            info.up_axis == Pv3d.UpAxisZ ? UpAxis.Z : UpAxis.Y,
            info.meters_per_unit > 0 && double.IsFinite(info.meters_per_unit) ? info.meters_per_unit : 0.01,
            double.IsFinite(info.start_time_code) ? info.start_time_code : 0,
            double.IsFinite(info.end_time_code) ? Math.Max(info.end_time_code, double.IsFinite(info.start_time_code) ? info.start_time_code : 0) : 0,
            info.time_codes_per_second > 0 && double.IsFinite(info.time_codes_per_second) ? info.time_codes_per_second : 24,
            defaultPrim.Length > 0 ? defaultPrim : null,
            (info.flags & Pv3d.StageMultiLayer) != 0,
            layers,
            sourceFormat,
            warnings);
        var varying = new HashSet<string>(_varyingTransforms, StringComparer.Ordinal);
        varying.UnionWith(_varyingGeometry);
        var transforms = new NativeSceneTransforms(new Dictionary<string, Matrix4x4>(_world, StringComparer.Ordinal), new Dictionary<string, string>(_alias, StringComparer.Ordinal), varying);
        return new SceneSnapshot(
            stageInfo,
            [.. _prims],
            [.. _meshes.Select(static m => m.Mesh)],
            [.. _materials],
            [.. _cameras],
            [.. _lights],
            [.. _points.Select(static p => p.Cloud)],
            [.. _volumes.Select(static v => v.Volume)],
            transforms,
            revision);
    }

    private void ReadHierarchy(double timeCode)
    {
        _prims.Clear();
        _primIndex.Clear();
        _hierarchyWarnings = [];
        var stack = new Stack<string>();
        PushChildren(stack, ScenePath.Root);
        while (stack.Count > 0)
        {
            if (_prims.Count >= MaxSnapshotPrims)
            {
                _hierarchyWarnings.Add($"The scene has more than {MaxSnapshotPrims:N0} prims; the rest are listed when their parents are expanded.");
                break;
            }

            var path = stack.Pop();
            if (!ScenePath.IsValidPrimPath(path) || _primIndex.ContainsKey(path))
            {
                continue;
            }

            var prim = _stage.GetPrimInfo(path, timeCode, out _);
            _primIndex[path] = _prims.Count;
            _prims.Add(prim);
            if (prim.ChildCount > 0)
            {
                PushChildren(stack, path);
            }
        }
    }

    private void PushChildren(Stack<string> stack, string path)
    {
        var children = _stage.GetChildren(path);
        for (var i = children.Count - 1; i >= 0; i--)
        {
            stack.Push(children[i]);
        }
    }

    private void Extract(double timeCode, bool reuseGeometry)
    {
        using var extraction = _stage.Extract(timeCode, RefineLevel, 0, null);
        var warnings = extraction.GetWarnings();
        var textures = new Dictionary<int, SceneTexture?>();
        SceneTexture? Texture(int index) => index < 0 || index >= extraction.Counts.texture_count
            ? null
            : textures.TryGetValue(index, out var t) ? t : textures[index] = ReadTexture(extraction, (uint)index, warnings);

        // Materials (volume materials are kept aside for the volumes).
        var materials = new List<ScenePbrMaterial>();
        var materialPaths = new string?[extraction.Counts.material_count];
        var volumeMaterials = new Dictionary<int, VolumeMaterial>();
        var seenMaterials = new HashSet<string>(StringComparer.Ordinal);
        for (uint i = 0; i < extraction.Counts.material_count; i++)
        {
            var native = extraction.GetMaterial(i, out var path);
            if ((native.flags & Pv3d.MaterialVolume) != 0)
            {
                volumeMaterials[(int)i] = ToVolumeMaterial(native);
                continue;
            }

            if (!ScenePath.IsValidPrimPath(path) || path == ScenePath.Root)
            {
                path = $"/__PreviewCloneMaterial_{i}";
            }

            materialPaths[i] = path;
            if (seenMaterials.Add(path))
            {
                materials.Add(ToMaterial(path, native, Texture));
            }
        }

        string? MaterialPath(int index) => index >= 0 && index < materialPaths.Length ? materialPaths[index] : null;

        // Meshes.
        var previous = reuseGeometry ? _meshes.ToDictionary(static m => m.Key) : [];
        var meshes = new List<MeshEntry>((int)extraction.Counts.mesh_count);
        var ordinals = new Dictionary<(string, string), int>();
        long shownTriangles = 0, totalTriangles = 0;
        _alias.Clear();
        for (uint i = 0; i < extraction.Counts.mesh_count; i++)
        {
            var header = extraction.GetMeshHeader(i);
            if (!ScenePath.IsValidPrimPath(header.PrimPath))
            {
                continue;
            }

            // Triangle budget (M4-DESIGN §0): meshes past the budget are left out with one warning, never read.
            var triangles = (long)(header.Info.index_count / 3) * Math.Max(1u, header.Info.instance_count);
            totalTriangles += triangles;
            if (shownTriangles + triangles > _budget.MaxTriangles)
            {
                continue;
            }

            shownTriangles += triangles;
            var key = NextKey(ordinals, header.PrimPath, header.TransformPath);
            var mesh = previous.TryGetValue(key, out var old) && SameShape(old.Info, header.Info)
                ? old.Mesh
                : extraction.ReadMesh(header, MaterialPath);
            meshes.Add(new MeshEntry(key, mesh, header.Info));
            if (header.TransformPath != header.PrimPath && ScenePath.IsValidPrimPath(header.TransformPath))
            {
                _alias.TryAdd(header.PrimPath, header.TransformPath);
            }
        }

        if (_budget.CheckTriangles(totalTriangles) is { } triangleViolation)
        {
            warnings.Add(triangleViolation.Message);
        }

        // Cameras and lights.
        var cameras = new List<SceneCamera>();
        for (uint i = 0; i < extraction.Counts.camera_count; i++)
        {
            var camera = extraction.GetCamera(i);
            cameras.Add(camera);
        }

        var lights = new List<SceneLight>();
        for (uint i = 0; i < extraction.Counts.light_count; i++)
        {
            var native = extraction.GetLight(i, out var path);
            if (ScenePath.IsValidPrimPath(path))
            {
                lights.Add(ToLight(path, native, Texture));
            }
        }

        // Points and splats.
        var previousPoints = reuseGeometry ? _points.GroupBy(static p => p.Cloud.PrimPath).ToDictionary(static g => g.Key, static g => g.First()) : [];
        var points = new List<PointsEntry>();
        HasGaussianSplats = false;
        long shownSplats = 0, totalSplats = 0;
        for (uint i = 0; i < extraction.Counts.points_count; i++)
        {
            var info = extraction.GetPointsInfo(i, out var path);
            if (!ScenePath.IsValidPrimPath(path) || info.count == 0)
            {
                continue;
            }

            // Splat budget: clouds past the budget are left out (one warning).
            totalSplats += info.count;
            if (shownSplats + info.count > _budget.MaxSplats)
            {
                continue;
            }

            shownSplats += info.count;
            HasGaussianSplats |= info.kind == Pv3d.PointsGaussianSplats;
            points.Add(previousPoints.TryGetValue(path, out var old) && old.Count == info.count
                ? old
                : new PointsEntry(extraction.ReadPoints(i, path, info), info.count));
        }

        if (_budget.CheckSplats(totalSplats) is { } splatViolation)
        {
            warnings.Add(splatViolation.Message);
        }

        // Volumes.
        var maxVoxels = (ulong)Math.Min((long)Pv3d.MaxVolumeVoxels, _budget.MaxDenseVolumeBytes / sizeof(float));
        var previousVolumes = reuseGeometry ? _volumes.GroupBy(static v => v.Volume.PrimPath).ToDictionary(static g => g.Key, static g => g.First()) : [];
        var volumes = new List<VolumeEntry>();
        for (uint i = 0; i < extraction.Counts.volume_count; i++)
        {
            var info = extraction.GetVolumeInfo(i, maxVoxels, out var text);
            var path = text.Count > 0 ? text[0] : string.Empty;
            var dims = VolumeInfoDims(info);
            if (!ScenePath.IsValidPrimPath(path) || !dims.IsValid)
            {
                continue;
            }

            if (info.downsample > 1)
            {
                warnings.Add($"Volume {path} was down-sampled {info.downsample}x to fit the volume budget.");
            }

            if (previousVolumes.TryGetValue(path, out var old) && old.Volume.Dimensions == dims)
            {
                volumes.Add(old);
                continue;
            }

            var (density, emission) = extraction.ReadVolume(i, maxVoxels, dims.VoxelCount, info.has_emission != 0);
            var material = volumeMaterials.GetValueOrDefault(info.material_index) ?? VolumeMaterial.Default;
            volumes.Add(new VolumeEntry(new SceneVolume(path, dims, density, LocalFromIndex(info), emission, material)));
        }

        _varyingTransforms = new HashSet<string>(extraction.GetTimeVarying(Pv3d.VaryingTransforms).Where(ScenePath.IsValidPrimPath), StringComparer.Ordinal);
        _varyingGeometry = new HashSet<string>(extraction.GetTimeVarying(Pv3d.VaryingGeometry).Where(ScenePath.IsValidPrimPath), StringComparer.Ordinal);
        _extractionWarnings = warnings;
        _materials = materials;
        _meshes = meshes;
        _cameras = cameras;
        _lights = lights;
        _points = points;
        _volumes = volumes;
    }

    private string?[] MaterialIndexPaths(NativeExtraction extraction)
    {
        var paths = new string?[extraction.Counts.material_count];
        for (uint i = 0; i < paths.Length; i++)
        {
            var native = extraction.GetMaterial(i, out var path);
            paths[i] = (native.flags & Pv3d.MaterialVolume) != 0 ? null : ScenePath.IsValidPrimPath(path) && path != ScenePath.Root ? path : $"/__PreviewCloneMaterial_{i}";
        }

        return paths;
    }

    private static MeshKey NextKey(Dictionary<(string, string), int> ordinals, string primPath, string transformPath)
    {
        var ordinal = ordinals.GetValueOrDefault((primPath, transformPath));
        ordinals[(primPath, transformPath)] = ordinal + 1;
        return new MeshKey(primPath, transformPath, ordinal);
    }

    private static bool SameShape(Pv3dMeshInfo a, Pv3dMeshInfo b)
        => a.vertex_count == b.vertex_count && a.index_count == b.index_count && a.part_count == b.part_count
           && a.instance_count == b.instance_count && (a.flags & ~Pv3d.MeshInvisible) == (b.flags & ~Pv3d.MeshInvisible);

    private SceneTexture? ReadTexture(NativeExtraction extraction, uint index, List<string> warnings)
    {
        var native = extraction.GetTexture(index, out var text);
        var key = text.Count > 0 && text[0].Length > 0 ? text[0] : $"texture{index}";
        var asset = text.Count > 1 ? text[1] : string.Empty;
        var resolved = text.Count > 2 ? text[2] : string.Empty;
        var uvSet = text.Count > 3 && text[3].Length > 0 ? text[3] : "st";
        if ((native.flags & Pv3d.TextureRefused) != 0 || (native.flags & Pv3d.TextureResolved) == 0 || resolved.Length == 0)
        {
            return null;
        }

        if (!_assetCache.TryGetValue(resolved, out var bytes))
        {
            var remaining = _budget.MaxDecodedTextureBytes - _textureBytes;
            byte[]? read = null;
            try
            {
                read = remaining > 0 ? extraction.ReadAsset(resolved, remaining) : null;
            }
            catch (Scene3DNativeException ex)
            {
                warnings.Add($"Texture \"{asset}\" could not be read: {ex.Message}");
                return null;
            }

            if (read is null)
            {
                warnings.Add($"Texture \"{asset}\" was skipped: textures may use at most {_budget.MaxDecodedTextureBytes / (1024 * 1024)} MB in total.");
                return null;
            }

            bytes = read;
            _textureBytes += bytes.LongLength;
            _assetCache[resolved] = bytes;
        }

        var captured = bytes;
        unsafe
        {
            return new SceneTexture(
                key,
                asset.Length > 0 ? asset : resolved,
                () => captured,
                (TextureWrap)Math.Min(native.wrap_s, 4u),
                (TextureWrap)Math.Min(native.wrap_t, 4u),
                new Vector4(native.scale[0], native.scale[1], native.scale[2], native.scale[3]),
                new Vector4(native.bias[0], native.bias[1], native.bias[2], native.bias[3]),
                uvSet,
                (TextureColorSpace)Math.Min(native.color_space, 2u))
            {
                UvTransform = new TextureTransform2D(
                    new Vector2(native.uv_translation[0], native.uv_translation[1]),
                    float.IsFinite(native.uv_rotation_degrees) ? native.uv_rotation_degrees : 0f,
                    new Vector2(native.uv_scale[0], native.uv_scale[1])),
                Fallback = new Vector4(native.fallback[0], native.fallback[1], native.fallback[2], native.fallback[3]),
            };
        }
    }

    private static unsafe ScenePbrMaterial ToMaterial(string path, Pv3dMaterial m, Func<int, SceneTexture?> texture)
    {
        static float Unit(float v) => float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : 0f;
        static float NonNeg(float v) => float.IsFinite(v) && v > 0 ? v : 0f;
        static Vector3 Color(float* c) => new(NonNeg(c[0]), NonNeg(c[1]), NonNeg(c[2]));

        static TextureChannel Channel(uint channel) => channel switch
        {
            Pv3d.ChannelG => TextureChannel.Green,
            Pv3d.ChannelB => TextureChannel.Blue,
            Pv3d.ChannelA => TextureChannel.Alpha,
            _ => TextureChannel.Red,
        };

        // One texture with the glTF packing (roughness G, metalness B) or separate maps, each with its own channel. An input
        // without a texture keeps its authored constant.
        var metallic = m.metallic_texture;
        var roughness = m.roughness_texture;
        var packed = metallic.texture_index >= 0 && metallic.texture_index == roughness.texture_index && metallic.channel == Pv3d.ChannelB && roughness.channel == Pv3d.ChannelG;
        var opacityTexture = texture(m.opacity_texture.texture_index);

        return new ScenePbrMaterial(path)
        {
            BaseColor = Color(m.base_color),
            BaseColorTexture = texture(m.base_color_texture.texture_index),
            Emissive = Color(m.emissive),
            EmissiveTexture = texture(m.emissive_texture.texture_index),
            Metallic = Unit(m.metallic),
            Roughness = Unit(m.roughness),
            MetallicRoughnessTexture = packed ? texture(metallic.texture_index) : null,
            MetallicTexture = packed ? null : texture(metallic.texture_index),
            MetallicChannel = Channel(metallic.channel),
            RoughnessTexture = packed ? null : texture(roughness.texture_index),
            RoughnessChannel = Channel(roughness.channel),
            UseSpecularWorkflow = (m.flags & Pv3d.MaterialSpecularWorkflow) != 0,
            SpecularColor = Color(m.specular_color),
            SpecularTexture = texture(m.specular_texture.texture_index),
            Opacity = Unit(m.opacity),
            OpacityTexture = opacityTexture,
            OpacityChannel = opacityTexture is null || m.opacity_texture.channel == Pv3d.ChannelRgb ? null : Channel(m.opacity_texture.channel),
            OpacityThreshold = Unit(m.opacity_threshold),
            Ior = float.IsFinite(m.ior) && m.ior >= 1f ? m.ior : 1.5f,
            NormalTexture = texture(m.normal_texture.texture_index),
            OcclusionTexture = texture(m.occlusion_texture.texture_index),
            OcclusionChannel = Channel(m.occlusion_texture.channel),
            Clearcoat = Unit(m.clearcoat),
            ClearcoatRoughness = Unit(m.clearcoat_roughness),
        };
    }

    private static unsafe VolumeMaterial ToVolumeMaterial(Pv3dMaterial m)
    {
        static float NonNeg(float v) => float.IsFinite(v) && v > 0 ? v : 0f;
        return new VolumeMaterial(
            NonNeg(m.volume_density_scale),
            new Vector3(NonNeg(m.volume_albedo[0]), NonNeg(m.volume_albedo[1]), NonNeg(m.volume_albedo[2])),
            new Vector3(NonNeg(m.volume_emission[0]), NonNeg(m.volume_emission[1]), NonNeg(m.volume_emission[2])));
    }

    private static unsafe SceneLight ToLight(string path, Pv3dLight l, Func<int, SceneTexture?> texture)
    {
        static float NonNeg(float v) => float.IsFinite(v) && v > 0 ? v : 0f;
        var kind = l.kind switch
        {
            Pv3d.LightDistant => SceneLightKind.Distant,
            Pv3d.LightRect => SceneLightKind.Rect,
            Pv3d.LightDisk => SceneLightKind.Disk,
            Pv3d.LightCylinder => SceneLightKind.Cylinder,
            Pv3d.LightDome => SceneLightKind.Dome,
            _ => SceneLightKind.Sphere,
        };
        return new SceneLight(path, kind)
        {
            Color = new Vector3(NonNeg(l.color[0]), NonNeg(l.color[1]), NonNeg(l.color[2])),
            Intensity = NonNeg(l.intensity),
            Exposure = float.IsFinite(l.exposure) ? l.exposure : 0f,
            ColorTemperature = (l.flags & 1) != 0 && l.color_temperature > 0 && float.IsFinite(l.color_temperature) ? l.color_temperature : null,
            Radius = NonNeg(l.radius),
            Width = NonNeg(l.width),
            Height = NonNeg(l.height),
            Length = NonNeg(l.length),
            AngleDegrees = float.IsFinite(l.angle) ? Math.Clamp(l.angle, 0f, 180f) : 0.53f,
            DomeTexture = texture(l.dome_texture_index),
            DomePole = (l.flags & 16) != 0 ? UpAxis.Z : UpAxis.Y,
            Normalize = (l.flags & 2) != 0,
        };
    }

    private static unsafe VolumeDimensions VolumeInfoDims(Pv3dVolumeInfo info) => new(info.dims[0], info.dims[1], info.dims[2]);

    private static unsafe Matrix4x4 LocalFromIndex(Pv3dVolumeInfo info)
    {
        var m = info.local_from_index;
        return new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
    }

    private readonly record struct MeshKey(string PrimPath, string TransformPath, int Ordinal);

    private sealed record MeshEntry(MeshKey Key, SceneMesh Mesh, Pv3dMeshInfo Info);

    private sealed record PointsEntry(SceneSplatCloud Cloud, uint Count);

    private sealed record VolumeEntry(SceneVolume Volume);
}

/// <summary>World matrices of a native snapshot (computed at the snapshot's time code), with mesh → transform-path aliases
/// for expanded PointInstancer prototypes.</summary>
internal sealed class NativeSceneTransforms : ISceneTransforms
{
    private readonly Dictionary<string, Matrix4x4> _world;
    private readonly Dictionary<string, string> _alias;
    private readonly HashSet<string> _varying;

    /// <summary>Initializes a new instance of the <see cref="NativeSceneTransforms"/> class.</summary>
    /// <param name="world">World matrix per prim path.</param>
    /// <param name="alias">Prim path → transform path.</param>
    /// <param name="varying">Time-varying paths.</param>
    public NativeSceneTransforms(Dictionary<string, Matrix4x4> world, Dictionary<string, string> alias, HashSet<string> varying)
    {
        _world = world;
        _alias = alias;
        _varying = varying;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> TimeVaryingPaths => _varying;

    /// <inheritdoc />
    public Matrix4x4 GetWorld(string primPath, double timeCode)
    {
        var path = _alias.TryGetValue(primPath, out var aliased) ? aliased : primPath;
        return _world.TryGetValue(path, out var world) ? world : Matrix4x4.Identity;
    }

    /// <inheritdoc />
    public bool IsTimeVarying(string primPath)
        => _varying.Contains(primPath) || (_alias.TryGetValue(primPath, out var aliased) && _varying.Contains(aliased));
}
