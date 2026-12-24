# Preview3DEngine

`Preview3DEngine.dll` is the native 3D engine behind the 3D document mode (SPEC §6, docs/M4-DESIGN.md §3). It is a flat
C ABI over OpenUSD 26.11.1 and OpenVDB 14.0.0 (built from source into `native/thirdparty/install`, see
`native/thirdparty/README.md`). The only managed caller is `src/PreviewClone.Scene3D`, which loads the DLL with
`LoadLibraryExW` and `LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32` from the App's `3d/` folder (x64 only).

`Preview3DEngineCheck.exe`, built from `src/check_main.cpp` and installed next to the DLL, opens a document once in a process
of its own before the App does (see "Damaged documents").

`include/pv3d.h` is the single source of truth for the contract; docs/ARCHITECTURE.md §10 mirrors a summary.

## ABI overview

**Conventions**

- The ABI version is 3 (`PV3D_ABI_VERSION`).
- Every entry point is `noexcept` and wraps its body in try/catch. It returns a `pv3d_status` (`PV3D_OK` = 0). On
  failure, `pv3d_last_error_utf8()` holds a message on the calling thread until the next call on that thread.
- Handles (`pv3d_stage`, `pv3d_extraction`, `pv3d_storm`) are 64-bit values made of a type tag, a 24-bit generation and a
  slot. 0 is never valid. A closed, stale or wrong-type handle returns `PV3D_E_INVALID_HANDLE` instead of crashing.
- A stage, and every extraction or Storm renderer made from it, may only be used from the thread that opened the stage.
  Other threads get `PV3D_E_WRONG_THREAD`.
- Caller buffers use a two-call protocol:
  1. Pass `buffer = NULL` to get `*required`.
  2. Call again with a buffer of at least that size.
  A buffer that is too small returns `PV3D_E_BUFFER_TOO_SMALL` and writes nothing.
- Text is UTF-8. String lists are "packed": consecutive NUL-terminated strings.
- Matrices are 16 numbers, row-major, row-vector convention (translation in elements 12–14), the same layout as
  `GfMatrix4d` and `System.Numerics.Matrix4x4`. A NaN time code means `UsdTimeCode::Default()`.

**Function groups** (full list and structs in `pv3d.h`)

| Group | Functions |
|---|---|
| Lifecycle | `pv3d_abi_version`, `pv3d_version`, `pv3d_init`, `pv3d_capabilities`, `pv3d_last_error_utf8` |
| Asset guard | `pv3d_set_asset_policy`, `pv3d_asset_path_allowed` |
| Stages | `pv3d_stage_open`, `pv3d_stage_create_in_memory`, `pv3d_stage_close`, `pv3d_stage_get_info`, `pv3d_stage_default_prim`, `pv3d_stage_warnings`, `pv3d_stage_layers`, `pv3d_stage_is_multilayer`, `pv3d_stage_read_asset` |
| Traversal | `pv3d_prim_children`, `pv3d_prim_get_info`, `pv3d_prim_properties`, `pv3d_world_transforms`, `pv3d_time_varying` |
| Extraction | `pv3d_extract_begin` / `_end` / `_warnings`, `pv3d_extract_mesh_info` / `_mesh_data`, `pv3d_extract_material`, `pv3d_extract_texture`, `pv3d_extract_camera`, `pv3d_extract_light`, `pv3d_extract_points_info` / `_points_data`, `pv3d_extract_volume_info` / `_volume_data`, `pv3d_extract_time_varying` |
| Edits (undo tokens) | `pv3d_xform_get` / `_set`, `pv3d_visibility_set`, `pv3d_material_get_channel` / `_set_channel`, `pv3d_prim_duplicate`, `pv3d_camera_get` / `_add` / `_set` / `_remove`, `pv3d_stage_set_up_axis`, `pv3d_edit_undo`, `pv3d_edit_release` |
| Save / export | `pv3d_stage_save`, `pv3d_stage_source_changed`, `pv3d_stage_accept_source`, `pv3d_stage_export`, `pv3d_usdz_unpack` |
| Authoring (importers) | `pv3d_author_mesh`, `pv3d_author_mesh_subsets`, `pv3d_author_points_splats`, `pv3d_author_material_pbr`, `pv3d_author_bind_material`, `pv3d_author_volume_from_vdb`, `pv3d_author_camera`, `pv3d_author_xform`, `pv3d_author_stage_metadata`, `pv3d_vdb_write_dense` |
| Storm | `pv3d_storm_probe`, `pv3d_storm_adapter_luid`, `pv3d_storm_create`, `pv3d_storm_render`, `pv3d_storm_render_shared`, `pv3d_storm_pick`, `pv3d_storm_destroy` |

