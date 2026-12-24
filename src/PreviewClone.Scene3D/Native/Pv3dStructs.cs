using System.Runtime.InteropServices;

namespace PreviewClone.Scene3D.Native;

// Blittable mirrors of the structs in native/Preview3DEngine/include/pv3d.h (ABI 2). Field order, types and natural
// alignment match the C declarations exactly; LayoutKind.Sequential with default packing reproduces MSVC x64 padding.
#pragma warning disable SA1307, SA1310, CA1051 // field names mirror the C header

/// <summary>Status codes, constants and flags of <c>pv3d.h</c>.</summary>
internal static class Pv3d
{
    public const uint AbiVersion = 3;

    public const int Ok = 0;
    public const int InvalidArgument = 1;
    public const int InvalidHandle = 2;
    public const int NotInitialized = 3;
    public const int NotFound = 4;
    public const int Io = 5;
    public const int Unsupported = 6;
    public const int BufferTooSmall = 7;
    public const int Budget = 8;
    public const int AccessDenied = 9;
    public const int Unavailable = 10;
    public const int WrongThread = 11;
    public const int InvalidOperation = 12;
    public const int Internal = 13;
    public const int Conflict = 14;
    public const int Faulted = 15;

    public const uint UpAxisY = 0;
    public const uint UpAxisZ = 1;

    public const uint CapUsd = 0x1;
    public const uint CapOpenVdb = 0x2;
    public const uint CapStormBuilt = 0x4;
    public const uint CapAssetGuard = 0x8;

    public const uint PolicyDefault = 0x0;
    public const uint PolicyDisableGuard = 0x1;
    public const uint PolicyRefuseRemoteDrives = 0x2;

    public const uint LoadAll = 0;
    public const uint LoadNone = 1;

    public const uint FormatUsda = 0;
    public const uint FormatUsdc = 1;
    public const uint FormatUsdz = 2;
    public const uint FormatVdb = 3;
    public const uint FormatMemory = 4;
    public const uint FormatUsd = 5;

    public const uint StageMultiLayer = 0x1;
    public const uint StageHasAnimation = 0x2;
    public const uint StageSynthetic = 0x4;
    public const uint StageDirty = 0x8;
    public const uint StageReadOnly = 0x10;

    public const uint PrimActive = 0x1;
    public const uint PrimInvisible = 0x2;
    public const uint PrimInstanceProxy = 0x4;
    public const uint PrimFileReferenceRoot = 0x8;
    public const uint PrimHasLocalBounds = 0x10;
    public const uint PrimInstance = 0x20;
    public const uint PrimXformable = 0x40;
    public const uint PrimImageable = 0x80;
    public const uint PrimHasPayload = 0x100;
    public const uint PrimLoaded = 0x200;
    public const uint PrimAbstract = 0x400;
    public const uint PrimEffectivelyInvisible = 0x800;

    public const uint PropertyTimeVarying = 0x1;
    public const uint PropertyCustom = 0x2;
    public const uint PropertyRelationship = 0x4;
    public const uint PropertyHasConnections = 0x8;
    public const uint PropertyTruncated = 0x10;

    public const uint ExtractSkipInvisible = 0x1;
    public const uint ExtractNoSkinning = 0x2;
    public const uint ExtractNoInstancers = 0x4;
    public const uint ExtractGuides = 0x8;

    public const ulong MaxVolumeVoxels = 512ul * 512ul * 512ul;
    public const int MaxRefineLevel = 4;

    public const uint MeshHasNormals = 0x1;
    public const uint MeshHasUv0 = 0x2;
    public const uint MeshHasColors = 0x4;
    public const uint MeshDoubleSided = 0x8;
    public const uint MeshNormalsComputed = 0x10;
    public const uint MeshSubdivided = 0x20;
    public const uint MeshSkinned = 0x40;
    public const uint MeshInstanced = 0x80;
    public const uint MeshTimeVarying = 0x100;
    public const uint MeshInvisible = 0x200;
    public const uint MeshHasTangents = 0x400;

    public const uint ChannelRgb = 0;
    public const uint ChannelR = 1;
    public const uint ChannelG = 2;
    public const uint ChannelB = 3;
    public const uint ChannelA = 4;

    public const uint MaterialPreviewSurface = 0x1;
    public const uint MaterialSpecularWorkflow = 0x2;
    public const uint MaterialDisplayColor = 0x4;
    public const uint MaterialVolume = 0x8;

