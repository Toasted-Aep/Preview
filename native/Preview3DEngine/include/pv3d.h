/*
 * pv3d.h - the C ABI of Preview3DEngine.dll (Preview Clone, Milestone 4, docs/M4-DESIGN.md section 3).
 *
 * This header is the single source of truth for the native 3D engine contract; docs/ARCHITECTURE.md section 10 mirrors
 * a summary. It wraps OpenUSD 26.11 (composition, UsdGeom/UsdShade/UsdLux/UsdSkel/UsdVol, Storm) and OpenVDB 14.
 *
 * Conventions
 *  - Every function is noexcept: C++ exceptions are caught and reported as a status code. On failure the message is
 *    available through pv3d_last_error_utf8() on the calling thread until the next pv3d call on that thread.
 *  - Strings and paths are UTF-8, NUL-terminated. Paths may use '/' or '\'. USD prim paths are absolute ("/World/Mesh").
 *  - Handles (pv3d_stage, pv3d_extraction, pv3d_storm) are opaque 64-bit values carrying a type tag, a slot and a
 *    generation counter; 0 is never valid. A closed or stale handle returns PV3D_E_INVALID_HANDLE (never a crash).
 *  - Thread affinity: a stage handle (and every extraction or Storm renderer made from it) may only be used from the
 *    thread that opened or created the stage; other threads get PV3D_E_WRONG_THREAD.
 *  - Two-call buffer protocol for caller-allocated outputs: pass buffer = NULL to query the size (*required is set and
 *    PV3D_OK is returned), then call again with a buffer of at least *required elements. A non-NULL buffer that is too
 *    small returns PV3D_E_BUFFER_TOO_SMALL with *required set and nothing written.
 *  - "Packed string lists" are consecutive NUL-terminated UTF-8 strings ("a\0b\0c\0"); the byte count includes every
 *    terminator. Input lists come with their total byte count so they can be bounds-checked.
 *  - Matrices are 16 floats (or doubles), row-major, row-vector convention (p' = p * M, translation in elements 12-14),
 *    which is both the OpenUSD GfMatrix4d and the System.Numerics.Matrix4x4 memory layout.
 *  - Time codes are doubles; NaN means UsdTimeCode::Default().
 *  - Colours are linear Rec.709 floats.
 */
#ifndef PV3D_H
#define PV3D_H

#include <stddef.h>
#include <stdint.h>

#if defined(PV3D_BUILDING_DLL)
#define PV3D_API __declspec(dllexport)
#else
#define PV3D_API __declspec(dllimport)
#endif