**Behaviour notes**

- **Initialization.** `pv3d_init(root)` registers `<root>/usd/` (OpenUSD resources) and `<root>/pv3d/` (the engine
  plug-in) explicitly. It selects the guard resolver and makes every layer "detached": layers are read fully into memory,
  so open documents never lock files. NULL means the DLL's own folder.
- **Asset guard.** `Pv3dGuardResolver` is an `ArDefaultResolver` subclass declared in `pv3d/plugInfo.json`.
  - Every spelling is judged by the full Win32 path it opens (NT and device prefixes, `..` behind a prefix, mixed
    slashes), and symbolic links and junctions are followed before the decision.
  - It refuses UNC/SMB paths, device paths (`\\.\`, and `\\?\` other than local drives), `file://` hosts and URLs.
  - Exception: assets on the share that holds the root layer of the document they belong to, or under a root added with
    `pv3d_set_asset_policy`.
  - Refused references and payloads become the stage warning "Skipped N external references". Refused textures are
    flagged `PV3D_TEXTURE_REFUSED`.
- **Open.** `.usd/.usda/.usdc/.usdz` open through `UsdStage::Open`. A `.vdb` becomes a synthetic stage:
  - `/Volume` is a `UsdVolVolume` with one `UsdVolOpenVDBAsset` field per grid;
  - it is bound to `/Volume/Looks/VolumeMaterial`, which has the material inputs `densityScale`, `albedo` and `emission`;
  - the stage is y-up with `metersPerUnit` = 1.
- **Extraction** traverses with instance proxies, skips proxy-purpose prims, and also skips guides unless asked.
  - Meshes are triangulated, with `materialBind` GeomSubsets as parts. Subdivision surfaces are refined uniformly with
    OpenSubdiv. Normals are computed when none are authored, and tangents are computed when there are UVs.
  - Implicit gprims (Cube, Sphere, Cylinder, Cone, Capsule, Plane) are tessellated.
  - UsdSkel meshes are posed at the time code. PointInstancers become one mesh per prototype mesh, with per-instance
    matrices.
  - Gaussian splats come from the native `UsdVolParticleField3DGaussianSplat` schema (float or half arrays). Splats are
    also read from `UsdGeomPoints` with the primvars `previewClone:splat:scale` (float3[]), `:rotation` (quatf[], or
    float4[] as x,y,z,w), `:opacity` (float[], 0–1) and `:sh` (float3[], (degree+1)² per point, DC first).
  - Volumes are sampled densely from OpenVDB under a voxel budget: at most 512³, 512 per axis and 512 MB. Down-sampling
    uses an integer box filter. The index→world matrix is returned with the data.
- **Edits** record the specs they change in an anonymous layer first. `pv3d_edit_undo` restores them exactly, including
  rewritten op stacks, connections, removed prims and layer metadata.
  - `pv3d_xform_set` uses `UsdGeomXformCommonAPI`. An incompatible op stack is rewritten to the common stack.
    Animated ops get a key at the time code.
  - Material channels map to UsdPreviewSurface inputs, and follow connections to Material interface inputs.
    `PV3D_MATVALUE_DETACH` is "Reset Value" (it disconnects the texture). For Specular in the metallic workflow, a
    texture source is `"metallicSource;roughnessSource"`.
  - `pv3d_prim_duplicate` names copies `<name>_copy`, `<name>_copy2`, …. It uses `SdfCopySpec` when the edit layer owns
    every root-layer-stack opinion of the subtree, and an internal reference otherwise.
  - `pv3d_stage_set_up_axis` prepends or removes `xformOp:rotateX:previewCloneUpAxis` (±90°) on the default prim (or on
    every root Xformable).
- **Save** writes the complete root layer to a temporary file next to the original, which it then replaces atomically
  (`ReplaceFileW` keeps ACLs and named streams). A failure at any point leaves the original as it was. A USDZ is
  re-packaged the same way: the original members plus the new root layer. The layer is reloaded, which clears its dirty
  state.
  - `pv3d_stage_export` to USDZ removes asset paths that lead to no readable file (the OpenUSD packager would refuse the whole
    package) and adds "Export left out N missing files: ..." to the stage warnings. When a referenced layer names the missing
    file, a non-flattened export falls back to a flattened one and says so. Warnings that start with "Export: " are details.
  - A file that another program changed since it was opened or last saved is not overwritten: `PV3D_E_CONFLICT`. Ask the
    user, then call `pv3d_stage_accept_source` and save again.
- **Damaged documents.** OpenUSD's crate reader can fault, loop forever or allocate without limit on a file with one bad
  byte.
  - `Preview3DEngineCheck.exe <document> [<memory limit MB> [<time limit s>]]` opens and extracts the document under its
    own limits. Exit codes: 0 = the document may be opened (or is merely invalid, which the DLL reports as an error),
    2 = usage, 3 = the engine faulted, 4 = out of memory, 5 = out of time. Treat anything but 0 as "do not open".
  - Should a structured exception still reach an entry point, the call returns `PV3D_E_FAULTED`, and so does every later
    call: the state of the native libraries is unknown. The process keeps running.
- **Dome lights** report their lat-long texture. Bit 16 of `pv3d_light.flags` says that the pole is the light's local +Z
  (`DomeLight_1.poleAxis`). Other texture layouts give a warning and no texture.
- **Export** writes into a private folder under `%TEMP%`, then copies next to the target and renames atomically.
  - Non-flattened exports re-anchor relative asset paths so they still resolve from the new folder.
  - USDZ uses `UsdUtilsCreateNewUsdzPackage`: dependencies are collected, and absolute paths are remapped into numbered
    sub-folders.
  - `PV3D_EXPORT_COMPRESS_TEXTURES` re-encodes opaque 8-bit PNG/BMP/TGA textures as JPEG q90, at most 4096 px. It also
    shrinks larger JPEGs. Textures with any non-opaque alpha, 16-bit/HDR textures and refused assets are kept as they
    are. Only asset paths in the exported layer are rewritten, so in a non-flattened export, textures referenced from
    other layers keep their originals.
  - `PV3D_EXPORT_COMPRESS_GEOMETRY` exports a flattened layer with these removed:
    - inactive and class prims;
    - PointInstancer prototypes that no instance uses (protoIndices are remapped);
    - gprim primvars that no shader reads. Kept: `displayColor`, `displayOpacity`, `normals`, `st`, `skel:*`,
      `previewClone:*`, and every primvar name used as a shader input value.

    It is a crate file for `.usdc`, `.usd` and `.usdz`; a `.usda` target stays text.
- **Storm** runs `UsdImagingGLEngine` (HgiGL) on a dedicated thread. That thread owns a hidden window and a WGL OpenGL
  4.5 context and pumps its messages. The compatibility profile is tried first: HgiGL touches compatibility-only state
  and draws nothing in a core context on some drivers. Core is the fallback.
  - Frames render into an RGBA16F framebuffer with color correction off (linear). They are read back top-down. This is
    the guaranteed path.
  - `pv3d_storm_settings.environment_map` is a latitude-longitude Radiance (`.hdr`) file used as a dome light, and
    `key_light_direction` / `key_light_irradiance` add a light at infinity. Both are given for a Y-up stage and turned for a
    Z-up one. They add to the stage's lights and replace the head light; a stage with its own dome light keeps that one.
    The dome never paints the background.
  - `pv3d_storm_render_shared` imports a D3D12 texture and fence by NT handle (`GL_EXT_memory_object_win32` +
    `GL_EXT_semaphore_win32`). It returns `PV3D_E_UNAVAILABLE` when the driver lacks those extensions.
    - The texture and fence must be created on the adapter whose LUID `pv3d_storm_adapter_luid` reports.
    - GL waits for `waitValue`, renders, copies the frame flipped into the texture, then signals `signalValue`.
    - Imports are cached per handle value and size.
  - Any failure (no OpenGL 4.5, no Storm plug-in, driver errors) is reported as `PV3D_E_UNAVAILABLE` with a reason.
    `pv3d_storm_probe` runs once per process.

## Build

Requirements: the native stack in `native/thirdparty/install` (`scripts/Build-3DDeps.ps1`), MSVC 14.44 x64, CMake ≥ 3.26,
Windows SDK 10.0.26100. From a `vcvarsall.bat x64` prompt at the repository root:

```bat
cmake -S native/Preview3DEngine -B native/Preview3DEngine/build -G "Visual Studio 17 2022" -A x64
cmake --build native/Preview3DEngine/build --config Release
ctest --test-dir native/Preview3DEngine/build -C Release --output-on-failure
cmake --install native/Preview3DEngine/build --config Release
```

The App and the managed tests load the engine from `bin/win-x64`, so run the install step after every build. A DLL of another
ABI version is refused with the reason.

- The build is Release x64 with `/W4 /permissive- /EHsc /guard:cf`, C++20, `/Zi`, and linker `/DEBUG:FULL` (a PDB is
  produced).
- The post-build step stages the runtime next to the DLL in `build/Release`, so `pv3d_tests` runs there with only System32
  on PATH.
- `artifacts/m4/native-engine/build.cmd <target>` wraps vcvarsall, configure and build (log: `build.log`). Builds take
  several minutes, so run them detached.

**Tests.** CTest runs `pv3d_tests --group <name>` once per group:

`abi open compose traverse extract materials skel instancer points edit undo save export usdz vdb guard author storm fuzz`

- Every fixture is generated by the tests: hand-written USDA, PNGs written with stb, VDB grids written through the ABI, and
  hostile zip archives.
- Exit code 77 means skipped. The Storm render tests skip with the probe's reason when Storm is unavailable.
- `storm.shared_d3d12_texture` uses a real D3D12 device on the GL adapter; WARP cannot share memory with an OpenGL
  driver. It skips when the interop extensions are missing, after checking that `PV3D_E_UNAVAILABLE` is reported.
- `PV3D_DIAGNOSTICS_TO_STDERR=1` echoes every OpenUSD diagnostic to stderr, which helps troubleshoot drivers.

## Output layout (`cmake --install`)

```
native/Preview3DEngine/bin/win-x64/
  Preview3DEngine.dll, Preview3DEngine.pdb
  Preview3DEngineCheck.exe                                     the document check
  usd_ms.dll  openvdb.dll  tbb12.dll  tbbmalloc.dll           third-party runtime (blosc/zlib/OpenSubdiv are not needed)
  msvcp140.dll  vcruntime140.dll  vcruntime140_1.dll           app-local MSVC 14.44 runtime imported by the above
  usd/                                                         OpenUSD resource tree (lib/usd + plugin/usd merged)
  pv3d/plugInfo.json                                           engine plug-in (guard resolver type)
  include/pv3d.h                                               the ABI header
  THIRD-PARTY-NOTICES.txt                                      stack licences + stb_image_write notice
```

The App copies this folder (x64 only) as Content under `3d/`. Vendored code: `src/thirdparty/stb_image_write.h`, copied
unmodified from the OpenUSD source tree (public domain / MIT), is used for JPEG texture compression.