    public const uint WrapUseMetadata = 0;
    public const uint WrapBlack = 1;
    public const uint WrapClamp = 2;
    public const uint WrapRepeat = 3;
    public const uint WrapMirror = 4;

    public const uint ColorSpaceAuto = 0;
    public const uint ColorSpaceSrgb = 1;
    public const uint ColorSpaceRaw = 2;

    public const uint TextureResolved = 0x1;
    public const uint TextureRefused = 0x2;
    public const uint TextureUdim = 0x4;

    public const uint ProjectionPerspective = 0;
    public const uint ProjectionOrthographic = 1;
    public const uint CameraStandard = 0;
    public const uint CameraImmersive = 1;

    public const uint LightDistant = 0;
    public const uint LightSphere = 1;
    public const uint LightRect = 2;
    public const uint LightDisk = 3;
    public const uint LightCylinder = 4;
    public const uint LightDome = 5;

    public const uint PointsPlain = 0;
    public const uint PointsGaussianSplats = 1;
    public const uint PointsTimeVarying = 0x8;
    public const uint PointsInvisible = 0x10;

    public const uint VaryingTransforms = 0;
    public const uint VaryingGeometry = 1;

    public const uint XformCommonCompatible = 0x1;
    public const uint XformTimeVarying = 0x2;
    public const uint XformResetsStack = 0x4;
    public const uint XformHasOps = 0x8;

    public const uint MaterialChannelDiffuse = 0;
    public const uint MaterialChannelEmissive = 1;
    public const uint MaterialChannelSpecular = 2;
    public const uint MaterialChannelOpacity = 3;

    public const uint MatValueNone = 0;
    public const uint MatValueColor = 1;
    public const uint MatValueScalar = 2;
    public const uint MatValueMetallicRoughness = 3;
    public const uint MatValueTexture = 4;
    public const uint MatValueDetach = 5;

    public const uint ReorientMetadataOnly = 0x1;

