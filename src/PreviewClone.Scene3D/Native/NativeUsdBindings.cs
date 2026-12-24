using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PreviewClone.Scene3D.Native;

/// <summary>
/// <c>[LibraryImport]</c> declarations of every function of <c>native/Preview3DEngine/include/pv3d.h</c> (ABI 1), in header
/// order. Strings are marshalled as UTF-8; caller buffers are raw pointers (two-call protocol). The library is resolved by
/// <see cref="Pv3dLibrary"/> (never through the default probing paths). Handles are <c>uint64</c>.
/// </summary>
internal static unsafe partial class NativeUsdBindings
{
    /// <summary>The library name used by the imports; <see cref="Pv3dLibrary"/> maps it to the loaded module.</summary>
    public const string LibraryName = "Preview3DEngine";

    // Lifecycle, diagnostics and asset policy

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial uint pv3d_abi_version();

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_version(byte* buffer, uint capacity, uint* required);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_init(string? pluginRootUtf8);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_capabilities(uint* flags);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte* pv3d_last_error_utf8();

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_set_asset_policy(string? documentRootUtf8, uint flags);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_asset_path_allowed(string assetPathUtf8, int* allowed);

    // Stages

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_open(string pathUtf8, uint loadPolicy, ulong* outStage);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_create_in_memory(uint upAxis, double metersPerUnit, ulong* outStage);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_close(ulong stage);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_get_info(ulong stage, Pv3dStageInfo* outInfo);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_default_prim(ulong stage, byte* buffer, uint capacity, uint* required);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_warnings(ulong stage, byte* buffer, uint capacity, uint* required, uint* count);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_layers(ulong stage, byte* buffer, uint capacity, uint* required, uint* count);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_is_multilayer(ulong stage, int* isMultiLayer);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_read_asset(ulong stage, string resolvedPathUtf8, byte* buffer, ulong capacity, ulong* required);

    // Traversal

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_prim_children(ulong stage, string primPathUtf8, byte* buffer, uint capacity, uint* required, uint* count);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_prim_get_info(ulong stage, string primPathUtf8, double timeCode, Pv3dPrimInfo* outInfo, byte* text, uint capacity, uint* required);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_prim_properties(ulong stage, string primPathUtf8, double timeCode, byte* text, uint capacity, uint* required, uint* flags, uint flagsCapacity, uint* count);

    // Extraction

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_begin(ulong stage, double timeCode, int refineLevel, uint flags, byte* pathFilter, uint pathFilterBytes, uint pathFilterCount, ulong* outExtraction, Pv3dExtractCounts* outCounts);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_end(ulong extraction);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_warnings(ulong extraction, byte* buffer, uint capacity, uint* required, uint* count);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_mesh_info(ulong extraction, uint index, Pv3dMeshInfo* outInfo, byte* text, uint capacity, uint* required);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_mesh_data(ulong extraction, uint index, Pv3dMeshBuffers* buffers);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_material(ulong extraction, uint index, Pv3dMaterial* outMaterial, byte* text, uint capacity, uint* required);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_texture(ulong extraction, uint index, Pv3dTexture* outTexture, byte* text, uint capacity, uint* required);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_camera(ulong extraction, uint index, Pv3dCamera* outCamera, byte* text, uint capacity, uint* required);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_light(ulong extraction, uint index, Pv3dLight* outLight, byte* text, uint capacity, uint* required);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_points_info(ulong extraction, uint index, Pv3dPointsInfo* outInfo, byte* text, uint capacity, uint* required);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_points_data(ulong extraction, uint index, Pv3dPointsBuffers* buffers);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_volume_info(ulong extraction, uint index, ulong maxVoxels, Pv3dVolumeInfo* outInfo, byte* text, uint capacity, uint* required);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_volume_data(ulong extraction, uint index, ulong maxVoxels, float* density, ulong densityCapacity, float* emission, ulong emissionCapacity);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_extract_time_varying(ulong extraction, uint which, byte* buffer, uint capacity, uint* required, uint* count);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_world_transforms(ulong stage, double timeCode, byte* paths, uint pathsBytes, uint pathCount, float* outMatrices, byte* outTimeVarying);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_time_varying(ulong stage, byte* paths, uint pathsBytes, uint pathCount, byte* outTimeVarying);