#ifdef __cplusplus
#define PV3D_NOEXCEPT noexcept
extern "C" {
#else
#define PV3D_NOEXCEPT
#endif

/** ABI version; bumped on any incompatible change of this header. */
#define PV3D_ABI_VERSION 3u

/* ------------------------------------------------------------------------------------------------------------------ */
/* Status codes                                                                                                         */
/* ------------------------------------------------------------------------------------------------------------------ */

/** Result of every fallible call. */
typedef int32_t pv3d_status;

#define PV3D_OK 0                    /**< Success. */
#define PV3D_E_INVALID_ARGUMENT 1    /**< A pointer, path, enum or size argument is invalid. */
#define PV3D_E_INVALID_HANDLE 2      /**< The handle is 0, closed, stale (generation mismatch) or of another type. */
#define PV3D_E_NOT_INITIALIZED 3     /**< pv3d_init has not succeeded yet. */
#define PV3D_E_NOT_FOUND 4           /**< The file, prim, index or property does not exist. */
#define PV3D_E_IO 5                  /**< Reading or writing a file failed (or the file is not a valid USD/VDB file). */
#define PV3D_E_UNSUPPORTED 6         /**< The operation is not supported for this input. */
#define PV3D_E_BUFFER_TOO_SMALL 7    /**< A caller buffer is too small; *required holds the needed size. */
#define PV3D_E_BUDGET 8              /**< A resource budget (triangles, voxels, bytes, layers) would be exceeded. */
#define PV3D_E_ACCESS_DENIED 9       /**< The asset guard refused a UNC/device/remote/URL path. */
#define PV3D_E_UNAVAILABLE 10        /**< A feature (e.g. Storm, OpenGL interop) is not available on this machine. */
#define PV3D_E_WRONG_THREAD 11       /**< The handle was used from a thread other than its owner. */
#define PV3D_E_INVALID_OPERATION 12  /**< The object is in a state that does not allow the call (e.g. read-only prim). */
#define PV3D_E_INTERNAL 13           /**< An unexpected native error; see pv3d_last_error_utf8(). */
#define PV3D_E_CONFLICT 14           /**< The document's file changed on disk since it was opened or last saved; nothing was written. */
#define PV3D_E_FAULTED 15            /**< A native fault (access violation, stack overflow) was contained. The engine refuses every
                                          further call in this process; restart it. */

/* ------------------------------------------------------------------------------------------------------------------ */
/* Handles and common values                                                                                            */
/* ------------------------------------------------------------------------------------------------------------------ */

typedef uint64_t pv3d_stage;      /**< An open USD stage. */
typedef uint64_t pv3d_extraction; /**< A snapshot of extracted render data at one time code. */
typedef uint64_t pv3d_storm;      /**< A Storm (UsdImagingGLEngine) renderer bound to one stage. */

#define PV3D_NULL_HANDLE 0ull

/* Time codes: pass any NaN for the default time code (UsdTimeCode::Default()). */

#define PV3D_UP_AXIS_Y 0u
#define PV3D_UP_AXIS_Z 1u

/* ------------------------------------------------------------------------------------------------------------------ */
/* Lifecycle, diagnostics and asset policy                                                                              */
/* ------------------------------------------------------------------------------------------------------------------ */

/** Capability bits of pv3d_capabilities. */
#define PV3D_CAP_USD 0x1u            /**< OpenUSD composition, extraction, editing and export. */
#define PV3D_CAP_OPENVDB 0x2u        /**< OpenVDB volumes (.vdb stages, dense sampling, authoring). */
#define PV3D_CAP_STORM_BUILT 0x4u    /**< Storm/HgiGL are compiled in (actual availability: pv3d_storm_probe). */
#define PV3D_CAP_ASSET_GUARD 0x8u    /**< The guard resolver is the active primary ArResolver. */

/** Asset policy flags of pv3d_set_asset_policy. */
#define PV3D_POLICY_DEFAULT 0x0u            /**< Refuse UNC/SMB, device, file:// host, http(s) and other URL assets. */
#define PV3D_POLICY_DISABLE_GUARD 0x1u      /**< Test hook: allow every asset path (never used by the App). */
#define PV3D_POLICY_REFUSE_REMOTE_DRIVES 0x2u /**< Also refuse drive letters that map to network shares. */

/** Returns PV3D_ABI_VERSION of the loaded DLL. Never fails. */
PV3D_API uint32_t pv3d_abi_version(void) PV3D_NOEXCEPT;

/**
 * Writes the version string ("Preview3DEngine 1.0.0 (ABI 1); OpenUSD 0.26.11; OpenVDB 14.0.0") into a caller buffer
 * (two-call protocol, size in bytes including the terminator).
 */
PV3D_API pv3d_status pv3d_version(char* buffer, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/**
 * Initializes the engine once per process (later calls with the same root succeed without work).
 * pluginRootUtf8 is the folder that holds the OpenUSD resource tree "usd/" and the engine plug-in "pv3d/" (normally the
 * folder of Preview3DEngine.dll; NULL uses that folder). Both plugInfo trees are registered explicitly, the guard
 * resolver is selected as the primary ArResolver and OpenVDB is initialized.
 */
PV3D_API pv3d_status pv3d_init(const char* pluginRootUtf8) PV3D_NOEXCEPT;

/** Returns PV3D_CAP_* bits (0 before pv3d_init). */
PV3D_API pv3d_status pv3d_capabilities(uint32_t* flags) PV3D_NOEXCEPT;

/**
 * Returns the last error message of the calling thread (UTF-8, never NULL, "" when none). The pointer stays valid until
 * the next pv3d call on the same thread.
 */
PV3D_API const char* pv3d_last_error_utf8(void) PV3D_NOEXCEPT;

/**
 * Sets the process-wide asset policy (PV3D_POLICY_* flags) and, when documentRootUtf8 is not NULL, adds an allowed root
 * (a folder on a share: assets under it are allowed even though the share is remote). NULL clears the explicit roots.
 * Stages opened from a share automatically allow that share (\\server\share\) while they are open.
 */
PV3D_API pv3d_status pv3d_set_asset_policy(const char* documentRootUtf8, uint32_t flags) PV3D_NOEXCEPT;

/** Evaluates the guard for one asset path: *allowed = 1 when the resolver would accept it. */
PV3D_API pv3d_status pv3d_asset_path_allowed(const char* assetPathUtf8, int32_t* allowed) PV3D_NOEXCEPT;

/* ------------------------------------------------------------------------------------------------------------------ */
/* Stages                                                                                                               */
/* ------------------------------------------------------------------------------------------------------------------ */

#define PV3D_LOAD_ALL 0u   /**< Load every payload. */
#define PV3D_LOAD_NONE 1u  /**< Load no payloads. */

/** pv3d_stage_info.source_format. */
#define PV3D_FORMAT_USDA 0u
#define PV3D_FORMAT_USDC 1u
#define PV3D_FORMAT_USDZ 2u
#define PV3D_FORMAT_VDB 3u
#define PV3D_FORMAT_MEMORY 4u
#define PV3D_FORMAT_USD 5u  /**< Export only: ".usd" (crate unless PV3D_EXPORT_ASCII). */

/** pv3d_stage_info.flags. */
#define PV3D_STAGE_MULTILAYER 0x1u     /**< More than one layer is used (sublayers, references, payloads, clips). */
#define PV3D_STAGE_HAS_ANIMATION 0x2u  /**< endTimeCode > startTimeCode. */
#define PV3D_STAGE_SYNTHETIC 0x4u      /**< Built by the engine (VDB stage or in-memory stage); has no root file. */
#define PV3D_STAGE_DIRTY 0x8u          /**< The root layer has unsaved edits. */
#define PV3D_STAGE_READ_ONLY 0x10u     /**< The root layer cannot be saved in place (package member, synthetic). */

/** Stage metadata (SceneStageInfo). */
typedef struct pv3d_stage_info {
    uint32_t up_axis;              /**< PV3D_UP_AXIS_Y or PV3D_UP_AXIS_Z. */
    uint32_t source_format;        /**< PV3D_FORMAT_*. */
    uint32_t flags;                /**< PV3D_STAGE_*. */
    uint32_t layer_count;          /**< Number of used layers (root + sublayers + referenced/payload layers). */
    uint32_t warning_count;        /**< Number of strings returned by pv3d_stage_warnings. */
    uint32_t root_prim_count;      /**< Number of root prims. */
    double meters_per_unit;        /**< metersPerUnit (0.01 when not authored). */
    double start_time_code;        /**< startTimeCode (0 when not authored). */
    double end_time_code;          /**< endTimeCode (0 when not authored). */
    double time_codes_per_second;  /**< timeCodesPerSecond (24 when not authored). */
    double frames_per_second;      /**< framesPerSecond (24 when not authored). */
} pv3d_stage_info;

/**
 * Opens a .usd/.usda/.usdc/.usdz file, or a .vdb file as a synthetic stage (one UsdVolVolume with one
 * UsdVolOpenVDBAsset field per grid under /Volume, bound to the default volume material /Volume/Looks/VolumeMaterial).
 * The asset guard applies to the root path itself and to every asset composed or read later.
 */
PV3D_API pv3d_status pv3d_stage_open(const char* pathUtf8, uint32_t loadPolicy, pv3d_stage* outStage) PV3D_NOEXCEPT;

/** Creates an empty in-memory stage (anonymous root layer) with the given up axis and metersPerUnit (> 0). */
PV3D_API pv3d_status pv3d_stage_create_in_memory(uint32_t upAxis, double metersPerUnit, pv3d_stage* outStage) PV3D_NOEXCEPT;

/** Closes a stage and releases its extractions, Storm renderers and undo records. Closing 0 is a no-op. */
PV3D_API pv3d_status pv3d_stage_close(pv3d_stage stage) PV3D_NOEXCEPT;

/** Fills the stage metadata. */
PV3D_API pv3d_status pv3d_stage_get_info(pv3d_stage stage, pv3d_stage_info* outInfo) PV3D_NOEXCEPT;

/** Writes the default prim path ("" when none) (two-call protocol, bytes). */
PV3D_API pv3d_status pv3d_stage_default_prim(pv3d_stage stage, char* buffer, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/** Writes the stage warnings (refused assets, composition errors, budgets) as a packed string list. */
PV3D_API pv3d_status pv3d_stage_warnings(pv3d_stage stage, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count) PV3D_NOEXCEPT;

/** Writes the identifiers of the used layers (root first) as a packed string list. */
PV3D_API pv3d_status pv3d_stage_layers(pv3d_stage stage, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count) PV3D_NOEXCEPT;

/** *isMultiLayer = 1 when the stage uses more than one layer. */
PV3D_API pv3d_status pv3d_stage_is_multilayer(pv3d_stage stage, int32_t* isMultiLayer) PV3D_NOEXCEPT;

/**
 * Reads the bytes of an asset through ArAsset (so USDZ members such as "C:/a.usdz[tex/b.png]" work), after the asset
 * guard. resolvedPathUtf8 is a resolved path as returned by the extraction (pv3d_texture text). Two-call protocol.
 */
PV3D_API pv3d_status pv3d_stage_read_asset(pv3d_stage stage, const char* resolvedPathUtf8, uint8_t* buffer, uint64_t capacity, uint64_t* required) PV3D_NOEXCEPT;

/* ------------------------------------------------------------------------------------------------------------------ */
/* Traversal                                                                                                            */
/* ------------------------------------------------------------------------------------------------------------------ */

/** pv3d_prim_info.flags. */
#define PV3D_PRIM_ACTIVE 0x1u
#define PV3D_PRIM_INVISIBLE 0x2u              /**< visibility authored/composed as "invisible" on the prim itself. */
#define PV3D_PRIM_INSTANCE_PROXY 0x4u
#define PV3D_PRIM_FILE_REFERENCE_ROOT 0x8u    /**< Brings in an external file through a reference or payload. */
#define PV3D_PRIM_HAS_LOCAL_BOUNDS 0x10u
#define PV3D_PRIM_INSTANCE 0x20u              /**< An instanceable prim (its children are instance proxies). */
#define PV3D_PRIM_XFORMABLE 0x40u
#define PV3D_PRIM_IMAGEABLE 0x80u
#define PV3D_PRIM_HAS_PAYLOAD 0x100u
#define PV3D_PRIM_LOADED 0x200u
#define PV3D_PRIM_ABSTRACT 0x400u             /**< A class prim. */
#define PV3D_PRIM_EFFECTIVELY_INVISIBLE 0x800u /**< Invisible itself or through an ancestor at the time code. */

/** Prim summary (ScenePrimInfo). */
typedef struct pv3d_prim_info {
    uint32_t child_count;      /**< Children (instance proxies included). */
    uint32_t flags;            /**< PV3D_PRIM_*. */
    double local_bounds_min[3]; /**< Untransformed bounds (UsdGeomBBoxCache, default + render purposes). */
    double local_bounds_max[3];
} pv3d_prim_info;

/** Writes the child prim paths of a prim ("/" for root prims) as a packed string list. */
PV3D_API pv3d_status pv3d_prim_children(pv3d_stage stage, const char* primPathUtf8, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count) PV3D_NOEXCEPT;

/**
 * Fills a prim summary. The text is a packed list of exactly four strings: name, type name, kind, bound material path
 * (empty strings when absent).
 */
PV3D_API pv3d_status pv3d_prim_get_info(pv3d_stage stage, const char* primPathUtf8, double timeCode, pv3d_prim_info* outInfo, char* text, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/** Property flags of pv3d_prim_properties. */
#define PV3D_PROPERTY_TIME_VARYING 0x1u
#define PV3D_PROPERTY_CUSTOM 0x2u
#define PV3D_PROPERTY_RELATIONSHIP 0x4u
#define PV3D_PROPERTY_HAS_CONNECTIONS 0x8u
#define PV3D_PROPERTY_TRUNCATED 0x10u   /**< The value text was shortened (long arrays). */

/**
 * Lists the properties of a prim (Inspector "More"): the text is a packed list of 3 strings per property (name, type
 * name, value text at timeCode); flags[i] holds PV3D_PROPERTY_* for property i (flags may be NULL; otherwise its
 * capacity must be at least *count). Array values are summarised after 16 elements.
 */
PV3D_API pv3d_status pv3d_prim_properties(pv3d_stage stage, const char* primPathUtf8, double timeCode, char* text, uint32_t capacity, uint32_t* required, uint32_t* flags, uint32_t flagsCapacity, uint32_t* count) PV3D_NOEXCEPT;

/* ------------------------------------------------------------------------------------------------------------------ */
/* Extraction                                                                                                           */
/* ------------------------------------------------------------------------------------------------------------------ */

/** pv3d_extract_begin flags. */
#define PV3D_EXTRACT_SKIP_INVISIBLE 0x1u    /**< Skip effectively invisible prims (default: extract, flag them). */
#define PV3D_EXTRACT_NO_SKINNING 0x2u       /**< Do not pose UsdSkel meshes (rest pose). */
#define PV3D_EXTRACT_NO_INSTANCERS 0x4u     /**< Do not expand PointInstancers. */
#define PV3D_EXTRACT_GUIDES 0x8u            /**< Also extract purpose=guide prims (default: default + render purposes). */

/** Default budgets (M4-DESIGN section 0). */
#define PV3D_MAX_TRIANGLES 50000000ull
#define PV3D_MAX_SPLATS 10000000ull
#define PV3D_MAX_VOLUME_EXTENT (1ll << 27) /**< Longest active extent of a grid along one axis (voxels). */
#define PV3D_MAX_VOLUME_VOXELS (512ull * 512ull * 512ull)
#define PV3D_MAX_VOLUME_BYTES (512ull * 1024ull * 1024ull)
#define PV3D_MAX_LAYERS 2000u
#define PV3D_MAX_REFINE_LEVEL 4

/** Counts of an extraction. */
typedef struct pv3d_extract_counts {
    uint32_t mesh_count;
    uint32_t material_count;
    uint32_t texture_count;
    uint32_t camera_count;
    uint32_t light_count;
    uint32_t points_count;       /**< UsdGeomPoints and Gaussian-splat particle fields. */
    uint32_t volume_count;
    uint32_t warning_count;
    uint64_t triangle_count;     /**< Drawn triangles (instances counted). */
    uint64_t point_count;        /**< Total points/splats. */
} pv3d_extract_counts;

/** pv3d_mesh_info.flags. */
#define PV3D_MESH_HAS_NORMALS 0x1u
#define PV3D_MESH_HAS_UV0 0x2u
#define PV3D_MESH_HAS_COLORS 0x4u
#define PV3D_MESH_DOUBLE_SIDED 0x8u
#define PV3D_MESH_NORMALS_COMPUTED 0x10u
#define PV3D_MESH_SUBDIVIDED 0x20u
#define PV3D_MESH_SKINNED 0x40u
#define PV3D_MESH_INSTANCED 0x80u         /**< Expanded PointInstancer prototype: instance_count transforms. */
#define PV3D_MESH_TIME_VARYING 0x100u     /**< Points/skinning vary over time: re-extract on time change. */
#define PV3D_MESH_INVISIBLE 0x200u        /**< Effectively invisible at the time code. */
#define PV3D_MESH_HAS_TANGENTS 0x400u
#define PV3D_MESH_LEFT_HANDED 0x800u      /**< orientation = leftHanded (indices already flipped to CCW-right-handed). */
#define PV3D_MESH_GPRIM_CONVERTED 0x1000u /**< Implicit surface (Cube, Sphere, Cylinder, Cone, Capsule, Plane) tessellated. */

/** Mesh description. Vertex attributes are per output vertex, parallel to positions; indices are triangles (CCW). */
typedef struct pv3d_mesh_info {
    uint32_t vertex_count;
    uint32_t index_count;        /**< Multiple of 3. */
    uint32_t part_count;         /**< At least 1. */
    uint32_t instance_count;     /**< 1 unless PV3D_MESH_INSTANCED. */
    uint32_t flags;              /**< PV3D_MESH_*. */
    uint32_t refine_level;       /**< Applied subdivision level (0 when not subdivided). */
    float bounds_min[3];         /**< Local bounds of positions. */
    float bounds_max[3];
} pv3d_mesh_info;

/** A contiguous triangle range drawn with one material. */
typedef struct pv3d_mesh_part {
    uint32_t start_index;        /**< Multiple of 3. */
    uint32_t index_count;        /**< Multiple of 3. */
    int32_t material_index;      /**< Index into the extraction materials, or -1 for the default material. */
    uint32_t reserved;
} pv3d_mesh_part;

/**
 * Caller buffers for pv3d_extract_mesh_data. Each pointer may be NULL to skip that array; a non-NULL pointer must have
 * room for the count given by pv3d_extract_mesh_info (floats: positions/normals 3 per vertex, uv0 2, tangents 4, colors
 * 4, instance_transforms 16 per instance).
 */
typedef struct pv3d_mesh_buffers {
    float* positions;
    float* normals;
    float* uv0;
    float* tangents;
    float* colors;
    uint32_t* indices;
    pv3d_mesh_part* parts;
    float* instance_transforms;  /**< Per-instance matrices applied before the transform-path world matrix. */
    uint32_t vertex_capacity;
    uint32_t index_capacity;
    uint32_t part_capacity;
    uint32_t instance_capacity;
} pv3d_mesh_buffers;

/**
 * Begins an extraction at a time code. refineLevel (0..PV3D_MAX_REFINE_LEVEL) refines subdivision meshes with
 * OpenSubdiv (uniform). pathFilter (packed list, may be NULL) restricts meshes/points/volumes to prims at or under the
 * given paths (used to re-extract time-varying prims). Budgets (PV3D_MAX_TRIANGLES / PV3D_MAX_SPLATS) are enforced by
 * skipping prims past the budget with a warning.
 */
PV3D_API pv3d_status pv3d_extract_begin(pv3d_stage stage, double timeCode, int32_t refineLevel, uint32_t flags, const char* pathFilter, uint32_t pathFilterBytes, uint32_t pathFilterCount, pv3d_extraction* outExtraction, pv3d_extract_counts* outCounts) PV3D_NOEXCEPT;

/** Releases an extraction. Releasing 0 is a no-op. */
PV3D_API pv3d_status pv3d_extract_end(pv3d_extraction extraction) PV3D_NOEXCEPT;

/** Writes the extraction warnings as a packed string list. */
PV3D_API pv3d_status pv3d_extract_warnings(pv3d_extraction extraction, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count) PV3D_NOEXCEPT;

/**
 * Describes mesh i. The text is a packed list: prim path, transform path (the prim whose world matrix places the
 * mesh: the mesh itself, or the PointInstancer for expanded prototypes), then per part the GeomSubset path ("" for the
 * whole mesh) - part_count strings.
 */
PV3D_API pv3d_status pv3d_extract_mesh_info(pv3d_extraction extraction, uint32_t index, pv3d_mesh_info* outInfo, char* text, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/** Copies the arrays of mesh i into caller buffers (see pv3d_mesh_buffers). */
PV3D_API pv3d_status pv3d_extract_mesh_data(pv3d_extraction extraction, uint32_t index, const pv3d_mesh_buffers* buffers) PV3D_NOEXCEPT;

/** Texture output channel of a material slot (which UsdUVTexture output is connected). */
#define PV3D_CHANNEL_RGB 0u
#define PV3D_CHANNEL_R 1u
#define PV3D_CHANNEL_G 2u
#define PV3D_CHANNEL_B 3u
#define PV3D_CHANNEL_A 4u

/** A texture binding of one material input: an index into the extraction textures or -1. */
typedef struct pv3d_texture_slot {
    int32_t texture_index;
    uint32_t channel;            /**< PV3D_CHANNEL_*. */
} pv3d_texture_slot;

/** pv3d_material.flags. */
#define PV3D_MATERIAL_PREVIEW_SURFACE 0x1u  /**< Resolved from a UsdPreviewSurface network. */
#define PV3D_MATERIAL_SPECULAR_WORKFLOW 0x2u
#define PV3D_MATERIAL_DISPLAY_COLOR 0x4u    /**< Synthesised from displayColor (no bound material). */
#define PV3D_MATERIAL_VOLUME 0x8u           /**< A volume material (density scale, albedo, emission). */

/** A resolved UsdPreviewSurface material (ScenePbrMaterial). */
typedef struct pv3d_material {
    float base_color[3];
    float emissive[3];
    float specular_color[3];
    float metallic;
    float roughness;
    float opacity;
    float opacity_threshold;
    float ior;
    float clearcoat;
    float clearcoat_roughness;
    float displacement;
    float occlusion;
    uint32_t flags;              /**< PV3D_MATERIAL_*. */
    pv3d_texture_slot base_color_texture;
    pv3d_texture_slot emissive_texture;
    pv3d_texture_slot specular_texture;
    pv3d_texture_slot metallic_texture;
    pv3d_texture_slot roughness_texture;
    pv3d_texture_slot opacity_texture;
    pv3d_texture_slot normal_texture;
    pv3d_texture_slot occlusion_texture;
    pv3d_texture_slot clearcoat_texture;
    pv3d_texture_slot clearcoat_roughness_texture;
    float volume_density_scale;  /**< Volume materials only. */
    float volume_albedo[3];
    float volume_emission[3];
} pv3d_material;

/** Writes material i; the text is its path. */
PV3D_API pv3d_status pv3d_extract_material(pv3d_extraction extraction, uint32_t index, pv3d_material* outMaterial, char* text, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/** Texture wrap modes (TextureWrap). */
#define PV3D_WRAP_USE_METADATA 0u
#define PV3D_WRAP_BLACK 1u
#define PV3D_WRAP_CLAMP 2u
#define PV3D_WRAP_REPEAT 3u
#define PV3D_WRAP_MIRROR 4u

/** Source colour spaces (TextureColorSpace). */
#define PV3D_COLOR_SPACE_AUTO 0u
#define PV3D_COLOR_SPACE_SRGB 1u
#define PV3D_COLOR_SPACE_RAW 2u

/** pv3d_texture.flags. */
#define PV3D_TEXTURE_RESOLVED 0x1u   /**< The asset resolved; bytes can be read with pv3d_stage_read_asset. */
#define PV3D_TEXTURE_REFUSED 0x2u    /**< The asset guard refused the path. */
#define PV3D_TEXTURE_UDIM 0x4u       /**< A <UDIM> pattern (not expanded). */

/** A UsdUVTexture (SceneTexture). */
typedef struct pv3d_texture {
    uint32_t wrap_s;             /**< PV3D_WRAP_*. */
    uint32_t wrap_t;
    uint32_t color_space;        /**< PV3D_COLOR_SPACE_*. */
    uint32_t flags;              /**< PV3D_TEXTURE_*. */
    float scale[4];
    float bias[4];
    float fallback[4];
    float uv_translation[2];     /**< UsdTransform2d (identity when absent). */
    float uv_rotation_degrees;
    float uv_scale[2];
    uint64_t byte_size;          /**< Size of the asset in bytes (0 when unresolved). */
} pv3d_texture;

/** Writes texture i. The text is a packed list: key (shader prim path), authored asset path, resolved path, uv set. */
PV3D_API pv3d_status pv3d_extract_texture(pv3d_extraction extraction, uint32_t index, pv3d_texture* outTexture, char* text, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/** Camera projections and kinds. */
#define PV3D_PROJECTION_PERSPECTIVE 0u
#define PV3D_PROJECTION_ORTHOGRAPHIC 1u
#define PV3D_CAMERA_STANDARD 0u
#define PV3D_CAMERA_IMMERSIVE 1u

/**
 * Camera parameters (SceneCamera). Focal length and apertures are millimetres: USD stores them in tenths of a scene
 * unit, converted with mm = value * metersPerUnit * 100. Clipping and focus distances are scene units. The immersive
 * data maps to the custom attributes previewClone:immersive (bool), previewClone:interpupillaryDistance (mm),
 * previewClone:convergenceDistance (scene units), previewClone:resolution (int2) and previewClone:locked (bool).
 */
typedef struct pv3d_camera {
    uint32_t projection;         /**< PV3D_PROJECTION_*. */
    uint32_t kind;               /**< PV3D_CAMERA_*. */
    double focal_length_mm;
    double horizontal_aperture_mm;
    double vertical_aperture_mm;
    double horizontal_aperture_offset_mm;
    double vertical_aperture_offset_mm;
    double clipping_near;
    double clipping_far;
    double focus_distance;
    double f_stop;
    double ipd_mm;
    double convergence_distance;
    int32_t resolution_width;
    int32_t resolution_height;
    int32_t is_locked;
    int32_t reserved;
} pv3d_camera;

/** Writes camera i; the text is its prim path. */
PV3D_API pv3d_status pv3d_extract_camera(pv3d_extraction extraction, uint32_t index, pv3d_camera* outCamera, char* text, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/** Light kinds (SceneLightKind). */
#define PV3D_LIGHT_DISTANT 0u
#define PV3D_LIGHT_SPHERE 1u
#define PV3D_LIGHT_RECT 2u
#define PV3D_LIGHT_DISK 3u
#define PV3D_LIGHT_CYLINDER 4u
#define PV3D_LIGHT_DOME 5u

/** A UsdLux light (SceneLight). */
typedef struct pv3d_light {
    uint32_t kind;               /**< PV3D_LIGHT_*. */
    uint32_t flags;              /**< 1 = color temperature enabled, 2 = normalize, 4 = treat as point, 8 = invisible, 16 = the dome's pole is its local +Z (else +Y). */
    float color[3];
    float intensity;
    float exposure;
    float color_temperature;
    float radius;
    float width;
    float height;
    float length;
    float angle;                 /**< Distant light angular diameter in degrees. */
    int32_t dome_texture_index;  /**< Index into the extraction textures, or -1. */
} pv3d_light;

/** Writes light i; the text is its prim path. */
PV3D_API pv3d_status pv3d_extract_light(pv3d_extraction extraction, uint32_t index, pv3d_light* outLight, char* text, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/** Points kinds. */
#define PV3D_POINTS_PLAIN 0u           /**< UsdGeomPoints without splat data. */
#define PV3D_POINTS_GAUSSIAN_SPLATS 1u /**< UsdVolParticleField3DGaussianSplat or previewClone:splat:* primvars. */

/** pv3d_points_info.flags. */
#define PV3D_POINTS_HAS_WIDTHS 0x1u
#define PV3D_POINTS_HAS_COLORS 0x2u
#define PV3D_POINTS_NATIVE_SCHEMA 0x4u  /**< Read from UsdVolParticleField3DGaussianSplat. */
#define PV3D_POINTS_TIME_VARYING 0x8u
#define PV3D_POINTS_INVISIBLE 0x10u

/** Points / splat cloud description (SceneSplatCloud). */
typedef struct pv3d_points_info {
    uint32_t kind;               /**< PV3D_POINTS_*. */
    uint32_t count;
    uint32_t sh_degree;          /**< 0..3 (splats). */
    uint32_t flags;
    float bounds_min[3];
    float bounds_max[3];
} pv3d_points_info;

/**
 * Caller buffers for pv3d_extract_points_data (NULL skips an array; counts from pv3d_points_info):
 * positions 3*count, widths count, colors 3*count, scales 3*count (linear), rotations 4*count (unit quaternion
 * x,y,z,w), opacities count (0..1), sh count*(degree+1)^2*3 floats laid out [(i*K + k)*3 + c] with k = 0 the DC term.
 */
typedef struct pv3d_points_buffers {
    float* positions;
    float* widths;
    float* colors;
    float* scales;
    float* rotations;
    float* opacities;
    float* sh;
    uint64_t sh_capacity;        /**< Floats available in sh. */
    uint32_t capacity;           /**< Points available in the per-point arrays. */
    uint32_t reserved;
} pv3d_points_buffers;

/** Describes points prim i; the text is its prim path. */
PV3D_API pv3d_status pv3d_extract_points_info(pv3d_extraction extraction, uint32_t index, pv3d_points_info* outInfo, char* text, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/** Copies the arrays of points prim i. */
PV3D_API pv3d_status pv3d_extract_points_data(pv3d_extraction extraction, uint32_t index, const pv3d_points_buffers* buffers) PV3D_NOEXCEPT;

/** Dense volume description for one voxel budget. */
typedef struct pv3d_volume_info {
    int32_t dims[3];             /**< Dense grid size after down-sampling (0 when the volume has no density data). */
    int32_t downsample;          /**< Down-sampling factor applied per axis (1 = full resolution). */
    int32_t source_dims[3];      /**< Active bounding box size of the density grid at full resolution. */
    uint32_t has_emission;
    float local_from_index[16];  /**< Continuous index space (voxel i spans [i, i+1)) to the volume prim's local space. */
    float world_from_index[16];  /**< Same, composed with the prim's world matrix at the extraction time code. */
    int32_t material_index;      /**< Index into the extraction materials (PV3D_MATERIAL_VOLUME) or -1 (defaults). */
    uint32_t reserved;
} pv3d_volume_info;

/**
 * Describes volume i for a voxel budget (0 = PV3D_MAX_VOLUME_VOXELS; also capped at 512 per axis and
 * PV3D_MAX_VOLUME_BYTES for density + emission). The text is a packed list: prim path, density field path, density
 * grid name, emission grid name ("" when none).
 */
PV3D_API pv3d_status pv3d_extract_volume_info(pv3d_extraction extraction, uint32_t index, uint64_t maxVoxels, pv3d_volume_info* outInfo, char* text, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/**
 * Samples volume i densely (box-filtered when down-sampled) into caller arrays of dims[0]*dims[1]*dims[2] floats,
 * x fastest (index = x + X*(y + Y*z)). emission may be NULL. The same maxVoxels as pv3d_extract_volume_info must be used.
 */
PV3D_API pv3d_status pv3d_extract_volume_data(pv3d_extraction extraction, uint32_t index, uint64_t maxVoxels, float* density, uint64_t densityCapacity, float* emission, uint64_t emissionCapacity) PV3D_NOEXCEPT;

#define PV3D_VARYING_TRANSFORMS 0u  /**< Prims whose world transform varies over time. */
#define PV3D_VARYING_GEOMETRY 1u    /**< Meshes/points whose geometry varies (animated points, skinning). */

/** Writes the time-varying prim paths found during the extraction as a packed string list. */
PV3D_API pv3d_status pv3d_extract_time_varying(pv3d_extraction extraction, uint32_t which, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count) PV3D_NOEXCEPT;

/**
 * Computes local-to-world matrices (UsdGeomXformCache) for a packed list of prim paths: outMatrices receives 16 floats
 * per path (identity for unknown paths). outTimeVarying (may be NULL) receives 1 when the prim or an ancestor has a
 * time-varying transform.
 */
PV3D_API pv3d_status pv3d_world_transforms(pv3d_stage stage, double timeCode, const char* paths, uint32_t pathsBytes, uint32_t pathCount, float* outMatrices, uint8_t* outTimeVarying) PV3D_NOEXCEPT;

/** Writes 1 per path when the world transform of the prim (or an ancestor) might vary over time. */
PV3D_API pv3d_status pv3d_time_varying(pv3d_stage stage, const char* paths, uint32_t pathsBytes, uint32_t pathCount, uint8_t* outTimeVarying) PV3D_NOEXCEPT;

/* ------------------------------------------------------------------------------------------------------------------ */
/* Edits (each returns the previous value and an undo token; pv3d_edit_undo restores the exact previous scene         */
/* description, including rewritten xform op stacks)                                                                    */
/* ------------------------------------------------------------------------------------------------------------------ */

/** Common transform (UsdGeomXformCommonAPI: translate, pivot, rotateXYZ, scale, !invert!pivot). */
typedef struct pv3d_xform {
    double translate[3];
    float rotate_xyz_degrees[3];
    float scale[3];
    float pivot[3];
} pv3d_xform;

/** pv3d_xform_get flags. */
#define PV3D_XFORM_COMMON_COMPATIBLE 0x1u  /**< The authored op stack is already the common stack. */
#define PV3D_XFORM_TIME_VARYING 0x2u       /**< The local transform has time samples. */
#define PV3D_XFORM_RESETS_STACK 0x4u       /**< !resetXformStack! is authored. */
#define PV3D_XFORM_HAS_OPS 0x8u            /**< Any xform op is authored. */

/** Reads the local transform as common TRS (decomposed by accumulation when the stack is not common). */
PV3D_API pv3d_status pv3d_xform_get(pv3d_stage stage, const char* primPathUtf8, double timeCode, pv3d_xform* outValue, uint32_t* outFlags) PV3D_NOEXCEPT;

/**
 * Sets the local transform. An incompatible op stack is first recorded (undo) and rewritten to the common stack. When
 * the existing ops have time samples, the value is authored at timeCode (a key), otherwise at the default time.
 */
PV3D_API pv3d_status pv3d_xform_set(pv3d_stage stage, const char* primPathUtf8, double timeCode, const pv3d_xform* value, pv3d_xform* outPrevious, uint64_t* outUndoToken) PV3D_NOEXCEPT;

/** Sets visibility (invisible != 0 -> "invisible", 0 -> "inherited"); *outPreviousInvisible receives the old value. */
PV3D_API pv3d_status pv3d_visibility_set(pv3d_stage stage, const char* primPathUtf8, int32_t invisible, int32_t* outPreviousInvisible, uint64_t* outUndoToken) PV3D_NOEXCEPT;

/** Material channels (MaterialChannel). */
#define PV3D_MATERIAL_CHANNEL_DIFFUSE 0u   /**< diffuseColor */
#define PV3D_MATERIAL_CHANNEL_EMISSIVE 1u  /**< emissiveColor */
#define PV3D_MATERIAL_CHANNEL_SPECULAR 2u  /**< specularColor (specular workflow) or metallic + roughness */
#define PV3D_MATERIAL_CHANNEL_OPACITY 3u   /**< opacity */

/** Material value kinds (MaterialInputValue). */
#define PV3D_MATVALUE_NONE 0u
#define PV3D_MATVALUE_COLOR 1u               /**< value[0..2] linear RGB. */
#define PV3D_MATVALUE_SCALAR 2u              /**< value[0]. */
#define PV3D_MATVALUE_METALLIC_ROUGHNESS 3u  /**< value[0] metallic, value[1] roughness. */
#define PV3D_MATVALUE_TEXTURE 4u             /**< A texture connection (source_path = connected output path). */
#define PV3D_MATVALUE_DETACH 5u              /**< Reset Value: disconnect the texture, keep the constant. */

/** A material channel value. For outputs, source_path is NULL; the texts carry the connection. */
typedef struct pv3d_material_value {
    uint32_t kind;               /**< PV3D_MATVALUE_*. */
    float value[3];
    const char* source_path;     /**< Input only (PV3D_MATVALUE_TEXTURE): "/Mat/Tex.outputs:rgb". */
} pv3d_material_value;

/**
 * Reads a material channel. kind is TEXTURE when the input is connected to a texture (value still holds the constant);
 * the text is a packed list: connected source output path, texture asset path ("" when not connected).
 */
PV3D_API pv3d_status pv3d_material_get_channel(pv3d_stage stage, const char* materialPathUtf8, uint32_t channel, pv3d_material_value* outValue, char* text, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/**
 * Sets a material channel on the material's UsdPreviewSurface (through the material interface input when the shader
 * input is connected to one). DETACH disconnects the texture; TEXTURE reconnects source_path. The previous value is
 * written like pv3d_material_get_channel (text may be NULL when not needed).
 */
PV3D_API pv3d_status pv3d_material_set_channel(pv3d_stage stage, const char* materialPathUtf8, uint32_t channel, const pv3d_material_value* value, pv3d_material_value* outPrevious, char* text, uint32_t capacity, uint32_t* required, uint64_t* outUndoToken) PV3D_NOEXCEPT;

/**
 * Duplicates a prim as a sibling. newPathUtf8 may be NULL: the name becomes <name>_copy, <name>_copy2, ... (unique
 * among siblings). The copy is made with SdfCopySpec when the whole prim is defined in the edit target, otherwise as an
 * internal reference to the source. The new path is written to the buffer (two-call protocol; the duplicate is created
 * only by a call with a large enough buffer).
 */
PV3D_API pv3d_status pv3d_prim_duplicate(pv3d_stage stage, const char* sourcePathUtf8, const char* newPathUtf8, char* buffer, uint32_t capacity, uint32_t* required, uint64_t* outUndoToken) PV3D_NOEXCEPT;

/** Reads a camera prim. */
PV3D_API pv3d_status pv3d_camera_get(pv3d_stage stage, const char* primPathUtf8, pv3d_camera* outCamera) PV3D_NOEXCEPT;

/** Defines a new UsdGeomCamera at primPath (the parent must exist; the path must be free), placed at cameraToWorld. */
PV3D_API pv3d_status pv3d_camera_add(pv3d_stage stage, const char* primPathUtf8, const pv3d_camera* camera, const float cameraToWorld[16], uint64_t* outUndoToken) PV3D_NOEXCEPT;

/** Sets the parameters of an existing camera; *outPrevious (may be NULL) receives the old parameters. */
PV3D_API pv3d_status pv3d_camera_set(pv3d_stage stage, const char* primPathUtf8, const pv3d_camera* camera, pv3d_camera* outPrevious, uint64_t* outUndoToken) PV3D_NOEXCEPT;

/** Removes a camera (removes its spec when defined in the edit target, otherwise deactivates it). */
PV3D_API pv3d_status pv3d_camera_remove(pv3d_stage stage, const char* primPathUtf8, uint64_t* outUndoToken) PV3D_NOEXCEPT;

/** pv3d_stage_set_up_axis flags. */
#define PV3D_REORIENT_METADATA_ONLY 0x1u  /**< Only change upAxis (no compensating rotation). */

/**
 * Sets the stage up axis. Unless PV3D_REORIENT_METADATA_ONLY, the content keeps its world orientation relative to the
 * new up axis: an "xformOp:rotateX:previewCloneUpAxis" op (+90 for Y->Z, -90 for Z->Y) is prepended on the default
 * prim (or every root Xformable), or removed when it is already present with the opposite angle.
 */
PV3D_API pv3d_status pv3d_stage_set_up_axis(pv3d_stage stage, uint32_t upAxis, uint32_t flags, uint32_t* outPreviousUpAxis, uint64_t* outUndoToken) PV3D_NOEXCEPT;

/** Restores the scene description recorded by an undo token (edits must be undone in reverse order). Consumes the token. */
PV3D_API pv3d_status pv3d_edit_undo(pv3d_stage stage, uint64_t undoToken) PV3D_NOEXCEPT;

/** Releases an undo token without undoing (command dropped from the undo stack). 0 is a no-op. */
PV3D_API pv3d_status pv3d_edit_release(pv3d_stage stage, uint64_t undoToken) PV3D_NOEXCEPT;

/* ------------------------------------------------------------------------------------------------------------------ */
/* Save and export                                                                                                      */
/* ------------------------------------------------------------------------------------------------------------------ */

/** pv3d_stage_export flags. */
#define PV3D_EXPORT_FLATTEN 0x1u            /**< Export the flattened composed stage (otherwise the root layer only). */
#define PV3D_EXPORT_COMPRESS_TEXTURES 0x2u  /**< USDZ: re-encode opaque 8-bit textures as JPEG q90, at most 4096 px. */
#define PV3D_EXPORT_COMPRESS_GEOMETRY 0x4u  /**< Flattened crate with inactive prims, unused prototypes and unused primvars stripped. */
#define PV3D_EXPORT_ASCII 0x8u              /**< ".usd" written as text (default: crate). */

/**
 * Saves the root layer. The new content is written to a temporary file first and then replaces the old file atomically (a
 * USDZ root is re-packaged, a crate file is written completely), so a failed or interrupted save leaves the original
 * intact. Returns PV3D_E_CONFLICT, and writes nothing, when another program changed the file since it was opened or last
 * saved. Synthetic and in-memory stages return PV3D_E_INVALID_OPERATION (use pv3d_stage_export).
 */
PV3D_API pv3d_status pv3d_stage_save(pv3d_stage stage) PV3D_NOEXCEPT;
/** Sets *outChanged to 1 when the document's file differs from the one that was opened or last saved. */
PV3D_API pv3d_status pv3d_stage_source_changed(pv3d_stage stage, int32_t* outChanged) PV3D_NOEXCEPT;
/** Accepts the file now on disk as the one to overwrite: the next pv3d_stage_save replaces it ("Overwrite"). */
PV3D_API pv3d_status pv3d_stage_accept_source(pv3d_stage stage) PV3D_NOEXCEPT;

/**
 * Exports to pathUtf8 as format PV3D_FORMAT_USDA/USDC/USDZ/USD (the extension must match the format). The file is
 * written to a temporary name and moved into place. USDZ packages the (flattened, when requested) stage and every
 * dependency (textures, sublayers) with 64-byte alignment via UsdUtilsCreateNewUsdzPackage.
 */
PV3D_API pv3d_status pv3d_stage_export(pv3d_stage stage, const char* pathUtf8, uint32_t format, uint32_t flags) PV3D_NOEXCEPT;

/** Extracts every member of a USDZ package into folderUtf8 (created when missing; member paths are validated). */
PV3D_API pv3d_status pv3d_usdz_unpack(const char* usdzPathUtf8, const char* folderUtf8) PV3D_NOEXCEPT;

/* ------------------------------------------------------------------------------------------------------------------ */
/* Authoring helpers (managed importers build in-memory stages from arrays)                                             */
/* ------------------------------------------------------------------------------------------------------------------ */

/** Mesh authoring input (triangles; optional arrays may be NULL). */
typedef struct pv3d_author_mesh_desc {
    const float* positions;      /**< 3 * vertex_count. */
    const float* normals;        /**< 3 * vertex_count (vertex interpolation) or NULL. */
    const float* uv0;            /**< 2 * vertex_count ("primvars:st", vertex) or NULL. */
    const float* colors;         /**< 4 * vertex_count (displayColor + displayOpacity) or NULL. */
    const uint32_t* indices;     /**< 3 * triangle count. */
    const float* local_transform; /**< 16 floats (matrix op) or NULL. */
    uint32_t vertex_count;
    uint32_t index_count;
    int32_t double_sided;
    uint32_t reserved;
} pv3d_author_mesh_desc;

/** Defines a UsdGeomMesh (ancestors become Xforms when missing). */
PV3D_API pv3d_status pv3d_author_mesh(pv3d_stage stage, const char* primPathUtf8, const pv3d_author_mesh_desc* mesh) PV3D_NOEXCEPT;

/**
 * Defines GeomSubsets (familyName "materialBind", elementType face) on a mesh: subsetNames is a packed list of
 * subsetCount names; faceStarts[subsetCount + 1] are offsets into faceIndices.
 */
PV3D_API pv3d_status pv3d_author_mesh_subsets(pv3d_stage stage, const char* meshPathUtf8, const char* subsetNames, uint32_t subsetNamesBytes, uint32_t subsetCount, const uint32_t* faceStarts, const uint32_t* faceIndices, uint32_t faceIndexCount) PV3D_NOEXCEPT;

/** Splat authoring input (see pv3d_points_buffers for the layouts). */
typedef struct pv3d_author_splats_desc {
    const float* positions;
    const float* scales;
    const float* rotations;      /**< x,y,z,w */
    const float* opacities;
    const float* sh;             /**< count * (degree+1)^2 * 3 floats, or NULL with sh_degree 0 and colors. */
    const float* colors;         /**< 3 * count linear RGB used for the DC term when sh is NULL (may be NULL). */
    uint32_t count;
    uint32_t sh_degree;
} pv3d_author_splats_desc;

/** Defines a UsdVolParticleField3DGaussianSplat prim with the splat data. */
PV3D_API pv3d_status pv3d_author_points_splats(pv3d_stage stage, const char* primPathUtf8, const pv3d_author_splats_desc* splats) PV3D_NOEXCEPT;

/** PBR material authoring input (texture paths may be NULL; they are authored as asset paths relative to nothing). */
typedef struct pv3d_author_material_desc {
    float base_color[3];
    float emissive[3];
    float metallic;
    float roughness;
    float opacity;
    float opacity_threshold;
    float ior;
    float clearcoat;
    float clearcoat_roughness;
    int32_t use_specular_workflow;
    float specular_color[3];
    const char* base_color_texture;   /**< UTF-8 asset paths or NULL. Absolute paths are recommended (in-memory stages
                                           have no folder to anchor relative paths; exports re-anchor them). */
    const char* emissive_texture;
    const char* metallic_roughness_texture; /**< glTF layout: roughness from G, metallic from B. */
    const char* normal_texture;
    const char* occlusion_texture;    /**< R channel. */
    const char* opacity_texture;      /**< A channel of the base colour texture when equal to it. */
    float uv_translation[2];
    float uv_rotation_degrees;
    float uv_scale[2];
    uint32_t wrap_s;                  /**< PV3D_WRAP_* */
    uint32_t wrap_t;
} pv3d_author_material_desc;

/** Defines a UsdShadeMaterial with a UsdPreviewSurface network (UsdUVTexture, UsdTransform2d, UsdPrimvarReader_float2). */
PV3D_API pv3d_status pv3d_author_material_pbr(pv3d_stage stage, const char* materialPathUtf8, const pv3d_author_material_desc* material) PV3D_NOEXCEPT;

/** Binds a material to a prim (UsdShadeMaterialBindingAPI, all purposes). */
PV3D_API pv3d_status pv3d_author_bind_material(pv3d_stage stage, const char* primPathUtf8, const char* materialPathUtf8) PV3D_NOEXCEPT;

/**
 * Defines a UsdVolVolume at primPath with one UsdVolOpenVDBAsset field per grid of the .vdb file (field:<grid name>,
 * filePath authored as given), bound to a default volume material, and sets the extent from the grid bounds.
 */
PV3D_API pv3d_status pv3d_author_volume_from_vdb(pv3d_stage stage, const char* primPathUtf8, const char* vdbPathUtf8) PV3D_NOEXCEPT;

/** Defines a camera (same as pv3d_camera_add without an undo token). */
PV3D_API pv3d_status pv3d_author_camera(pv3d_stage stage, const char* primPathUtf8, const pv3d_camera* camera, const float cameraToWorld[16]) PV3D_NOEXCEPT;

/** Defines an Xform prim with an optional local matrix (16 floats, may be NULL). */
PV3D_API pv3d_status pv3d_author_xform(pv3d_stage stage, const char* primPathUtf8, const float* localTransform) PV3D_NOEXCEPT;

/** Sets stage metadata: default prim (may be NULL to keep), start/end time codes and time codes per second (NaN keeps). */
PV3D_API pv3d_status pv3d_author_stage_metadata(pv3d_stage stage, const char* defaultPrimUtf8, double startTimeCode, double endTimeCode, double timeCodesPerSecond) PV3D_NOEXCEPT;

/**
 * Writes a .vdb file with one dense float grid (test fixtures and importers): density[dims[0]*dims[1]*dims[2]], x
 * fastest, voxel size and origin in world units; values <= 0 stay inactive. gridName defaults to "density".
 */
PV3D_API pv3d_status pv3d_vdb_write_dense(const char* vdbPathUtf8, const char* gridName, const int32_t dims[3], const float* density, double voxelSize, const double origin[3]) PV3D_NOEXCEPT;

/* ------------------------------------------------------------------------------------------------------------------ */
/* Storm (OpenUSD Hydra Storm via HgiGL on a hidden window, dedicated thread)                                           */
/* ------------------------------------------------------------------------------------------------------------------ */

/** Storm availability details. */
typedef struct pv3d_storm_caps {
    int32_t available;           /**< 1 when a GL 4.5 context (compatibility profile preferred) and Storm initialised. */
    int32_t shared_texture;      /**< 1 when GL_EXT_memory_object_win32 + GL_EXT_semaphore_win32 exist. */
    int32_t gl_major;
    int32_t gl_minor;
} pv3d_storm_caps;

/**
 * Probes Storm once per process (creates and destroys a hidden context). The text receives the reason when not
 * available, or the GL renderer string when available.
 */
PV3D_API pv3d_status pv3d_storm_probe(pv3d_storm_caps* outCaps, char* text, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/**
 * The LUID (LowPart, HighPart) of the adapter behind Storm's OpenGL device (GL_DEVICE_LUID_EXT). Shared D3D12 textures and
 * fences import only on the same adapter: create them on a D3D12 device whose adapter LUID matches, otherwise use
 * pv3d_storm_render. PV3D_E_UNAVAILABLE when Storm or the interop extensions are unavailable or the driver hides it.
 */
PV3D_API pv3d_status pv3d_storm_adapter_luid(uint32_t* outLowPart, int32_t* outHighPart) PV3D_NOEXCEPT;

/** Creates a Storm renderer for a stage. Failure returns PV3D_E_UNAVAILABLE with the reason as the last error. */
PV3D_API pv3d_status pv3d_storm_create(pv3d_stage stage, pv3d_storm* outStorm) PV3D_NOEXCEPT;

/** Storm render settings. */
typedef struct pv3d_storm_settings {
    float clear_color[4];        /**< Linear RGBA background. */
    int32_t enable_lighting;     /**< Scene lights, or a head light when there is none. */
    int32_t enable_scene_materials;
    int32_t show_guides;
    int32_t complexity_level;    /**< 0 = low ... 3 = very high (refinement). */
    const char* selection_paths; /**< Packed list of selected prim paths (may be NULL). */
    uint32_t selection_bytes;
    uint32_t selection_count;
    /**
     * UTF-8 path of a latitude-longitude Radiance (.hdr) map that lights the scene as a dome (may be NULL). The map's pole
     * is the stage's up axis and its centre looks along +Z of a Y-up stage. It adds to the stage's lights and replaces the
     * head light; a stage with its own dome light keeps that one, as Storm supports a single dome.
     */
    const char* environment_map;
    float key_light_direction[3];  /**< Towards the environment's key light, in the same space as the map. */
    float key_light_irradiance[3]; /**< Linear RGB irradiance of the key light on a surface facing it (0 = none). */
} pv3d_storm_settings;

/**
 * Renders the stage at timeCode with the given view and projection matrices (16 doubles, row-vector convention,
 * OpenGL clip space) into outRgba16f (width*height*4 half floats, rows top to bottom; capacity in halves).
 */
PV3D_API pv3d_status pv3d_storm_render(pv3d_storm storm, int32_t width, int32_t height, const double view[16], const double projection[16], double timeCode, const pv3d_storm_settings* settings, uint16_t* outRgba16f, uint64_t capacity) PV3D_NOEXCEPT;

/**
 * Fast path: renders into a shared D3D12 texture (R16G16B16A16_FLOAT, NT handle from ID3D12Device::CreateSharedHandle)
 * after waiting on a shared D3D12 fence at waitValue, and signals signalValue when done. Returns PV3D_E_UNAVAILABLE when
 * the GL interop extensions are missing. The texture must live on the adapter reported by pv3d_storm_adapter_luid. The
 * handles are not consumed: the caller keeps ownership and must keep them open while the renderer uses them; imports
 * are cached per (texture handle value, width, height) and per fence handle value, so pass new handles after recreating
 * the texture or fence. GL waits for waitValue before rendering and signals signalValue after the flipped copy.
 */
PV3D_API pv3d_status pv3d_storm_render_shared(pv3d_storm storm, void* sharedTextureNtHandle, uint64_t textureBytes, void* sharedFenceNtHandle, uint64_t waitValue, uint64_t signalValue, int32_t width, int32_t height, const double view[16], const double projection[16], double timeCode, const pv3d_storm_settings* settings) PV3D_NOEXCEPT;

/** Pick result. */
typedef struct pv3d_pick_result {
    int32_t hit;
    int32_t instance_index;
    double world_position[3];
    double world_normal[3];
} pv3d_pick_result;

/**
 * Picks the closest prim under a pixel (x, y from the top-left) of a width x height view. The text is a packed list:
 * hit prim path, instancer path ("" when none).
 */
PV3D_API pv3d_status pv3d_storm_pick(pv3d_storm storm, int32_t width, int32_t height, int32_t x, int32_t y, const double view[16], const double projection[16], double timeCode, pv3d_pick_result* outResult, char* text, uint32_t capacity, uint32_t* required) PV3D_NOEXCEPT;

/** Destroys a Storm renderer (its GL thread and context). 0 is a no-op. */
PV3D_API pv3d_status pv3d_storm_destroy(pv3d_storm storm) PV3D_NOEXCEPT;

#ifdef __cplusplus
} /* extern "C" */
#endif

#endif /* PV3D_H */