    public const uint ExportFlatten = 0x1;
    public const uint ExportCompressTextures = 0x2;
    public const uint ExportCompressGeometry = 0x4;
    public const uint ExportAscii = 0x8;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Pv3dStageInfo
{
    public uint up_axis;
    public uint source_format;
    public uint flags;
    public uint layer_count;
    public uint warning_count;
    public uint root_prim_count;
    public double meters_per_unit;
    public double start_time_code;
    public double end_time_code;
    public double time_codes_per_second;
    public double frames_per_second;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dPrimInfo
{
    public uint child_count;
    public uint flags;
    public fixed double local_bounds_min[3];
    public fixed double local_bounds_max[3];
}

[StructLayout(LayoutKind.Sequential)]
internal struct Pv3dExtractCounts
{
    public uint mesh_count;
    public uint material_count;
    public uint texture_count;
    public uint camera_count;
    public uint light_count;
    public uint points_count;
    public uint volume_count;
    public uint warning_count;
    public ulong triangle_count;
    public ulong point_count;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dMeshInfo
{
    public uint vertex_count;
    public uint index_count;
    public uint part_count;
    public uint instance_count;
    public uint flags;
    public uint refine_level;
    public fixed float bounds_min[3];
    public fixed float bounds_max[3];
}

[StructLayout(LayoutKind.Sequential)]
internal struct Pv3dMeshPart
{
    public uint start_index;
    public uint index_count;
    public int material_index;
    public uint reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dMeshBuffers
{
    public float* positions;
    public float* normals;
    public float* uv0;
    public float* tangents;
    public float* colors;
    public uint* indices;
    public Pv3dMeshPart* parts;
    public float* instance_transforms;
    public uint vertex_capacity;
    public uint index_capacity;
    public uint part_capacity;
    public uint instance_capacity;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Pv3dTextureSlot
{
    public int texture_index;
    public uint channel;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dMaterial
{
    public fixed float base_color[3];
    public fixed float emissive[3];
    public fixed float specular_color[3];
    public float metallic;
    public float roughness;
    public float opacity;
    public float opacity_threshold;
    public float ior;
    public float clearcoat;
    public float clearcoat_roughness;
    public float displacement;
    public float occlusion;
    public uint flags;
    public Pv3dTextureSlot base_color_texture;
    public Pv3dTextureSlot emissive_texture;
    public Pv3dTextureSlot specular_texture;
    public Pv3dTextureSlot metallic_texture;
    public Pv3dTextureSlot roughness_texture;
    public Pv3dTextureSlot opacity_texture;
    public Pv3dTextureSlot normal_texture;
    public Pv3dTextureSlot occlusion_texture;
    public Pv3dTextureSlot clearcoat_texture;
    public Pv3dTextureSlot clearcoat_roughness_texture;
    public float volume_density_scale;
    public fixed float volume_albedo[3];
    public fixed float volume_emission[3];
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dTexture
{
    public uint wrap_s;
    public uint wrap_t;
    public uint color_space;
    public uint flags;
    public fixed float scale[4];
    public fixed float bias[4];
    public fixed float fallback[4];
    public fixed float uv_translation[2];
    public float uv_rotation_degrees;
    public fixed float uv_scale[2];
    public ulong byte_size;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Pv3dCamera
{
    public uint projection;
    public uint kind;
    public double focal_length_mm;
    public double horizontal_aperture_mm;
    public double vertical_aperture_mm;
    public double horizontal_aperture_offset_mm;
    public double vertical_aperture_offset_mm;
    public double clipping_near;
    public double clipping_far;
    public double focus_distance;
    public double f_stop;
    public double ipd_mm;
    public double convergence_distance;
    public int resolution_width;
    public int resolution_height;
    public int is_locked;
    public int reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dLight
{
    public uint kind;
    public uint flags;
    public fixed float color[3];
    public float intensity;
    public float exposure;
    public float color_temperature;
    public float radius;
    public float width;
    public float height;
    public float length;
    public float angle;
    public int dome_texture_index;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dPointsInfo
{
    public uint kind;
    public uint count;
    public uint sh_degree;
    public uint flags;
    public fixed float bounds_min[3];
    public fixed float bounds_max[3];
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dPointsBuffers
{
    public float* positions;
    public float* widths;
    public float* colors;
    public float* scales;
    public float* rotations;
    public float* opacities;
    public float* sh;
    public ulong sh_capacity;
    public uint capacity;
    public uint reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dVolumeInfo
{
    public fixed int dims[3];
    public int downsample;
    public fixed int source_dims[3];
    public uint has_emission;
    public fixed float local_from_index[16];
    public fixed float world_from_index[16];
    public int material_index;
    public uint reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dXform
{
    public fixed double translate[3];
    public fixed float rotate_xyz_degrees[3];
    public fixed float scale[3];
    public fixed float pivot[3];
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dMaterialValue
{
    public uint kind;
    public fixed float value[3];
    public byte* source_path;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dAuthorMeshDesc
{
    public float* positions;
    public float* normals;
    public float* uv0;
    public float* colors;
    public uint* indices;
    public float* local_transform;
    public uint vertex_count;
    public uint index_count;
    public int double_sided;
    public uint reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dAuthorSplatsDesc
{
    public float* positions;
    public float* scales;
    public float* rotations;
    public float* opacities;
    public float* sh;
    public float* colors;
    public uint count;
    public uint sh_degree;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dAuthorMaterialDesc
{
    public fixed float base_color[3];
    public fixed float emissive[3];
    public float metallic;
    public float roughness;
    public float opacity;
    public float opacity_threshold;
    public float ior;
    public float clearcoat;
    public float clearcoat_roughness;
    public int use_specular_workflow;
    public fixed float specular_color[3];
    public byte* base_color_texture;
    public byte* emissive_texture;
    public byte* metallic_roughness_texture;
    public byte* normal_texture;
    public byte* occlusion_texture;
    public byte* opacity_texture;
    public fixed float uv_translation[2];
    public float uv_rotation_degrees;
    public fixed float uv_scale[2];
    public uint wrap_s;
    public uint wrap_t;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Pv3dStormCaps
{
    public int available;
    public int shared_texture;
    public int gl_major;
    public int gl_minor;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dStormSettings
{
    public fixed float clear_color[4];
    public int enable_lighting;
    public int enable_scene_materials;
    public int show_guides;
    public int complexity_level;
    public byte* selection_paths;
    public uint selection_bytes;
    public uint selection_count;
    public byte* environment_map;
    public fixed float key_light_direction[3];
    public fixed float key_light_irradiance[3];
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Pv3dPickResult
{
    public int hit;
    public int instance_index;
    public fixed double world_position[3];
    public fixed double world_normal[3];
}

#pragma warning restore SA1307, SA1310, CA1051