    // Edits

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_xform_get(ulong stage, string primPathUtf8, double timeCode, Pv3dXform* outValue, uint* outFlags);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_xform_set(ulong stage, string primPathUtf8, double timeCode, Pv3dXform* value, Pv3dXform* outPrevious, ulong* outUndoToken);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_visibility_set(ulong stage, string primPathUtf8, int invisible, int* outPreviousInvisible, ulong* outUndoToken);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_material_get_channel(ulong stage, string materialPathUtf8, uint channel, Pv3dMaterialValue* outValue, byte* text, uint capacity, uint* required);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_material_set_channel(ulong stage, string materialPathUtf8, uint channel, Pv3dMaterialValue* value, Pv3dMaterialValue* outPrevious, byte* text, uint capacity, uint* required, ulong* outUndoToken);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_prim_duplicate(ulong stage, string sourcePathUtf8, string? newPathUtf8, byte* buffer, uint capacity, uint* required, ulong* outUndoToken);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_camera_get(ulong stage, string primPathUtf8, Pv3dCamera* outCamera);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_camera_add(ulong stage, string primPathUtf8, Pv3dCamera* camera, float* cameraToWorld, ulong* outUndoToken);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_camera_set(ulong stage, string primPathUtf8, Pv3dCamera* camera, Pv3dCamera* outPrevious, ulong* outUndoToken);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_camera_remove(ulong stage, string primPathUtf8, ulong* outUndoToken);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_set_up_axis(ulong stage, uint upAxis, uint flags, uint* outPreviousUpAxis, ulong* outUndoToken);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_edit_undo(ulong stage, ulong undoToken);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_edit_release(ulong stage, ulong undoToken);

    // Save and export

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_save(ulong stage);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_source_changed(ulong stage, int* outChanged);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_accept_source(ulong stage);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_stage_export(ulong stage, string pathUtf8, uint format, uint flags);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_usdz_unpack(string usdzPathUtf8, string folderUtf8);

    // Authoring helpers

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_author_mesh(ulong stage, string primPathUtf8, Pv3dAuthorMeshDesc* mesh);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_author_mesh_subsets(ulong stage, string meshPathUtf8, byte* subsetNames, uint subsetNamesBytes, uint subsetCount, uint* faceStarts, uint* faceIndices, uint faceIndexCount);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_author_points_splats(ulong stage, string primPathUtf8, Pv3dAuthorSplatsDesc* splats);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_author_material_pbr(ulong stage, string materialPathUtf8, Pv3dAuthorMaterialDesc* material);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_author_bind_material(ulong stage, string primPathUtf8, string materialPathUtf8);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_author_volume_from_vdb(ulong stage, string primPathUtf8, string vdbPathUtf8);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_author_camera(ulong stage, string primPathUtf8, Pv3dCamera* camera, float* cameraToWorld);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_author_xform(ulong stage, string primPathUtf8, float* localTransform);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_author_stage_metadata(ulong stage, string? defaultPrimUtf8, double startTimeCode, double endTimeCode, double timeCodesPerSecond);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_vdb_write_dense(string vdbPathUtf8, string? gridName, int* dims, float* density, double voxelSize, double* origin);

    // Storm

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_storm_probe(Pv3dStormCaps* outCaps, byte* text, uint capacity, uint* required);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_storm_adapter_luid(uint* outLowPart, int* outHighPart);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_storm_create(ulong stage, ulong* outStorm);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_storm_render(ulong storm, int width, int height, double* view, double* projection, double timeCode, Pv3dStormSettings* settings, ushort* outRgba16f, ulong capacity);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_storm_render_shared(ulong storm, nint sharedTextureNtHandle, ulong textureBytes, nint sharedFenceNtHandle, ulong waitValue, ulong signalValue, int width, int height, double* view, double* projection, double timeCode, Pv3dStormSettings* settings);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_storm_pick(ulong storm, int width, int height, int x, int y, double* view, double* projection, double timeCode, Pv3dPickResult* outResult, byte* text, uint capacity, uint* required);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int pv3d_storm_destroy(ulong storm);
}
