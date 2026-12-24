using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using static PreviewClone.Scene3D.Native.NativeUsdBindings;

namespace PreviewClone.Scene3D.Native;

/// <summary>
/// An owned <c>pv3d_stage</c> handle with typed wrappers over the C ABI. Every member must run on the
/// <see cref="UsdWorker"/> thread that created the stage (the native side rejects other threads with
/// <c>PV3D_E_WRONG_THREAD</c>). Failures throw the exception mapped by <see cref="Pv3dLibrary.Check"/>.
/// </summary>
internal sealed unsafe class NativeStage : IDisposable
{
    private ulong _handle;

    private NativeStage(ulong handle) => _handle = handle;

    /// <summary>Gets the native handle.</summary>
    public ulong Handle => _handle != 0 ? _handle : throw new ObjectDisposedException(nameof(NativeStage));

    /// <summary>Opens a USD or VDB file.</summary>
    /// <param name="path">The file path.</param>
    /// <param name="loadPayloads">Whether payloads are loaded.</param>
    /// <returns>The stage.</returns>
    public static NativeStage Open(string path, bool loadPayloads = true)
    {
        ulong handle;
        Pv3dLibrary.Check(pv3d_stage_open(path, loadPayloads ? Pv3d.LoadAll : Pv3d.LoadNone, &handle), $"Opening \"{Path.GetFileName(path)}\"");
        return new NativeStage(handle);
    }

    /// <summary>Creates an empty in-memory stage.</summary>
    /// <param name="upAxis">The up axis.</param>
    /// <param name="metersPerUnit">Metres per unit.</param>
    /// <returns>The stage.</returns>
    public static NativeStage CreateInMemory(UpAxis upAxis, double metersPerUnit)
    {
        ulong handle;
        Pv3dLibrary.Check(pv3d_stage_create_in_memory(upAxis == UpAxis.Z ? Pv3d.UpAxisZ : Pv3d.UpAxisY, metersPerUnit, &handle), "Creating an in-memory stage");
        return new NativeStage(handle);
    }

    /// <summary>Closes the stage (its extractions, Storm renderers and undo records too).</summary>
    public void Dispose()
    {
        var handle = _handle;
        _handle = 0;
        if (handle != 0)
        {
            _ = pv3d_stage_close(handle);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Stage metadata
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the stage metadata.</summary>
    /// <returns>The info.</returns>
    public Pv3dStageInfo GetInfo()
    {
        Pv3dStageInfo info;
        Pv3dLibrary.Check(pv3d_stage_get_info(Handle, &info), "Reading the stage metadata");
        return info;
    }

    /// <summary>Returns the default prim path ("" when none).</summary>
    /// <returns>The path.</returns>
    public string GetDefaultPrim()
    {
        var h = Handle;
        return Pv3dLibrary.CallText((b, c, r) => pv3d_stage_default_prim(h, b, c, r), "Reading the default prim");
    }

    /// <summary>Returns the stage warnings.</summary>
    /// <returns>The warnings.</returns>
    public List<string> GetWarnings()
    {
        var h = Handle;
        var count = stackalloc uint[1];
        return Pv3dLibrary.CallPacked((b, c, r) => pv3d_stage_warnings(h, b, c, r, count), "Reading the stage warnings");
    }

    /// <summary>Returns the used layer identifiers, root first.</summary>
    /// <returns>The layers.</returns>
    public List<string> GetLayers()
    {
        var h = Handle;
        var count = stackalloc uint[1];
        return Pv3dLibrary.CallPacked((b, c, r) => pv3d_stage_layers(h, b, c, r, count), "Reading the stage layers");
    }

    /// <summary>Reads an asset through ArAsset (USDZ members included), after the asset guard.</summary>
    /// <param name="resolvedPath">The resolved path from the extraction.</param>
    /// <param name="maxBytes">The largest accepted size.</param>
    /// <returns>The bytes, or <see langword="null"/> when larger than <paramref name="maxBytes"/>.</returns>
    public byte[]? ReadAsset(string resolvedPath, long maxBytes)
    {
        ulong required = 0;
        Pv3dLibrary.Check(pv3d_stage_read_asset(Handle, resolvedPath, null, 0, &required), $"Reading \"{resolvedPath}\"");
        if (required > (ulong)Math.Min(maxBytes, Array.MaxLength))
        {
            return null;
        }

        var bytes = new byte[required];
        fixed (byte* buffer = bytes)
        {
            Pv3dLibrary.Check(pv3d_stage_read_asset(Handle, resolvedPath, buffer, required, &required), $"Reading \"{resolvedPath}\"");
        }

        return bytes;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Traversal
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Returns the child prim paths of a prim.</summary>
    /// <param name="primPath">The prim path ("/" for root prims).</param>
    /// <returns>The children.</returns>
    public List<string> GetChildren(string primPath)
    {
        var h = Handle;
        var count = stackalloc uint[1];
        return Pv3dLibrary.CallPacked((b, c, r) => pv3d_prim_children(h, primPath, b, c, r, count), $"Listing the children of {primPath}");
    }

    /// <summary>Reads a prim summary.</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="timeCode">The time code.</param>
    /// <param name="flags">Receives the <c>PV3D_PRIM_*</c> flags.</param>
    /// <returns>The prim info.</returns>
    public ScenePrimInfo GetPrimInfo(string primPath, double timeCode, out uint flags)
    {
        var h = Handle;
        var info = stackalloc Pv3dPrimInfo[1];
        var text = Pv3dLibrary.CallPacked((b, c, r) => pv3d_prim_get_info(h, primPath, timeCode, info, b, c, r), $"Reading prim {primPath}");
        flags = info->flags;
        var typeName = text.Count > 1 ? text[1] : string.Empty;
        var kind = text.Count > 2 ? text[2] : string.Empty;
        var material = text.Count > 3 && ScenePath.IsValidPrimPath(text[3]) && text[3] != ScenePath.Root ? text[3] : null;
        BoundingBox3D? bounds = null;
        if ((flags & Pv3d.PrimHasLocalBounds) != 0)
        {
            var box = new BoundingBox3D(
                new Vector3((float)info->local_bounds_min[0], (float)info->local_bounds_min[1], (float)info->local_bounds_min[2]),
                new Vector3((float)info->local_bounds_max[0], (float)info->local_bounds_max[1], (float)info->local_bounds_max[2]));
            bounds = box.IsFinite ? box : null;
        }

        return new ScenePrimInfo(
            primPath,
            typeName,
            kind,
            (int)Math.Min(info->child_count, int.MaxValue),
            (flags & Pv3d.PrimInvisible) != 0 ? PrimVisibility.Invisible : PrimVisibility.Inherited,
            (flags & Pv3d.PrimActive) != 0,
            (flags & Pv3d.PrimInstanceProxy) != 0,
            (flags & Pv3d.PrimFileReferenceRoot) != 0,
            material,
            bounds)
        {
            IsImageable = (flags & Pv3d.PrimImageable) != 0,
        };
    }

    /// <summary>Lists the properties of a prim (Inspector "More").</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="timeCode">The time code.</param>
    /// <returns>The properties.</returns>
    public List<ScenePrimProperty> GetProperties(string primPath, double timeCode)
    {
        var context = $"Reading the properties of {primPath}";
        for (var attempt = 0; attempt < 4; attempt++)
        {
            uint required = 0;
            uint count = 0;
            Pv3dLibrary.Check(pv3d_prim_properties(Handle, primPath, timeCode, null, 0, &required, null, 0, &count), context);
            var text = new byte[Math.Max(required, 1u)];
            var flags = new uint[Math.Max(count, 1u)];
            int status;
            fixed (byte* pText = text)
            fixed (uint* pFlags = flags)
            {
                status = pv3d_prim_properties(Handle, primPath, timeCode, pText, (uint)text.Length, &required, pFlags, (uint)flags.Length, &count);
            }

            if (status == Pv3d.BufferTooSmall)
            {
                continue;
            }

            Pv3dLibrary.Check(status, context);
            var strings = Pv3dLibrary.Unpack(text.AsSpan(0, (int)Math.Min(required, (uint)text.Length)));
            var result = new List<ScenePrimProperty>((int)count);
            for (var i = 0; i < count && (i * 3) + 2 < strings.Count; i++)
            {
                result.Add(new ScenePrimProperty(
                    strings[i * 3],
                    strings[(i * 3) + 1],
                    strings[(i * 3) + 2],
                    (flags[i] & Pv3d.PropertyTimeVarying) != 0,
                    (flags[i] & Pv3d.PropertyCustom) != 0));
            }

            return result;
        }

        throw Pv3dLibrary.CreateException(Pv3d.BufferTooSmall, context);
    }

    /// <summary>Computes world matrices for prims (identity for unknown paths).</summary>
    /// <param name="paths">The prim paths.</param>
    /// <param name="timeCode">The time code.</param>
    /// <param name="timeVarying">Receives one flag per path when not <see langword="null"/>.</param>
    /// <returns>The matrices.</returns>
    public Matrix4x4[] GetWorldTransforms(IReadOnlyList<string> paths, double timeCode, bool[]? timeVarying = null)
    {
        var matrices = new Matrix4x4[paths.Count];
        if (paths.Count == 0)
        {
            return matrices;
        }

        var packed = Pv3dLibrary.Pack(paths as IReadOnlyCollection<string> ?? [.. paths]);
        var varying = new byte[paths.Count];
        fixed (byte* pPaths = packed)
        fixed (Matrix4x4* pMatrices = matrices)
        fixed (byte* pVarying = varying)
        {
            Pv3dLibrary.Check(pv3d_world_transforms(Handle, timeCode, pPaths, (uint)packed.Length, (uint)paths.Count, (float*)pMatrices, pVarying), "Computing world transforms");
        }

        if (timeVarying is not null)
        {
            for (var i = 0; i < Math.Min(timeVarying.Length, varying.Length); i++)
            {
                timeVarying[i] = varying[i] != 0;
            }
        }

        return matrices;
    }

    /// <summary>Begins an extraction.</summary>
    /// <param name="timeCode">The time code.</param>
    /// <param name="refineLevel">The subdivision refine level.</param>
    /// <param name="flags">The <c>PV3D_EXTRACT_*</c> flags.</param>
    /// <param name="pathFilter">Restrict meshes/points/volumes to these subtrees, or <see langword="null"/>.</param>
    /// <returns>The extraction (dispose it).</returns>
    public NativeExtraction Extract(double timeCode, int refineLevel, uint flags, IReadOnlyCollection<string>? pathFilter)
    {
        ulong extraction;
        Pv3dExtractCounts counts;
        if (pathFilter is { Count: > 0 })
        {
            var packed = Pv3dLibrary.Pack(pathFilter);
            fixed (byte* pFilter = packed)
            {
                Pv3dLibrary.Check(pv3d_extract_begin(Handle, timeCode, refineLevel, flags, pFilter, (uint)packed.Length, (uint)pathFilter.Count, &extraction, &counts), "Extracting the scene");
            }
        }
        else
        {
            Pv3dLibrary.Check(pv3d_extract_begin(Handle, timeCode, refineLevel, flags, null, 0, 0, &extraction, &counts), "Extracting the scene");
        }

        return new NativeExtraction(this, extraction, counts);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Edits (each returns an undo token)
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the local transform as common TRS.</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="timeCode">The time code.</param>
    /// <param name="flags">Receives <c>PV3D_XFORM_*</c> flags.</param>
    /// <returns>The transform.</returns>
    public TransformTrs GetTransform(string primPath, double timeCode, out uint flags)
    {
        Pv3dXform value;
        uint f;
        Pv3dLibrary.Check(pv3d_xform_get(Handle, primPath, timeCode, &value, &f), $"Reading the transform of {primPath}");
        flags = f;
        return FromNative(value);
    }

    /// <summary>Sets the local transform.</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="timeCode">The time code (keys are written there when the ops are animated).</param>
    /// <param name="value">The transform.</param>
    /// <returns>The undo token.</returns>
    public ulong SetTransform(string primPath, double timeCode, TransformTrs value)
    {
        var native = ToNative(value);
        Pv3dXform previous;
        ulong token;
        Pv3dLibrary.Check(pv3d_xform_set(Handle, primPath, timeCode, &native, &previous, &token), $"Transforming {primPath}");
        return token;
    }

    /// <summary>Sets visibility.</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="invisible">Whether the prim becomes invisible.</param>
    /// <returns>The undo token.</returns>
    public ulong SetVisibility(string primPath, bool invisible)
    {
        int previous;
        ulong token;
        Pv3dLibrary.Check(pv3d_visibility_set(Handle, primPath, invisible ? 1 : 0, &previous, &token), $"Changing the visibility of {primPath}");
        return token;
    }

    /// <summary>Reads a material channel.</summary>
    /// <param name="materialPath">The material path.</param>
    /// <param name="channel">The channel.</param>
    /// <returns>The value (a texture connection when connected).</returns>
    public MaterialInputValue GetMaterialChannel(string materialPath, MaterialChannel channel)
    {
        var h = Handle;
        var value = stackalloc Pv3dMaterialValue[1];
        var text = Pv3dLibrary.CallPacked((b, c, r) => pv3d_material_get_channel(h, materialPath, (uint)channel, value, b, c, r), $"Reading {channel} of {materialPath}");
        return FromNative(*value, text);
    }

    /// <summary>Sets a material channel.</summary>
    /// <param name="materialPath">The material path.</param>
    /// <param name="channel">The channel.</param>
    /// <param name="value">The value.</param>
    /// <returns>The undo token.</returns>
    public ulong SetMaterialChannel(string materialPath, MaterialChannel channel, MaterialInputValue value)
    {
        var native = default(Pv3dMaterialValue);
        byte[]? source = null;
        switch (value)
        {
            case MaterialColorValue color:
                native.kind = Pv3d.MatValueColor;
                native.value[0] = color.Linear.X;
                native.value[1] = color.Linear.Y;
                native.value[2] = color.Linear.Z;
                break;
            case MaterialScalarValue scalar:
                native.kind = Pv3d.MatValueScalar;
                native.value[0] = scalar.Value;
                break;
            case MaterialMetallicRoughnessValue mr:
                native.kind = Pv3d.MatValueMetallicRoughness;
                native.value[0] = mr.Metallic;
                native.value[1] = mr.Roughness;
                break;
            case MaterialTextureConnection connection:
                native.kind = Pv3d.MatValueTexture;
                source = Pv3dLibrary.Utf8Z(connection.SourcePath);
                break;
            case MaterialDetachTexture:
                native.kind = Pv3d.MatValueDetach;
                break;
            default:
                throw new ArgumentException($"Unsupported material value {value?.GetType().Name}.", nameof(value));
        }

        Pv3dMaterialValue previous;
        ulong token;
        uint required = 0;
        fixed (byte* pSource = source)
        {
            native.source_path = pSource;
            Pv3dLibrary.Check(pv3d_material_set_channel(Handle, materialPath, (uint)channel, &native, &previous, null, 0, &required, &token), $"Changing {channel} of {materialPath}");
        }

        return token;
    }

    /// <summary>Duplicates a prim next to its source.</summary>
    /// <param name="sourcePath">The source prim.</param>
    /// <param name="newPath">The new path, or <see langword="null"/> for a unique <c>_copy</c> name.</param>
    /// <param name="token">Receives the undo token.</param>
    /// <returns>The path of the duplicate.</returns>
    public string Duplicate(string sourcePath, string? newPath, out ulong token)
    {
        var h = Handle;
        var t = stackalloc ulong[1];
        var path = Pv3dLibrary.CallText((b, c, r) => pv3d_prim_duplicate(h, sourcePath, newPath, b, c, r, t), $"Duplicating {sourcePath}");
        token = *t;
        return path;
    }

    /// <summary>Reads a camera prim.</summary>
    /// <param name="primPath">The camera path.</param>
    /// <returns>The native camera.</returns>
    public Pv3dCamera GetCameraRaw(string primPath)
    {
        Pv3dCamera camera;
        Pv3dLibrary.Check(pv3d_camera_get(Handle, primPath, &camera), $"Reading camera {primPath}");
        return camera;
    }

    /// <summary>Adds a camera.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="cameraToWorld">Its placement.</param>
    /// <returns>The undo token.</returns>
    public ulong AddCamera(SceneCamera camera, Matrix4x4 cameraToWorld)
    {
        var native = ToNative(camera, default);
        ulong token;
        Pv3dLibrary.Check(pv3d_camera_add(Handle, camera.Path, &native, (float*)&cameraToWorld, &token), $"Adding camera {camera.Path}");
        return token;
    }

    /// <summary>Sets camera parameters (film-back offsets are preserved).</summary>
    /// <param name="camera">The new parameters.</param>
    /// <returns>The undo token.</returns>
    public ulong SetCamera(SceneCamera camera)
    {
        var native = ToNative(camera, GetCameraRaw(camera.Path));
        Pv3dCamera previous;
        ulong token;
        Pv3dLibrary.Check(pv3d_camera_set(Handle, camera.Path, &native, &previous, &token), $"Changing camera {camera.Path}");
        return token;
    }

    /// <summary>Removes a camera.</summary>
    /// <param name="primPath">The camera path.</param>
    /// <returns>The undo token.</returns>
    public ulong RemoveCamera(string primPath)
    {
        ulong token;
        Pv3dLibrary.Check(pv3d_camera_remove(Handle, primPath, &token), $"Removing camera {primPath}");
        return token;
    }

    /// <summary>Sets the stage up axis with the compensating root rotation.</summary>
    /// <param name="upAxis">The new up axis.</param>
    /// <returns>The undo token.</returns>
    public ulong SetUpAxis(UpAxis upAxis)
    {
        uint previous;
        ulong token;
        Pv3dLibrary.Check(pv3d_stage_set_up_axis(Handle, upAxis == UpAxis.Z ? Pv3d.UpAxisZ : Pv3d.UpAxisY, 0, &previous, &token), "Reorienting the stage");
        return token;
    }

    /// <summary>Undoes an edit by its token.</summary>
    /// <param name="token">The token.</param>
    public void Undo(ulong token) => Pv3dLibrary.Check(pv3d_edit_undo(Handle, token), "Undoing the edit");

    /// <summary>Releases an undo token without undoing (no-op for 0 or a closed stage).</summary>
    /// <param name="token">The token.</param>
    public void Release(ulong token)
    {
        if (token != 0 && _handle != 0)
        {
            _ = pv3d_edit_release(_handle, token);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Save and export
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Returns whether another program changed the file since it was opened or last saved.</summary>
    /// <returns>Whether <see cref="Save"/> would refuse to write.</returns>
    public bool SourceChanged()
    {
        int changed;
        Pv3dLibrary.Check(pv3d_stage_source_changed(Handle, &changed), "Checking the scene's file");
        return changed != 0;
    }

    /// <summary>Accepts the file as it is now on the disk, so that the next <see cref="Save"/> replaces it.</summary>
    public void AcceptSource() => Pv3dLibrary.Check(pv3d_stage_accept_source(Handle), "Checking the scene's file");

    /// <summary>
    /// Saves the root layer: the complete file is written elsewhere first and then replaces the original. A file that another
    /// program changed is refused (<see cref="Pv3d.Conflict"/>).
    /// </summary>
    public void Save() => Pv3dLibrary.Check(pv3d_stage_save(Handle), "Saving the scene");

    /// <summary>Exports the stage.</summary>
    /// <param name="path">The target path.</param>
    /// <param name="format">The <c>PV3D_FORMAT_*</c> value.</param>
    /// <param name="flags">The <c>PV3D_EXPORT_*</c> flags.</param>
    public void Export(string path, uint format, uint flags)
        => Pv3dLibrary.Check(pv3d_stage_export(Handle, path, format, flags), $"Exporting \"{Path.GetFileName(path)}\"");

    /// <summary>Extracts every member of a USDZ package into a folder.</summary>
    /// <param name="usdzPath">The package.</param>
    /// <param name="folder">The folder.</param>
    public static void UnpackUsdz(string usdzPath, string folder)
        => Pv3dLibrary.Check(pv3d_usdz_unpack(usdzPath, folder), $"Unpacking \"{Path.GetFileName(usdzPath)}\"");

    // ---------------------------------------------------------------------------------------------------------------
    // Authoring helpers
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Defines a triangle mesh.</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="mesh">The geometry (its prim path is ignored).</param>
    /// <param name="localTransform">An optional local matrix.</param>
    public void AuthorMesh(string primPath, SceneMesh mesh, Matrix4x4? localTransform)
    {
        var local = localTransform ?? Matrix4x4.Identity;
        fixed (Vector3* positions = mesh.Positions)
        fixed (Vector3* normals = mesh.Normals)
        fixed (Vector2* uv = mesh.Uv0)
        fixed (Vector4* colors = mesh.Colors)
        fixed (uint* indices = mesh.Indices)
        {
            var desc = new Pv3dAuthorMeshDesc
            {
                positions = (float*)positions,
                normals = (float*)normals,
                uv0 = (float*)uv,
                colors = (float*)colors,
                indices = indices,
                local_transform = localTransform is null ? null : (float*)&local,
                vertex_count = (uint)mesh.Positions.Length,
                index_count = (uint)mesh.Indices.Length,
                double_sided = mesh.DoubleSided ? 1 : 0,
            };
            Pv3dLibrary.Check(pv3d_author_mesh(Handle, primPath, &desc), $"Authoring mesh {primPath}");
        }
    }

    /// <summary>Defines <c>materialBind</c> GeomSubsets on a mesh.</summary>
    /// <param name="meshPath">The mesh.</param>
    /// <param name="names">The subset names.</param>
    /// <param name="faceStarts">Offsets into <paramref name="faceIndices"/> (names.Count + 1 entries).</param>
    /// <param name="faceIndices">The face indices.</param>
    public void AuthorSubsets(string meshPath, IReadOnlyList<string> names, uint[] faceStarts, uint[] faceIndices)
    {
        var packed = Pv3dLibrary.Pack(names as IReadOnlyCollection<string> ?? [.. names]);
        fixed (byte* pNames = packed)
        fixed (uint* pStarts = faceStarts)
        fixed (uint* pFaces = faceIndices)
        {
            Pv3dLibrary.Check(pv3d_author_mesh_subsets(Handle, meshPath, pNames, (uint)packed.Length, (uint)names.Count, pStarts, pFaces, (uint)faceIndices.Length), $"Authoring subsets of {meshPath}");
        }
    }

    /// <summary>Defines a Gaussian-splat particle field.</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="cloud">The splats.</param>
    public void AuthorSplats(string primPath, SceneSplatCloud cloud)
    {
        fixed (Vector3* positions = cloud.Positions)
        fixed (Vector3* scales = cloud.Scales)
        fixed (Quaternion* rotations = cloud.Rotations)
        fixed (float* opacities = cloud.Opacities)
        fixed (float* sh = cloud.ShCoefficients)
        {
            var desc = new Pv3dAuthorSplatsDesc
            {
                positions = (float*)positions,
                scales = (float*)scales,
                rotations = (float*)rotations,
                opacities = opacities,
                sh = sh,
                colors = null,
                count = (uint)cloud.Count,
                sh_degree = (uint)cloud.ShDegree,
            };
            Pv3dLibrary.Check(pv3d_author_points_splats(Handle, primPath, &desc), $"Authoring splats {primPath}");
        }
    }

    /// <summary>Defines a UsdPreviewSurface material.</summary>
    /// <param name="material">The material (its path is the prim path).</param>
    /// <param name="textureFile">Maps a texture to an absolute file path, or <see langword="null"/> to skip it.</param>
    public void AuthorMaterial(ScenePbrMaterial material, Func<SceneTexture, string?> textureFile)
    {
        var baseColor = Utf8OrNull(material.BaseColorTexture, textureFile);
        var emissive = Utf8OrNull(material.EmissiveTexture, textureFile);
        var metallicRoughness = Utf8OrNull(material.MetallicRoughnessTexture, textureFile);
        var normal = Utf8OrNull(material.NormalTexture, textureFile);
        var occlusion = Utf8OrNull(material.OcclusionTexture, textureFile);
        var opacity = Utf8OrNull(material.OpacityTexture, textureFile);
        var transform = (material.BaseColorTexture ?? material.MetallicRoughnessTexture ?? material.EmissiveTexture)?.UvTransform ?? TextureTransform2D.Identity;
        var wrapSource = material.BaseColorTexture ?? material.MetallicRoughnessTexture ?? material.EmissiveTexture;
        fixed (byte* pBase = baseColor)
        fixed (byte* pEmissive = emissive)
        fixed (byte* pMr = metallicRoughness)
        fixed (byte* pNormal = normal)
        fixed (byte* pOcclusion = occlusion)
        fixed (byte* pOpacity = opacity)
        {
            var desc = default(Pv3dAuthorMaterialDesc);
            desc.base_color[0] = material.BaseColor.X;
            desc.base_color[1] = material.BaseColor.Y;
            desc.base_color[2] = material.BaseColor.Z;
            desc.emissive[0] = material.Emissive.X;
            desc.emissive[1] = material.Emissive.Y;
            desc.emissive[2] = material.Emissive.Z;
            desc.metallic = material.Metallic;
            desc.roughness = material.Roughness;
            desc.opacity = material.Opacity;
            desc.opacity_threshold = material.OpacityThreshold;
            desc.ior = material.Ior;
            desc.clearcoat = material.Clearcoat;
            desc.clearcoat_roughness = material.ClearcoatRoughness;
            desc.use_specular_workflow = material.UseSpecularWorkflow ? 1 : 0;
            desc.specular_color[0] = material.SpecularColor.X;
            desc.specular_color[1] = material.SpecularColor.Y;
            desc.specular_color[2] = material.SpecularColor.Z;
            desc.base_color_texture = pBase;
            desc.emissive_texture = pEmissive;
            desc.metallic_roughness_texture = pMr;
            desc.normal_texture = pNormal;
            desc.occlusion_texture = pOcclusion;
            desc.opacity_texture = pOpacity;
            desc.uv_translation[0] = transform.Translation.X;
            desc.uv_translation[1] = transform.Translation.Y;
            desc.uv_rotation_degrees = transform.RotationDegrees;
            desc.uv_scale[0] = transform.Scale.X;
            desc.uv_scale[1] = transform.Scale.Y;
            desc.wrap_s = (uint)(wrapSource?.WrapS ?? TextureWrap.UseMetadata);
            desc.wrap_t = (uint)(wrapSource?.WrapT ?? TextureWrap.UseMetadata);
            Pv3dLibrary.Check(pv3d_author_material_pbr(Handle, material.Path, &desc), $"Authoring material {material.Path}");
        }
    }

    /// <summary>Binds a material to a prim.</summary>
    /// <param name="primPath">The prim.</param>
    /// <param name="materialPath">The material.</param>
    public void BindMaterial(string primPath, string materialPath)
        => Pv3dLibrary.Check(pv3d_author_bind_material(Handle, primPath, materialPath), $"Binding {materialPath} to {primPath}");

    /// <summary>Defines a volume from a .vdb file.</summary>
    /// <param name="primPath">The volume prim.</param>
    /// <param name="vdbPath">The .vdb file.</param>
    public void AuthorVolumeFromVdb(string primPath, string vdbPath)
        => Pv3dLibrary.Check(pv3d_author_volume_from_vdb(Handle, primPath, vdbPath), $"Authoring volume {primPath}");

    /// <summary>Defines a camera.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="cameraToWorld">Its placement.</param>
    public void AuthorCamera(SceneCamera camera, Matrix4x4 cameraToWorld)
    {
        var native = ToNative(camera, default);
        Pv3dLibrary.Check(pv3d_author_camera(Handle, camera.Path, &native, (float*)&cameraToWorld), $"Authoring camera {camera.Path}");
    }

    /// <summary>Defines an Xform.</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="localTransform">An optional local matrix.</param>
    public void AuthorXform(string primPath, Matrix4x4? localTransform)
    {
        var local = localTransform ?? Matrix4x4.Identity;
        Pv3dLibrary.Check(pv3d_author_xform(Handle, primPath, localTransform is null ? null : (float*)&local), $"Authoring {primPath}");
    }

    /// <summary>Sets stage metadata.</summary>
    /// <param name="defaultPrim">The default prim name or path, or <see langword="null"/> to keep it.</param>
    /// <param name="start">Start time code (NaN keeps).</param>
    /// <param name="end">End time code (NaN keeps).</param>
    /// <param name="timeCodesPerSecond">Time codes per second (NaN keeps).</param>
    public void AuthorStageMetadata(string? defaultPrim, double start, double end, double timeCodesPerSecond)
        => Pv3dLibrary.Check(pv3d_author_stage_metadata(Handle, defaultPrim, start, end, timeCodesPerSecond), "Writing the stage metadata");

    /// <summary>Writes a .vdb file with one dense float grid (fixtures and importers).</summary>
    /// <param name="path">The file.</param>
    /// <param name="gridName">The grid name.</param>
    /// <param name="dimensions">The grid size.</param>
    /// <param name="density">The voxels (x fastest).</param>
    /// <param name="voxelSize">The voxel size.</param>
    /// <param name="origin">The world origin.</param>
    public static void WriteDenseVdb(string path, string gridName, VolumeDimensions dimensions, float[] density, double voxelSize, Vector3 origin)
    {
        if (density.LongLength != dimensions.VoxelCount)
        {
            throw new ArgumentException("The density array does not match the dimensions.", nameof(density));
        }

        var dims = stackalloc int[3] { dimensions.X, dimensions.Y, dimensions.Z };
        var o = stackalloc double[3] { origin.X, origin.Y, origin.Z };
        fixed (float* pDensity = density)
        {
            Pv3dLibrary.Check(pv3d_vdb_write_dense(path, gridName, dims, pDensity, voxelSize, o), $"Writing \"{Path.GetFileName(path)}\"");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Conversions
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Converts a native camera to a <see cref="SceneCamera"/>.</summary>
    /// <param name="path">The camera path.</param>
    /// <param name="c">The native camera.</param>
    /// <returns>The camera.</returns>
    public static SceneCamera FromNative(string path, in Pv3dCamera c)
    {
        static double Pos(double value, double fallback) => value > 0 && double.IsFinite(value) ? value : fallback;
        static double NonNeg(double value) => value >= 0 && double.IsFinite(value) ? value : 0;
        var near = Pos(c.clipping_near, 1.0);
        return new SceneCamera(path)
        {
            Projection = c.projection == Pv3d.ProjectionOrthographic ? CameraProjection.Orthographic : CameraProjection.Perspective,
            Kind = c.kind == Pv3d.CameraImmersive ? CameraKind.Immersive : CameraKind.Standard,
            FocalLengthMm = Pos(c.focal_length_mm, SceneCamera.DefaultFocalLengthMm),
            HorizontalApertureMm = Pos(c.horizontal_aperture_mm, SceneCamera.DefaultHorizontalApertureMm),
            VerticalApertureMm = Pos(c.vertical_aperture_mm, SceneCamera.DefaultVerticalApertureMm),
            ClippingNear = near,
            ClippingFar = Math.Max(Pos(c.clipping_far, 1_000_000.0), near),
            FocusDistance = NonNeg(c.focus_distance),
            FStop = NonNeg(c.f_stop),
            IpdMm = Pos(c.ipd_mm, SceneCamera.DefaultIpdMm),
            ConvergenceDistance = NonNeg(c.convergence_distance),
            ResolutionWidth = c.resolution_width > 0 ? c.resolution_width : 1920,
            ResolutionHeight = c.resolution_height > 0 ? c.resolution_height : 1080,
            IsLocked = c.is_locked != 0,
        };
    }

    /// <summary>Converts a <see cref="SceneCamera"/> to the native struct, keeping the film-back offsets of a template.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="template">The current native camera (offsets are kept), or default.</param>
    /// <returns>The native camera.</returns>
    public static Pv3dCamera ToNative(SceneCamera camera, Pv3dCamera template) => template with
    {
        projection = camera.Projection == CameraProjection.Orthographic ? Pv3d.ProjectionOrthographic : Pv3d.ProjectionPerspective,
        kind = camera.Kind == CameraKind.Immersive ? Pv3d.CameraImmersive : Pv3d.CameraStandard,
        focal_length_mm = camera.FocalLengthMm,
        horizontal_aperture_mm = camera.HorizontalApertureMm,
        vertical_aperture_mm = camera.VerticalApertureMm,
        clipping_near = camera.ClippingNear,
        clipping_far = camera.ClippingFar,
        focus_distance = camera.FocusDistance,
        f_stop = camera.FStop,
        ipd_mm = camera.IpdMm,
        convergence_distance = camera.ConvergenceDistance,
        resolution_width = camera.ResolutionWidth,
        resolution_height = camera.ResolutionHeight,
        is_locked = camera.IsLocked ? 1 : 0,
    };

    private static TransformTrs FromNative(in Pv3dXform x)
    {
        fixed (Pv3dXform* p = &x)
        {
            return new TransformTrs(
                new Vector3((float)p->translate[0], (float)p->translate[1], (float)p->translate[2]),
                new Vector3(p->rotate_xyz_degrees[0], p->rotate_xyz_degrees[1], p->rotate_xyz_degrees[2]),
                new Vector3(p->scale[0], p->scale[1], p->scale[2]),
                new Vector3(p->pivot[0], p->pivot[1], p->pivot[2]));
        }
    }

    private static Pv3dXform ToNative(TransformTrs t)
    {
        var x = default(Pv3dXform);
        x.translate[0] = t.Translate.X;
        x.translate[1] = t.Translate.Y;
        x.translate[2] = t.Translate.Z;
        x.rotate_xyz_degrees[0] = t.RotateXyzDegrees.X;
        x.rotate_xyz_degrees[1] = t.RotateXyzDegrees.Y;
        x.rotate_xyz_degrees[2] = t.RotateXyzDegrees.Z;
        x.scale[0] = t.Scale.X;
        x.scale[1] = t.Scale.Y;
        x.scale[2] = t.Scale.Z;
        x.pivot[0] = t.Pivot.X;
        x.pivot[1] = t.Pivot.Y;
        x.pivot[2] = t.Pivot.Z;
        return x;
    }

    private static MaterialInputValue FromNative(in Pv3dMaterialValue v, List<string> text)
    {
        fixed (Pv3dMaterialValue* p = &v)
        {
            return p->kind switch
            {
                Pv3d.MatValueTexture when text.Count > 0 && text[0].Length > 0 => new MaterialTextureConnection(text[0], text.Count > 1 ? text[1] : string.Empty),
                Pv3d.MatValueColor => new MaterialColorValue(new Vector3(p->value[0], p->value[1], p->value[2])),
                Pv3d.MatValueMetallicRoughness => new MaterialMetallicRoughnessValue(p->value[0], p->value[1]),
                _ => new MaterialScalarValue(p->value[0]),
            };
        }
    }

    private static byte[]? Utf8OrNull(SceneTexture? texture, Func<SceneTexture, string?> textureFile)
        => texture is not null && textureFile(texture) is { Length: > 0 } file ? Pv3dLibrary.Utf8Z(file) : null;
}

/// <summary>A running <c>pv3d_extraction</c> (released on dispose). Worker thread only.</summary>
internal sealed unsafe class NativeExtraction : IDisposable
{
    private readonly NativeStage _stage;
    private ulong _handle;

    /// <summary>Initializes a new instance of the <see cref="NativeExtraction"/> class.</summary>
    /// <param name="stage">The stage.</param>
    /// <param name="handle">The extraction handle.</param>
    /// <param name="counts">The counts.</param>
    public NativeExtraction(NativeStage stage, ulong handle, Pv3dExtractCounts counts)
    {
        _stage = stage;
        _handle = handle;
        Counts = counts;
    }

    /// <summary>Gets the counts.</summary>
    public Pv3dExtractCounts Counts { get; }

    private ulong Handle => _handle != 0 ? _handle : throw new ObjectDisposedException(nameof(NativeExtraction));

    /// <summary>Releases the extraction.</summary>
    public void Dispose()
    {
        var handle = _handle;
        _handle = 0;
        if (handle != 0)
        {
            _ = pv3d_extract_end(handle);
        }
    }

    /// <summary>Returns the extraction warnings.</summary>
    /// <returns>The warnings.</returns>
    public List<string> GetWarnings()
    {
        var h = Handle;
        var count = stackalloc uint[1];
        return Pv3dLibrary.CallPacked((b, c, r) => pv3d_extract_warnings(h, b, c, r, count), "Reading the extraction warnings");
    }

    /// <summary>Returns time-varying prim paths.</summary>
    /// <param name="which"><see cref="Pv3d.VaryingTransforms"/> or <see cref="Pv3d.VaryingGeometry"/>.</param>
    /// <returns>The paths.</returns>
    public List<string> GetTimeVarying(uint which)
    {
        var h = Handle;
        var count = stackalloc uint[1];
        return Pv3dLibrary.CallPacked((b, c, r) => pv3d_extract_time_varying(h, which, b, c, r, count), "Reading time-varying prims");
    }

    /// <summary>Describes mesh i.</summary>
    /// <param name="index">The index.</param>
    /// <returns>The header.</returns>
    public MeshHeader GetMeshHeader(uint index)
    {
        var h = Handle;
        var info = stackalloc Pv3dMeshInfo[1];
        var text = Pv3dLibrary.CallPacked((b, c, r) => pv3d_extract_mesh_info(h, index, info, b, c, r), "Reading a mesh");
        var primPath = text.Count > 0 ? text[0] : string.Empty;
        var transformPath = text.Count > 1 && text[1].Length > 0 ? text[1] : primPath;
        var subsets = new string?[info->part_count];
        for (var i = 0; i < subsets.Length; i++)
        {
            var s = text.Count > 2 + i ? text[2 + i] : string.Empty;
            subsets[i] = s.Length > 0 && ScenePath.IsValidPrimPath(s) ? s : null;
        }

        return new MeshHeader(index, *info, primPath, transformPath, subsets);
    }

    /// <summary>Copies the arrays of a mesh.</summary>
    /// <param name="header">The header from <see cref="GetMeshHeader"/>.</param>
    /// <param name="materialPath">Maps a material index to its path (or null).</param>
    /// <returns>The mesh.</returns>
    public SceneMesh ReadMesh(MeshHeader header, Func<int, string?> materialPath)
    {
        var info = header.Info;
        var n = (int)info.vertex_count;
        var positions = new Vector3[n];
        var normals = (info.flags & Pv3d.MeshHasNormals) != 0 ? new Vector3[n] : null;
        var uv = (info.flags & Pv3d.MeshHasUv0) != 0 ? new Vector2[n] : null;
        var tangents = (info.flags & Pv3d.MeshHasTangents) != 0 ? new Vector4[n] : null;
        var colors = (info.flags & Pv3d.MeshHasColors) != 0 ? new Vector4[n] : null;
        var indices = new uint[info.index_count];
        var parts = new Pv3dMeshPart[Math.Max(info.part_count, 1u)];
        var instanced = (info.flags & Pv3d.MeshInstanced) != 0;
        var instances = instanced ? new Matrix4x4[info.instance_count] : null;
        fixed (Vector3* pPositions = positions)
        fixed (Vector3* pNormals = normals)
        fixed (Vector2* pUv = uv)
        fixed (Vector4* pTangents = tangents)
        fixed (Vector4* pColors = colors)
        fixed (uint* pIndices = indices)
        fixed (Pv3dMeshPart* pParts = parts)
        fixed (Matrix4x4* pInstances = instances)
        {
            var buffers = new Pv3dMeshBuffers
            {
                positions = (float*)pPositions,
                normals = (float*)pNormals,
                uv0 = (float*)pUv,
                tangents = (float*)pTangents,
                colors = (float*)pColors,
                indices = pIndices,
                parts = pParts,
                instance_transforms = (float*)pInstances,
                vertex_capacity = info.vertex_count,
                index_capacity = info.index_count,
                part_capacity = (uint)parts.Length,
                instance_capacity = instances is null ? 0 : (uint)instances.Length,
            };
            Pv3dLibrary.Check(pv3d_extract_mesh_data(Handle, header.Index, &buffers), $"Reading mesh {header.PrimPath}");
        }

        var meshParts = new List<MeshPart>((int)info.part_count);
        for (var i = 0; i < info.part_count; i++)
        {
            var part = parts[i];
            meshParts.Add(new MeshPart((int)part.start_index, (int)part.index_count, materialPath(part.material_index), header.SubsetPaths[i]));
        }

        return new SceneMesh(header.PrimPath, positions, indices, meshParts, normals, uv, tangents, colors, (info.flags & Pv3d.MeshDoubleSided) != 0)
        {
            InstanceTransforms = instances,
        };
    }

    /// <summary>Reads material i.</summary>
    /// <param name="index">The index.</param>
    /// <param name="path">Receives the material path.</param>
    /// <returns>The native material.</returns>
    public Pv3dMaterial GetMaterial(uint index, out string path)
    {
        var h = Handle;
        var material = stackalloc Pv3dMaterial[1];
        path = Pv3dLibrary.CallText((b, c, r) => pv3d_extract_material(h, index, material, b, c, r), "Reading a material");
        return *material;
    }

    /// <summary>Reads texture i.</summary>
    /// <param name="index">The index.</param>
    /// <param name="text">Receives key, authored asset path, resolved path and uv set.</param>
    /// <returns>The native texture.</returns>
    public Pv3dTexture GetTexture(uint index, out List<string> text)
    {
        var h = Handle;
        var texture = stackalloc Pv3dTexture[1];
        text = Pv3dLibrary.CallPacked((b, c, r) => pv3d_extract_texture(h, index, texture, b, c, r), "Reading a texture");
        return *texture;
    }

    /// <summary>Reads camera i.</summary>
    /// <param name="index">The index.</param>
    /// <returns>The camera.</returns>
    public SceneCamera GetCamera(uint index)
    {
        var h = Handle;
        var camera = stackalloc Pv3dCamera[1];
        var path = Pv3dLibrary.CallText((b, c, r) => pv3d_extract_camera(h, index, camera, b, c, r), "Reading a camera");
        return NativeStage.FromNative(path, *camera);
    }

    /// <summary>Reads light i.</summary>
    /// <param name="index">The index.</param>
    /// <param name="path">Receives the light path.</param>
    /// <returns>The native light.</returns>
    public Pv3dLight GetLight(uint index, out string path)
    {
        var h = Handle;
        var light = stackalloc Pv3dLight[1];
        path = Pv3dLibrary.CallText((b, c, r) => pv3d_extract_light(h, index, light, b, c, r), "Reading a light");
        return *light;
    }

    /// <summary>Describes points prim i.</summary>
    /// <param name="index">The index.</param>
    /// <param name="path">Receives the prim path.</param>
    /// <returns>The info.</returns>
    public Pv3dPointsInfo GetPointsInfo(uint index, out string path)
    {
        var h = Handle;
        var info = stackalloc Pv3dPointsInfo[1];
        path = Pv3dLibrary.CallText((b, c, r) => pv3d_extract_points_info(h, index, info, b, c, r), "Reading points");
        return *info;
    }

    /// <summary>Reads points prim i as a splat cloud (plain points become small isotropic splats).</summary>
    /// <param name="index">The index.</param>
    /// <param name="path">The prim path.</param>
    /// <param name="info">The info.</param>
    /// <returns>The splat cloud.</returns>
    public SceneSplatCloud ReadPoints(uint index, string path, in Pv3dPointsInfo info)
    {
        var count = (int)info.count;
        var splats = info.kind == Pv3d.PointsGaussianSplats;
        var degree = splats ? (int)Math.Min(info.sh_degree, 3u) : 0;
        var k = SplatMath.ShCoefficientCount(degree);
        var positions = new Vector3[count];
        var widths = splats ? null : new float[count];
        var colors = splats ? null : new Vector3[count];
        var scales = new Vector3[count];
        var rotations = new Quaternion[count];
        var opacities = new float[count];
        var sh = new float[(long)count * k * 3];
        fixed (Vector3* pPositions = positions)
        fixed (float* pWidths = widths)
        fixed (Vector3* pColors = colors)
        fixed (Vector3* pScales = scales)
        fixed (Quaternion* pRotations = rotations)
        fixed (float* pOpacities = opacities)
        fixed (float* pSh = sh)
        {
            var buffers = new Pv3dPointsBuffers
            {
                positions = (float*)pPositions,
                widths = pWidths,
                colors = (float*)pColors,
                scales = splats ? (float*)pScales : null,
                rotations = splats ? (float*)pRotations : null,
                opacities = splats ? pOpacities : null,
                sh = splats ? pSh : null,
                sh_capacity = splats ? (ulong)sh.LongLength : 0,
                capacity = (uint)count,
            };
            Pv3dLibrary.Check(pv3d_extract_points_data(Handle, index, &buffers), $"Reading points {path}");
        }

        if (!splats)
        {
            var bounds = BoundingBox3D.FromPoints(positions);
            var fallbackRadius = Math.Max(bounds.Radius * 0.005f, 1e-4f);
            for (var i = 0; i < count; i++)
            {
                var radius = widths![i] > 0 && float.IsFinite(widths[i]) ? widths[i] * 0.5f : fallbackRadius;
                scales[i] = new Vector3(radius);
                rotations[i] = Quaternion.Identity;
                opacities[i] = 1f;
                var color = colors![i];
                var dc = (color - new Vector3(0.5f)) / SplatMath.ShC0;
                sh[i * 3] = dc.X;
                sh[(i * 3) + 1] = dc.Y;
                sh[(i * 3) + 2] = dc.Z;
            }
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                opacities[i] = float.IsFinite(opacities[i]) ? Math.Clamp(opacities[i], 0f, 1f) : 0f;
                var s = scales[i];
                scales[i] = new Vector3(Sanitize(s.X), Sanitize(s.Y), Sanitize(s.Z));
                var q = rotations[i];
                var length = q.Length();
                rotations[i] = length > 1e-12f && float.IsFinite(length) ? Quaternion.Normalize(q) : Quaternion.Identity;
            }
        }

        return new SceneSplatCloud(path, positions, scales, rotations, opacities, degree, sh);

        static float Sanitize(float v) => v >= 0 && float.IsFinite(v) ? v : 0f;
    }

    /// <summary>Describes volume i at a voxel budget.</summary>
    /// <param name="index">The index.</param>
    /// <param name="maxVoxels">The voxel budget.</param>
    /// <param name="text">Receives prim path, density field path, density grid name, emission grid name.</param>
    /// <returns>The info.</returns>
    public Pv3dVolumeInfo GetVolumeInfo(uint index, ulong maxVoxels, out List<string> text)
    {
        var h = Handle;
        var info = stackalloc Pv3dVolumeInfo[1];
        text = Pv3dLibrary.CallPacked((b, c, r) => pv3d_extract_volume_info(h, index, maxVoxels, info, b, c, r), "Reading a volume");
        return *info;
    }

    /// <summary>Samples volume i densely.</summary>
    /// <param name="index">The index.</param>
    /// <param name="maxVoxels">The same budget as <see cref="GetVolumeInfo"/>.</param>
    /// <param name="voxels">The voxel count.</param>
    /// <param name="withEmission">Whether emission is read.</param>
    /// <returns>Density and emission.</returns>
    public (float[] Density, float[]? Emission) ReadVolume(uint index, ulong maxVoxels, long voxels, bool withEmission)
    {
        var density = new float[voxels];
        var emission = withEmission ? new float[voxels] : null;
        fixed (float* pDensity = density)
        fixed (float* pEmission = emission)
        {
            Pv3dLibrary.Check(pv3d_extract_volume_data(Handle, index, maxVoxels, pDensity, (ulong)voxels, pEmission, emission is null ? 0 : (ulong)voxels), "Sampling a volume");
        }

        return (density, emission);
    }

    /// <summary>Reads the bytes of a resolved asset through the stage.</summary>
    /// <param name="resolvedPath">The resolved path.</param>
    /// <param name="maxBytes">The size limit.</param>
    /// <returns>The bytes or <see langword="null"/>.</returns>
    public byte[]? ReadAsset(string resolvedPath, long maxBytes) => _stage.ReadAsset(resolvedPath, maxBytes);
}

/// <summary>The description of one extracted mesh.</summary>
/// <param name="Index">The mesh index in the extraction.</param>
/// <param name="Info">The native info.</param>
/// <param name="PrimPath">The mesh prim path.</param>
/// <param name="TransformPath">The prim whose world matrix places the mesh.</param>
/// <param name="SubsetPaths">The GeomSubset path per part (null for the whole mesh).</param>
internal sealed record MeshHeader(uint Index, Pv3dMeshInfo Info, string PrimPath, string TransformPath, string?[] SubsetPaths);

/// <summary>Native Storm helpers (probe once per process).</summary>
internal static unsafe class NativeStorm
{
    /// <summary>Probes Storm.</summary>
    /// <param name="caps">Receives the capabilities.</param>
    /// <returns>The reason when unavailable, or the GL renderer string.</returns>
    public static string Probe(out Pv3dStormCaps caps)
    {
        var c = stackalloc Pv3dStormCaps[1];
        var text = Pv3dLibrary.CallText((b, cap, r) => pv3d_storm_probe(c, b, cap, r), "Probing OpenUSD Storm");
        caps = *c;
        return text;
    }

    /// <summary>Creates a Storm renderer for a stage.</summary>
    /// <param name="stage">The stage.</param>
    /// <returns>The renderer handle.</returns>
    public static ulong Create(NativeStage stage)
    {
        ulong storm;
        Pv3dLibrary.Check(pv3d_storm_create(stage.Handle, &storm), "Starting OpenUSD Storm");
        return storm;
    }

    /// <summary>Renders into a caller RGBA16F buffer.</summary>
    /// <param name="storm">The renderer.</param>
    /// <param name="width">Width.</param>
    /// <param name="height">Height.</param>
    /// <param name="view">View matrix (row-vector).</param>
    /// <param name="projection">OpenGL projection (row-vector).</param>
    /// <param name="timeCode">Time code.</param>
    /// <param name="clearColor">Linear background.</param>
    /// <param name="selection">Selected prim paths.</param>
    /// <param name="environment">The environment that lights the scene, or <see langword="null"/>.</param>
    /// <returns>The pixels (width*height*8 bytes, rows top to bottom).</returns>
    public static byte[] Render(ulong storm, int width, int height, Matrix4x4 view, Matrix4x4 projection, double timeCode, Vector4 clearColor, IReadOnlyCollection<string> selection, StormEnvironment? environment)
    {
        var pixels = new byte[(long)width * height * 8];
        var v = stackalloc double[16];
        var p = stackalloc double[16];
        for (var i = 0; i < 16; i++)
        {
            v[i] = view[i / 4, i % 4];
            p[i] = projection[i / 4, i % 4];
        }

        var packed = selection.Count > 0 ? Pv3dLibrary.Pack(selection) : null;
        fixed (byte* pPixels = pixels)
        fixed (byte* pSelection = packed)
        fixed (byte* pEnvironment = environment is null ? null : System.Text.Encoding.UTF8.GetBytes(environment.MapPath + "\0"))
        {
            var settings = default(Pv3dStormSettings);
            settings.clear_color[0] = clearColor.X;
            settings.clear_color[1] = clearColor.Y;
            settings.clear_color[2] = clearColor.Z;
            settings.clear_color[3] = clearColor.W;
            settings.enable_lighting = 1;
            settings.enable_scene_materials = 1;
            settings.complexity_level = 1;
            settings.selection_paths = pSelection;
            settings.selection_bytes = packed is null ? 0 : (uint)packed.Length;
            settings.selection_count = (uint)selection.Count;
            settings.environment_map = pEnvironment;
            if (environment is not null)
            {
                for (var i = 0; i < 3; i++)
                {
                    settings.key_light_direction[i] = environment.KeyLightDirection[i];
                    settings.key_light_irradiance[i] = environment.KeyLightIrradiance[i];
                }
            }

            Pv3dLibrary.Check(pv3d_storm_render(storm, width, height, v, p, timeCode, &settings, (ushort*)pPixels, (ulong)width * (ulong)height * 4), "Rendering with OpenUSD Storm");
        }

        return pixels;
    }

    /// <summary>Destroys a Storm renderer (0 is a no-op).</summary>
    /// <param name="storm">The renderer.</param>
    public static void Destroy(ulong storm)
    {
        if (storm != 0)
        {
            _ = pv3d_storm_destroy(storm);
        }
    }
}
