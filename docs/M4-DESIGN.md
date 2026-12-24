# Milestone 4 — 3D OpenUSD Engine, Gaussian Splats & Spatial Export

Approved by the owner on 2026-12-14 ("Start Milestone 4"), with these decisions:
- **Native OpenUSD**: download and build it from source.
- **No Embree**: DirectX Raytracing (DXR), plus a managed CPU fallback for exports.

This document is **binding** for Milestone 4 work. It extends:
- SPEC §3 (Object Hierarchy and Cameras sidebar, 3D Inspector tabs) and §6 (3D domain);
- SPEC §8 (export) and Appendix B (3D DLL).

Milestones 1–3 are complete and verified.

## Scope

| Key | Feature | Section |
|---|---|---|
| N | Third-party native stack: OpenUSD, OpenSubdiv, oneTBB, OpenVDB, zlib, c-blosc, fetched and built reproducibly | §2 |
| E | `Preview3DEngine.dll`: a C ABI over OpenUSD and OpenVDB (open, compose, extract, edit, save, export, import helpers, Storm) | §3 |
| M | Managed scene layer: engine, worker thread, scene model, importers (PLY mesh/splat, STL, glTF), commands, auto-fork | §4 |
| R | Renderers: D3D12 PBR (default), Gaussian-splat compute rasteriser, volume ray-march, OpenUSD Storm (native), DXR path tracer + CPU fallback | §5 |
| V | Viewport: orbit/pan/zoom, Zoom to Selection, animation scrubber, Appearance popover, renderer/environment pickers | §6 |
| G | Selection & gizmos: click/Alt/Alt+Shift selection, RGB + Gray Move/Rotate/Scale, pivot, Alt+Drag duplicate, Shift+Drag surface snap | §7 |
| I | Sidebar Object Hierarchy + Cameras; Inspector Object / Material / Camera tabs; stage reorientation | §8 |
| X | Export: USD/USDA/USDC/USDZ, still image and frame sequence, MP4/MOV movie, PDF, Spatial/Immersive HEIC | §9 |

## 0. Ground rules

### Downloads
Only the **deps** engineer may download, and only these six source archives, over HTTPS from github.com:

| Archive | Version | Licence |
|---|---|---|
| OpenUSD | v26.11.1 | TOST-1.0 / modified Apache-2.0 |
| OpenSubdiv | v3_8_0 | TOST-1.0 / modified Apache-2.0 |
| oneTBB | v2023.2.0 | Apache-2.0 |
| OpenVDB | v14.0.0 | Apache-2.0 |
| zlib | 1.3.x, the latest 1.3 release | zlib |
| c-blosc | 1.21.x, the latest 1.x release | BSD-3 |

Rules for the fetch:
- The SHA-256 of every archive is recorded on first fetch in `native/thirdparty/deps.lock.json`. The fetch script refuses a hash mismatch later.
- Nothing else may be downloaded: no MaterialX, Boost, OpenEXR/Imath, OpenImageIO, Embree, Draco, Python packages, models or binaries.
- `build_usd.py` must run with `--no-materialx` and only flags that need nothing outside the list. If a build *genuinely* needs something else, stop and report it; do not substitute.
- NuGet restore stays allowed, e.g. for a new pin such as `Vortice.MediaFoundation`.
- Every other engineer: **no downloads at all**.

### Toolchain
- MSVC 14.44, x64 host and x64 target only, from `C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools`. Use `vcvarsall.bat x64`.
- CMake 4.3.1, Python 3.10, Windows SDK 10.0.26100.
- There is **no ARM64 C++ toolset**. Never install Visual Studio components or Windows features.
- With CMake 4, old dependencies may need `-DCMAKE_POLICY_VERSION_MINIMUM=3.5`.

### Disk
- C: has about 19 GB free. Build trees live under `native/thirdparty/build/`; only `install/` is kept.
- Delete build trees after a successful install. Never let free space drop below 4 GB: stop and report instead.
- `native/thirdparty/{src,build,install}` and `native/Preview3DEngine/build` are ignored by `.gitignore`.

### Platforms
- **x64** ships the native engine. All USD, VDB and Storm features are available there.
- **ARM64** ships no native engine. The managed importers (PLY, STL, glTF) and the managed renderers still work there, **view-only**.
  - USD/USDZ/VDB documents report "3D scenes need the x64 build of the 3D engine (ARM64 C++ tools not installed)".
  - The ARM64 App build must still succeed.

### Security
- **Asset resolution never leaves the document.**
  - The native engine installs a resolver policy that refuses UNC/SMB paths (`\\server\…`, `//server/…`), device paths (`\\.\`, `\\?\` other than local drive paths), `file://` hosts and `http(s)://` URLs. This stops credential leaks via SMB authentication and remote fetches.
  - Exception: when the root layer itself lives on that share, assets on the same share are allowed.
  - Refused assets surface as warnings ("Skipped 2 external references").
  - glTF external URIs are relative-only; data URIs are allowed.
- **Budgets with warnings, no crashes.**
  - Triangles: 50 M. Splats: 10 M.
  - Dense volume extraction: ≤ 512 MB, ≤ 512³ voxels after down-sampling.
  - Texture: ≤ 16384², decoded ≤ 1 GB in total.
  - Layer count: ≤ 2000.
  - Parsers are bounds-checked and fuzz-tested with truncated and garbled inputs.
- **Native calls run on one worker thread per engine instance.** They never run on the UI thread.
  - Every native entry point catches C++ exceptions and returns a status code plus a thread-local message.
  - Opaque handles are validated (generation counters), so a stale handle returns an error rather than crashing.

### Testing
- GPU tests use forced WARP. DXR tests skip with a reason when WARP or the adapter lacks raytracing tier 1.1.
- Real-hardware checks use the Intel Arc 140T: DXR 1.1, hardware HEVC/H.264 encode via Media Foundation.
- Fixtures are generated by the tests or hand-written USDA. OpenUSD's own source tree (`pxr/**/testenv`, `extras/usd/**`) may be used read-only as real-world fixtures; record the paths used.
- No camera, microphone or real personal data. No real mouse, pen or keyboard input: drive with UI Automation and test switches.

### Machine
- The PC can throttle heavily on battery (about 21% CPU speed was observed). Time budgets in tests are generous, and builds run detached with log files.

## 1. Core contracts (`PreviewClone.Core`, additive)

Namespace `PreviewClone.Core.Scene3D` unless noted. Additive only: M1–M3 members are never renamed or removed. The DTOs are immutable records or classes with validation.

### Scene model
This is the render-agnostic snapshot that every renderer consumes. The native engine and the managed importers both produce it.

**Stage and prim records**
- `SceneStageInfo(UpAxis, MetersPerUnit, StartTimeCode, EndTimeCode, TimeCodesPerSecond, DefaultPrimPath, IsMultiLayer, LayerCount, SourceFormat, Warnings)`.
- `ScenePrimInfo(Path, Name, TypeName, Kind, ParentPath, ChildCount, Visibility {Inherited, Invisible}, IsActive, IsInstanceProxy, IsFileReferenceRoot, MaterialBindingPath?, LocalBounds?)`.
  - `IsFileReferenceRoot` drives the star in the Object Hierarchy. It marks the prim that brings in an external file through a reference or payload.

**Geometry**
- `SceneMesh(PrimPath, Positions float3[], Normals float3[]?, Uv0 float2[]?, Tangents float4[]?, Colors float4[]?, Indices uint[], Parts: MeshPart(StartIndex, IndexCount, MaterialPath?, SubsetPath?), DoubleSided, Bounds)`.
  - Triangulated, with subdivision refined natively through OpenSubdiv at a level the viewer picks.
- `ScenePbrMaterial(Path, BaseColor, BaseColorTexture?, Emissive, EmissiveTexture?, Metallic, Roughness, MetallicRoughnessTexture?, UseSpecularWorkflow, SpecularColor, SpecularTexture?, Opacity, OpacityTexture?, OpacityThreshold, Ior, NormalTexture?, OcclusionTexture?, Clearcoat, ClearcoatRoughness, BoundChannels)`.
  - `BoundChannels` is a flags set: which of Diffuse / Emissive / Specular / Opacity are texture-bound.
- `SceneTexture(Key, AssetPath, Func<ReadOnlyMemory<byte>> or a lazy byte provider, WrapS, WrapT, Scale, Bias, UvSet, SourceColorSpace)`.

**Cameras and lights**
- `SceneCamera(Path, Projection, FocalLengthMm, HorizontalApertureMm, VerticalApertureMm, ClippingNear, ClippingFar, FocusDistance, FStop, Kind {Standard, Immersive}, IpdMm, ConvergenceDistance, ResolutionWidth, ResolutionHeight, IsLocked)`.
  - It maps to and from the existing `CameraPrimSpec`.
  - Immersive data is stored as the custom USD attributes `previewClone:immersive`, `previewClone:interpupillaryDistance` and `previewClone:convergenceDistance`, plus `previewClone:resolution`.
- `SceneLight(Path, Kind {Distant, Sphere, Rect, Disk, Cylinder, Dome}, Color, Intensity, Exposure, ColorTemperature?, Radius/Width/Height/Angle, DomeTexture?, Normalize)`. `Normalize` is UsdLux `inputs:normalize`; renderers use `DistantIrradiance` / `AreaRadiance(area)` so an un-normalized DistantLight is radiance over its `angle` disc, as in Storm (integration note, ARCHITECTURE §10).

**Splats and volumes**
- `SceneSplatCloud(PrimPath, Count, Positions, Scales (linear), Rotations (unit quaternion xyzw), Opacities (0..1), ShDegree 0..3, ShCoefficients float[], Bounds)`.
- `SceneVolume(PrimPath, Dimensions int3, Density float[] (or a lazy provider), WorldFromIndex Matrix4x4, VoxelSizeWorld, EmissionGrid?, DefaultMaterial: Density scale, Albedo, Emission)`.

**Snapshot and changes**
- `SceneSnapshot(StageInfo, Prims, Meshes, Materials, Cameras, Lights, SplatClouds, Volumes, Revision)` + `ISceneTransforms`.
  - `ISceneTransforms` gives the world matrix per prim path at a time code, plus a dirty-set API for animation: `GetWorld(path, time)`, `IsTimeVarying(path)`.
- `SceneChange(Revision, ChangedPrims, Kind {Transform, Visibility, Material, Topology, Cameras, Stage})`. It lets renderers update incrementally.

### Engine ports (`PreviewClone.Core.Abstractions.Scene3D`)

**Engine and session**
- `IScene3DEngine : IDocumentEngine` gains:
  - `Scene3DEngineCapabilities Capabilities` (NativeUsdAvailable, VolumesAvailable, StormAvailable, Reason);
  - `IScene3DSession GetSession(PreviewDocument)`.
  - `NullScene3DEngine` keeps compiling.
- `IScene3DSession` (one per open 3D document, disposable).
  - Read: `Snapshot`, `Changed` event, `GetPrimChildren(path)`, `GetPrimProperties(path)`.
  - Time: `SetTimeAsync(timeCode)`.
  - Edit: `ApplyAsync(Scene3DEdit)` and `RevertAsync(Scene3DEdit)`.
  - Fork state: `EditPolicy`, `IsForked`.
  - Persistence: `SaveAsync`, `SaveAsAsync(path, UsdSaveOptions)`, `ExportUsdAsync(path, UsdExportOptions)`.
  - `Warnings`.

**Edits**
- `abstract record Scene3DEdit` with these cases:
  - `SetTransformEdit(Path, Before TRS, After TRS)` (TRS = translate, rotateXYZ degrees, scale, pivot);
  - `SetVisibilityEdit`;
  - `SetMaterialInputEdit(MaterialPath, Channel {Diffuse, Emissive, Specular, Opacity}, Before, After)`. A value of `DetachTexture` is Reset Value: it disconnects the texture and keeps its previous value for undo.
  - `DuplicatePrimEdit(Source, NewPath)`;
  - `AddCameraEdit(SceneCamera)` / `RemoveCameraEdit`;
  - `SetCameraEdit(Before, After)`;
  - `SetPivotEdit` / `ResetPivotEdit`;
  - `ReorientStageEdit(BeforeUpAxis, AfterUpAxis)`.
- `Scene3DCommand : IDocumentCommand` (`CommandCategory.Scene3D`) wraps one edit, or a list for a single undo step, on the document's `UnifiedCommandStack`.

**Edit policy**
- `Scene3DEditPolicy` is pure: `Decide(SourceFormat, IsMultiLayer, NativeAvailable)` → `{EditInPlace, ForkOnFirstEdit, ViewOnly}`.
  - Single-layer usd/usda/usdc/usdz: edit in place. A USDZ is saved by re-packaging.
  - Multi-layer stages and PLY/STL/VDB/glTF imports: fork on the first edit.
  - No native engine: view-only.
- A forked document gets `PersistenceMode.CopyOnEditForked` and the subtitle "Edited copy". Save becomes Save As (default `.usdz` for imports, the original extension for multi-layer).
- A non-standard conversion (PLY splats → USD) warns on export, as the spec requires.

**Renderer**
- `IScene3DRenderer` (per viewport, disposable):
  - `Backend`, `IsAvailable(backend, out reason)`;
  - `SetScene(SceneSnapshot)`, `ApplyChange(SceneChange)`;
  - `Render(Scene3DFrameRequest)` into the shared FP16 canvas texture;
  - `Pick(PointD px, PickMode {Group, SubMesh, Material})` → `ScenePickResult(PrimPath, SubsetPath?, MaterialPath?, WorldPosition, WorldNormal)`;
  - `RenderToImageAsync(Scene3DOfflineRequest)` → an `ImageFrameBuffer` (RGBA16F or BGRA8).
- `Scene3DFrameRequest(CameraState, ViewportPixels, TimeCode, Viewport3DSettings, EnvironmentPreset, RendererBackend3D, SelectionPaths, GizmoOverlay?, Progressive)`.
- `EnvironmentPreset {Studio, Neutral, Outdoor, StageLights}`. All presets are procedurally generated HDR environments; no downloads.
- `RaytraceQuality {Draft, Good, Best}` (samples per pixel and bounce presets).
- `IScene3DRendererFactory`: creates a renderer on the app's `IGpuDeviceProvider` device.

### Pure logic (fully implemented and tested in Core)
- `OrbitCameraController`:
  - turntable orbit around a target, aware of the up axis, with pitch clamped;
  - pan in screen plane; zoom (dolly) toward the cursor;
  - `FrameBounds` (Zoom to Fit / Zoom to Selection) using the vertical FOV;
  - inertia-free and deterministic;
  - `CameraState(Position, Target, Up, VerticalFovRadians, Near, Far)` ↔ view/projection matrices (reverse-Z);
  - conversion from a `SceneCamera` (film-back based FOV).
- `GizmoMath`:
  - axis drag: the closest point between the mouse ray and the axis line, which is robust when the axis faces the view;
  - screen-plane (gray) drag; rotation ring angle (signed, with wraparound);
  - per-axis and uniform scale ("Constrain Proportions");
  - constant screen-size handle scale; hit-testing of handles (axis capsules, rings, gray square, centre);
  - a snapping increment with Ctrl.
- `TransformTrs`: decompose ⇄ compose with the USD `xformOp:rotateXYZ` convention, pivot via `xformOp:translate:pivot` and its inverse, and the delta for a world-space drag under a parent transform.
- `AnimationClock`:
  - play/pause (Space), looping by default, and `PlayOnce` (Alt-click Play);
  - stepping by time code, seconds ⇄ time codes, and scrubbing.
- `StereoCameraRig`: from an Immersive camera, IPD and convergence distance, compute left and right eye views with off-axis (asymmetric) frusta that converge at the convergence plane.
- `Scene3DEditPolicy` (above), `Viewport3DSettings` rules (exist), `SceneBudget` checks.
- Splat maths helpers used by both renderers and tests:
  - covariance from scale and rotation;
  - 2D projection (Jacobian of the projection);
  - SH evaluation up to degree 3, using the standard 3DGS constants.

### Preferences
- `Default3DRenderer` exists; enable it.
- Add `Default3DEnvironment` (EnvironmentPreset, default Studio) and `Scene3DShowGrid` (bool, default true).

### Versioning
`AutoSaveEligibility` allows single-file USD documents (usd/usda/usdc/usdz) that are edited in place. Forked and view-only 3D documents stay blocked. Version snapshots work for those single files.

## 2. Third-party native stack (key: deps)

**Scripts**
- `scripts/Fetch-3DDeps.ps1` downloads the six archives above into `native/thirdparty/src/<name>-<version>/`.
  - Pinned URLs; each archive goes into its own new, empty folder.
  - Records or verifies SHA-256 in `native/thirdparty/deps.lock.json`.
  - Refuses anything else.
- `scripts/Build-3DDeps.ps1` builds Release x64 with MSVC (vcvarsall x64), detached with logs in `native/thirdparty/logs/`.

**Build order and options**
1. zlib.
2. c-blosc (with zlib).
3. oneTBB: tests off.
4. OpenSubdiv: no GLFW, no examples or tutorials, no CUDA/OpenCL/PTex/OpenMP, with GLSL/HLSL off where possible. Only `osdCPU` is needed.
5. OpenVDB: core library only.
   - `OPENVDB_BUILD_BINARIES=OFF`, `OPENVDB_BUILD_PYTHON_MODULE=OFF`, `USE_BLOSC=ON`, `USE_ZLIB=ON`, `USE_EXR=OFF`, `USE_IMATH_HALF=OFF`, `OPENVDB_USE_DELAYED_LOADING=OFF`, no AX, no NanoVDB tools.
   - If v14 still hard-requires Boost or Imath, stop and report.
6. OpenUSD, either through `build_usd.py` with a pre-populated source folder (`--src`/`--inst` pointed at our folders, so it never downloads) or plain CMake. Options:
   - monolithic shared (`PXR_BUILD_MONOLITHIC=ON`);
   - `PXR_ENABLE_PYTHON_SUPPORT=OFF`;
   - `PXR_BUILD_IMAGING=ON`, `PXR_BUILD_USD_IMAGING=ON`, `PXR_ENABLE_GL_SUPPORT=ON` (Storm via HgiGL);
   - `PXR_BUILD_USDVIEW=OFF`;
   - `PXR_ENABLE_OPENVDB_SUPPORT=ON`, `PXR_ENABLE_MATERIALX_SUPPORT=OFF`, `PXR_ENABLE_PTEX_SUPPORT=OFF`, `PXR_BUILD_EMBREE_PLUGIN=OFF`;
   - `PXR_BUILD_TESTS=OFF`, `PXR_BUILD_EXAMPLES=OFF`, `PXR_BUILD_TUTORIALS=OFF`, `PXR_BUILD_DOCUMENTATION=OFF`, `PXR_BUILD_HTML_DOCUMENTATION=OFF`.

**Output**
- `native/thirdparty/install/` (include, lib, bin, `lib/usd` plugin resources).
- `native/thirdparty/THIRD-PARTY-NOTICES.txt`, with every licence text copied from the sources.

**Acceptance**
- A tiny CMake smoke program links `usd_ms` and does the following:
  1. opens a generated USDA;
  2. composes a reference and a variant;
  3. writes USDC and USDZ;
  4. reads an OpenVDB grid it wrote itself;
  5. prints OK.
- Report the build time and the disk used. Delete the build trees.

## 3. `Preview3DEngine.dll` (key: native-engine)

A CMake project in `native/Preview3DEngine/`: C++20, MSVC x64, `/W4 /permissive- /EHsc /guard:cf`, Release with PDB. It links the install above.

**Output**: `native/Preview3DEngine/bin/win-x64/`, containing:
- `Preview3DEngine.dll`;
- the runtime DLLs it needs: `usd_ms.dll`, `tbb12.dll`, `tbbmalloc.dll`, `openvdb.dll` and the app-local MSVC runtime (zlib, c-blosc and OpenSubdiv `osdCPU` are linked statically, so there is no `blosc.dll`, `zlib1.dll` or `osdCPU.dll`);
- the `usd/` plugin resource tree;
- the notices.

The App copies this folder for x64 only (Content items under a `3d/` subfolder). The DLL is loaded with `NativeLibrary` and `LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR`. The plugin path is set explicitly at `pv3d_init`.

**C ABI conventions** (`include/pv3d.h`, the single source of truth; mirror it in ARCHITECTURE §10)
- Opaque handles carry generation counters.
- `pv3d_status` codes plus `pv3d_last_error_utf8()`. Strings and paths are UTF-8.
- Caller-allocated buffers use a two-call size protocol.
- No C++ types cross the boundary. Every function is `noexcept`, with a try/catch to a status.
- Thread affinity: one stage handle is only used from the managed worker thread that opened it.

**Functions (minimum)**

*Lifecycle and policy*
- `pv3d_init(pluginRootUtf8)`, `pv3d_version`.
- `pv3d_set_asset_policy(rootDirUtf8, flags)`: the resolver guard from §0.

*Stages*
- `pv3d_stage_open(pathUtf8, loadPolicy, out stage)`, for usd/usda/usdc/usdz. VDB opens through a synthetic stage holding `UsdVolVolume` + `UsdVolOpenVDBAsset` per grid, with the default volume material.
- `pv3d_stage_create_in_memory(upAxis, metersPerUnit, out stage)`, used by managed importers to build a stage for forking or export.
- `pv3d_stage_close`; `pv3d_stage_info` (fills `SceneStageInfo` fields, warnings); `pv3d_stage_is_multilayer`; layer list.

*Traversal*
- `pv3d_prim_children(stage, pathUtf8, …)` and `pv3d_prim_info`.
- `pv3d_prim_properties(stage, path, …)`: attribute names, types and value strings, for the Inspector "More" view.

*Extraction* (at a time code)
- `pv3d_extract_begin(stage, timeCode, refineLevel, out extraction)` → counts.
  - Then per mesh: `pv3d_extract_mesh(i, buffers…)`, producing triangulated positions, normals, uv0, colours, indices and parts with material paths.
  - UsdGeomSubsets become parts. Subdivision meshes are refined with OpenSubdiv up to `refineLevel`. Normals are computed when authored normals are missing.
  - Skinned meshes are posed with UsdSkel (`UsdSkelSkinningQuery`) at the time code. `PointInstancer`s are expanded into instances (instance transforms list + prototype mesh index).
- `pv3d_extract_materials`:
  - resolves `UsdPreviewSurface` networks (`UsdUVTexture`, `UsdTransform2d`, `UsdPrimvarReader`) into `ScenePbrMaterial` fields;
  - texture bytes are read through `ArAsset`, so USDZ-internal textures work.
- `pv3d_extract_cameras`, `pv3d_extract_lights`.
- `pv3d_extract_points`: `UsdGeomPoints`, plus a Gaussian-splat schema if this OpenUSD version has one (check the headers, e.g. a ParticleField / 3D Gaussian splat schema in usdVol or usdGeom); otherwise our documented primvar convention on `UsdGeomPoints`: `previewClone:splat:scale`, `:rotation`, `:opacity`, `:sh`.
- `pv3d_extract_volume(i, maxVoxels, …)`: dense density, and emission if present, sampled from OpenVDB grids into a bounded box (down-sampled to the budget), plus the index→world matrix.
- `pv3d_world_transforms(stage, timeCode, paths…)`, using `UsdGeomXformCache`, and `pv3d_time_varying(prims…)`.

*Edits* (each returns the previous value so managed undo can revert)
- Set common xform (translate, rotateXYZ, scale, pivot) via `UsdGeomXformCommonAPI`. Incompatible op stacks are rewritten to the common stack, after first recording the old stack.
- Set visibility; set material input value; disconnect texture / reconnect (undo).
- Duplicate prim: `SdfCopySpec` into the edit target, with a unique sibling name `<name>_copy`, `<name>_copy2`, ….
- Add, remove and set camera.
- Set stage up axis, with the reorientation transform applied on a root xform.

*Save and export*
- `pv3d_stage_save` (root layer in place; a USDZ is re-packaged atomically to a temp file, then replaced).
- `pv3d_stage_export(path, format usda|usdc|usdz, flags: flatten, compressTextures, compressGeometry)`.
  - USDZ uses `UsdUtilsCreateNewUsdzPackage`, or a manual `UsdZipFileWriter` with 64-byte alignment.
  - `compressTextures`: textures without alpha are re-encoded as JPEG q90 and capped at 4096 px, through a managed callback or Hio; the choice is documented.
  - `compressGeometry`: a binary crate with redundant authoring data stripped (unused primvars and prototypes, inactive prims after flatten). Documented honestly.
- `pv3d_usdz_unpack(path, folder)`.

*Import helpers* (build prims in an in-memory stage from managed arrays)
- `pv3d_author_mesh`, `pv3d_author_points_splats`, `pv3d_author_material_pbr`, `pv3d_author_volume_from_vdb(vdbPath)`, `pv3d_author_camera`.

*Storm*
- `pv3d_storm_create(stage, out storm)`: a hidden window plus a WGL core context on a dedicated thread, and `UsdImagingGLEngine` with HgiGL.
- `pv3d_storm_render(storm, width, height, view, proj, timeCode, settings, out rgba16f buffer)`.
  - Readback is the guaranteed path.
  - Optional fast path when `GL_EXT_memory_object_win32` and `GL_EXT_semaphore_win32` exist: render into a shared D3D12 texture by NT handle (`pv3d_storm_render_shared`).
- `pv3d_storm_pick` and `pv3d_storm_destroy`.
- Storm failure (no GL 4.5, driver issues) must be reported as unavailable with a reason, never crash.

**Tests**
- A small native test executable (CTest), plus the managed tests in §4, which exercise the real DLL on x64.

## 4. Managed scene layer (key: scene3d) — `src/PreviewClone.Scene3D` (+ tests)

**Engine and bindings**
- `Scene3DEngine : IScene3DEngine`:
  - extensions `.usd .usda .usdc .usdz .ply .stl .vdb .gltf .glb`;
  - header sniffing (`PXR-USDC`, `#usda`, the zip magic with a usd entry first, `ply\n`, binary STL heuristics, `glTF` magic, the VDB magic);
  - capability detection: native DLL present and loadable, OpenVDB available, Storm probed lazily.
- `NativeUsdBindings`: `[LibraryImport]` over `pv3d.h`, with a DLL resolver that looks in `<app>/3d/` and the repo `native/Preview3DEngine/bin/win-x64` in tests.
- `UsdWorker`: one STA-free dedicated thread per engine, with a queue, cancellation and handle ownership (like `PdfiumWorker`).

**Sessions and commands**
- `Scene3DSession : IScene3DSession`:
  - snapshot building with incremental `SceneChange` events;
  - time changes re-extract only time-varying prims (transforms) and skinned meshes;
  - edits through native calls; auto-fork per `Scene3DEditPolicy`.
- Commands are registered on the document's stack.

**Managed importers** (pure C#, bounds-checked, fuzzed)
- PLY: ascii and binary LE/BE.
  - Meshes: vertex/face, with normals, uvs and colours.
  - **3D Gaussian splats** are detected by `f_dc_*`, `opacity`, `scale_*`, `rot_*` and `f_rest_*`:
    - opacity goes through a sigmoid and scale through exp;
    - the quaternion is normalised and read as wxyz → xyzw;
    - SH degree is derived from the `f_rest` count.
- STL: ascii and binary, with welded normals.
- glTF 2.0 (`.gltf` + `.bin` + textures, and `.glb`):
  - meshes, materials (metallic-roughness; KHR_texture_transform optional), node hierarchy and cameras;
  - animations: TRS only (sampled);
  - skins: rest pose only, documented;
  - data URIs; relative URIs only.
- On x64, imports can be converted into a native in-memory stage through the authoring helpers. This is used for fork, save and export.

**Persistence**: through `IScene3DSession` save/export, with Version Store integration for single-file USD.

**Tests**
- Hand-written USDA covering:
  - sublayers, references, payloads, variants (with a selection switch), inherits, instancing;
  - a PointInstancer, a subdivision surface, a UsdSkel animation, `UsdPreviewSurface` with textures;
  - a camera, lights, time samples.
- USDC and USDZ produced by the native export, then re-read. A VDB is written by the native helper.
- Importer fixtures: generated PLY (mesh, and splats of degree 0 and 3), STL ascii and binary, glTF and glb.
- Auto-fork, edit/undo round-trips for every edit type, save and reopen.
- The security guard refuses a `\\server\share` reference and an `http://` reference. Budgets are enforced. Fuzzing of every parser.
- Real-world: at least five USDA/USDZ files from the OpenUSD source tree open without errors.

## 5. Renderers (keys: renderer, raytracer) — `src/PreviewClone.Rendering3D` (+ tests)

All managed on Vortice D3D12, sharing the app's device. Shaders are HLSL compiled by DXC (SM 6.0+, raytracing lib_6_3). The output is the shared `R16G16B16A16_FLOAT` canvas texture. The 2D canvas pipeline and the glass pass compose and sample it exactly as for PDFs and images.

`PreviewClone.Rendering` gets a small public seam so that the 3D renderer can supply the canvas texture source and receive viewport size, DPI and HDR state. The contracts engineer adds it; it must not break the M2 glass pass.

**D3D12 PBR (default)**
- Forward rendering with metallic-roughness and specular workflows, with UsdPreviewSurface parity.
- Image-based lighting: a procedurally generated HDR environment is prefiltered into specular mips plus an SH irradiance, and the BRDF LUT is generated on the GPU.
- Stage lights, and one shadowing light: cascaded shadow maps for distant lights or the dominant environment direction.
- Normal maps, alpha cutout and blended transparency (sorted per draw), double-sided.
- Reverse-Z depth, 4× MSAA.
- Infinite ground grid (`Scene3DShowGrid`) aligned to the up axis.
- Selection outline (blue, as in VISUAL-SPEC), gizmo overlay pass, and an ID buffer (R32_UINT) for picking.
- Exposure and Gamma from `Viewport3DSettings`. In HDR the output is scene-referred scRGB; in SDR it goes through the existing tone map.

**Gaussian splats** (primary for splats on every backend)
1. A compute pass projects the splats: view-space depth, 2D covariance via the Jacobian, conic, radius, colour from SH at the view direction, and frustum and opacity culling.
2. A GPU radix sort sorts by depth: 32-bit keys, 4 passes × 8 bits, with prefix sums. This is our own implementation, tested against a CPU sort.
3. Splats are drawn as instanced quads with the elliptical Gaussian falloff, alpha-blended back to front, and depth-composited with the opaque PBR scene (depth test, no write).

**Volumes**
- The dense grid is uploaded as a 3D texture and ray-marched in a full-screen pass: Beer–Lambert, single scattering from the dominant light, emission, and a jittered step size.

**OpenUSD Storm** (backend `OpenUsdStorm`)
- Frames come from `pv3d_storm_render` (readback or shared texture) and are uploaded into the canvas texture.
- Gizmos and selection are drawn by our overlay pass on top, using our own depth from a depth-only pass.
- Unavailable on ARM64 or on failure, with a reason.

**Raytracer** (key: raytracer; backend `Raytracer`)
- A DXR 1.1 path tracer:
  - BLAS per mesh, TLAS per frame, with instance transforms;
  - progressive accumulation that resets on change;
  - materials: UsdPreviewSurface → a GGX microfacet BSDF with dielectric transmission/refraction (`ior`, opacity < 1);
  - environment importance sampling; area lights;
  - volumes via delta tracking on the 3D texture; splats rasterised and composited (documented);
  - Russian roulette; a denoise-free display.
- **Shadow Distance** (enabled only for Raytracer with Photoreal off) limits shadow-ray length in scene units, as a soft shadow-range control.
- **Photoreal on**: progressive full quality with stage lights plus the default environment. The renderer and environment pickers are disabled, as the spec requires.
- Quality presets `RaytraceQuality` (Draft 16 spp / 4 bounces, Good 128 / 8, Best 1024 / 12) are used for offline export.
- A **managed CPU fallback tracer** (BVH SAH, multi-threaded, same BSDF subset) is used for offline export when DXR is unavailable. The interactive viewport then offers Raytracer as unavailable, with a reason.

**Tests** (WARP)
- PBR golden-image checks with tolerances, on generated scenes: a lit sphere with a known albedo, metal/rough grids, a textured quad UV orientation, transparency ordering.
- ID-buffer picking; MSAA resolve.
- Splats: projection maths against the CPU, radix sort against the CPU on 1 M keys, a rendered Gaussian matching the analytic falloff.
- Volume: a constant-density cube against the Beer–Lambert analytic result.
- DXR, when available: a furnace test (white environment, white diffuse → 1.0 ± 2%) and a glass sphere refraction sanity check.
- CPU tracer against DXR on a simple scene (mean error budget).

## 6. Viewport and App shell (key: app-viewer)

**Document view**
- A 3D document opens in the normal canvas area: the same SwapChainPanel; glass toolbar capsules float over the 3D frame.
- Navigation:
  - left-drag orbits; right-drag or Shift+left-drag pans (middle-drag too); wheel or pinch zooms toward the cursor;
  - double-click frames the clicked object;
  - **Zoom to Selection** (Ctrl+3 and the View menu); **Zoom to Fit** (Ctrl+0, same as the 2D actual-size slot);
  - all through `OrbitCameraController`.
- A locked camera ignores navigation and shows a lock badge.

**Toolbar** (3D variant of the floating capsule)
- Camera menu: Viewport Perspective plus the stage and user cameras.
- Appearance popover:
  - Exposure (EV −5…+5) and Gamma (1.0–3.0) sliders;
  - **Photoreal** toggle, which disables the Renderer and Environment controls;
  - Renderer picker (D3D12 PBR / OpenUSD Storm / Raytracer, each disabled with a reason when unavailable);
  - Environment picker;
  - **Shadow Distance**, enabled only for Raytracer with Photoreal off (`Viewport3DSettings.IsShadowDistanceEnabled`).
- Gizmo mode buttons Move / Rotate / Scale (W/E/R, Q = none).
- Info (Inspector) and Share/Export, as in 2D.

**Animation scrubber**: a glass capsule at the bottom centre, shown only when the stage has a time range.
- Play/pause button (Space toggles); the timeline slider shows the time code and seconds.
- Looping is on by default. **Alt-click Play** plays once.
- Driven by `AnimationClock` at the stage `timeCodesPerSecond`.

**Status and settings**
- Status/subtitle: the format, then "x64 engine unavailable" or "View only" / "Edited copy" where it applies. Warnings come from the stage (skipped external references, budgets) as an InfoBar inside the canvas, dismissible.
- Settings › 3D pane becomes enabled: Default renderer, Default environment, Show grid.

## 7. Selection and gizmos (key: app-edit)

**Selection**
- **Click** selects a mesh or group: the top-most model-level ancestor below the pseudo-root that is not the root itself. A second click on the same object drills down one level.
- **Alt-click** selects the exact sub-mesh (the mesh prim or GeomSubset under the cursor).
- **Alt+Shift-click** selects the bound material prim (the Inspector opens on the Material tab).
- Esc clears the selection; Shift-click adds to it.
- Selection is shown with the outline and synchronised with the Object Hierarchy.

**Gizmos**
- RGB X/Y/Z axis handles plus a **Gray** screen-plane handle for Move, Rotate (three rings plus a gray view ring) and Scale (axis cubes plus a gray uniform centre).
- Constant screen size; hover highlight; drag shows a numeric readout.
- Edits preview live and commit one `Scene3DCommand` on release. Esc cancels the drag.

**Pivot and drag modifiers**
- **Adjust Pivot**: a toggle in the Object tab and a context menu entry. Drag the pivot handle, or **Reset Pivot**.
- **Alt+Drag** on a gizmo handle duplicates the prim first, then moves the copy: one undo step.
- **Shift+Drag** on the Gray move handle surface-snaps.
  1. Ray-cast under the cursor against other geometry, using the ID-buffer position or a CPU BVH.
  2. Place the object's pivot on the hit point.
  3. Optionally align its up axis to the surface normal; Ctrl disables the alignment.

**Edit permissions**
- Editing a view-only document shows why, e.g. ARM64 or not native.
- The first edit of a fork-on-edit document shows a brief notice: "Editing a copy — Save will ask where to save it."

## 8. Sidebar and Inspector (keys: app-viewer, app-edit)

**Sidebar modes for 3D documents**
- **Object Hierarchy**:
  - a tree of prims with type icons (Segoe Fluent Icons) and **eye toggles** (visibility edit, undoable);
  - a **star** on the file reference root(s); search filter; selection synced with the viewport;
  - lazy children through `GetPrimChildren`.
- **Cameras**:
  - live thumbnails per camera (low-res PBR renders, throttled to at most 2 fps, paused when hidden);
  - **lock toggles**;
  - a **+** menu to add a Standard or Immersive camera at the current viewpoint;
  - click to look through a camera.
- The Thumbnails, TOC and other 2D modes are hidden for 3D documents. The sidebar menu shows the 3D modes; this replaces the M1 placeholder.

**Inspector tabs** (the Object3D, Material3D and Camera3D enums exist)
- **General**: format, prim, mesh, triangle, light, material, camera and splat counts, volumes, up axis, metres per unit, time range, layer count, file size, edit policy. **Stage reorientation**: Y-up / Z-up.
- **Object**:
  - scrubbable Translate / Rotate / Scale number boxes (drag the label to scrub, type to set);
  - **Constrain Proportions**; Visible; Adjust Pivot / Reset Pivot;
  - read-only prim path and type.
- **Material**: Diffuse (colour), Emissive (colour), Specular (colour or metallic-roughness pair, per the workflow), Opacity (0–1).
  - A channel bound to a texture is **dimmed** and shows the texture name with **Reset Value**, which detaches the texture so the value becomes editable.
- **Camera**:
  - Standard: focal length (mm), vertical aperture (mm), resolution (w × h);
  - Immersive: also IPD (mm) and convergence distance;
  - lock toggle.

## 9. Export (key: export3d) — `src/PreviewClone.Scene3D/Export` + App Export dialog 3D page

The contract (`IScene3DExportService` and its option/result records) lives in `Core.Abstractions.Scene3D`; the implementation stays in `Scene3D.Export` (integration note, ARCHITECTURE §10).

**USD**
- Format USD / USDA / USDC / USDZ. USDZ has an "Unpack to folder" option; plain USD has an ASCII / Binary choice.
- Compress Textures and Compress Geometry checkboxes (§3).
- A PLY splat source shows the non-standard-conversion warning.

**Still image**
- PNG / JPEG / HEIC / TIFF / EXR (EXR via Magick HDRI) from the active viewport camera.
- Width × height, defaulting to the viewport or the camera resolution.
- Renderer: the current one, or Raytracer with a quality preset.
- Transparent background option (PNG/TIFF/EXR).

**Frame sequence**: Start / End / Step time codes; numbered files `name_0001.png`; cancellable progress.

**Movie**
- MP4 (H.264, Media Foundation `IMFSinkWriter`, hardware encoder when available); a custom range; fps from the stage (override 24/25/30/60); bitrate preset.
- **MOV**: the same H.264 stream in a QuickTime-branded MP4 container (`ftyp` major brand `qt  `). A check that Windows Media Foundation can read it back is part of it.
- No FFmpeg.

**PDF**: one page holding the rendered image at its aspect ratio, through the existing PDF engine.

**Spatial / Immersive HEIC**
- From a user Immersive camera: render the left and right eyes (`StereoCameraRig`) at the camera resolution.
- Encode each as HEVC Main (Media Foundation HEVC encoder MFT; hardware on this Intel Arc).
- Write a HEIF file ourselves:
  - `ftyp heic`; `meta` with `hdlr pict`, `pitm`, `iinf`, `iloc`, and `iprp` (`hvcC`, `ispe`, `colr`);
  - `grpl` with a **`ster` entity group** (left, right), per ISO/IEC 23008-12 stereo pairs; `mdat`.
- Camera intrinsics and baseline go in documented XMP (`previewClone:` namespace). Document exactly what Apple-ecosystem viewers may additionally expect, and do not use Apple branding.
- Without an HEVC encoder MFT: unavailable, with the reason "needs an HEVC encoder (HEVC Video Extensions or GPU encoder)".
- Verification:
  - parse the box structure back;
  - decode both items with the Media Foundation HEVC decoder (or WIC HEIF if HEVC Video Extensions are installed); otherwise structure-only, with a reason;
  - compare the left and right images against the renders.

**Batch and Share**: the Windows Share contract shares the exported file. Batch export is unchanged for 2D.

## 10. Verification and acceptance

- Clean `dotnet build PreviewClone.slnx`: 0 warnings, 0 errors. `dotnet test PreviewClone.slnx`: everything passes, skips have reasons. The ARM64 App build succeeds (no native engine).
- The native build is reproducible from the scripts. `THIRD-PARTY-NOTICES.txt` ships with the App.
- Sample assets (generated by `tools/PreviewClone.SampleGen` `--m4`, no downloads):
  - a multi-layer USDA set with a variant switch;
  - an animated USDA (xform and skel);
  - a USDZ with textures;
  - a 3DGS PLY (about 200k synthetic splats forming a recognisable object, SH degree 3);
  - a PLY mesh, an STL, a glTF/glb;
  - a VDB smoke-ball written through the native helper;
  - an Immersive camera scene.
- End-to-end in the App, with screenshots `artifacts/screenshots/m4-*.png` in light and dark themes:
  - open each sample; orbit/pan/zoom; Zoom to Selection;
  - every renderer: PBR, Storm, Raytracer progressive and Photoreal, plus splats and a volume;
  - the animation scrubber (loop, play once);
  - click / Alt / Alt+Shift selection; each gizmo mode with undo; Alt+Drag duplicate; Shift+Drag surface snap;
  - Object Hierarchy eye toggles and star; Cameras sidebar with live thumbnails, lock and + Immersive;
  - Inspector Object/Material/Camera edits, including Reset Value on a textured channel;
  - stage reorientation;
  - auto-fork on a multi-layer stage and on a PLY;
  - save and reopen a single-layer USD and a USDZ;
  - every export target, each verified by reading it back (USD re-open, image decode, MP4/MOV read back via Media Foundation, PDF render, spatial HEIC parse plus decode).
- Docs: the MILESTONES M4 table, ARCHITECTURE §10 (contracts, projects, C ABI summary, native packaging), and `native/Preview3DEngine/README.md` updated.

## 11. Deviations of the implementation

- **Storm lighting:** the environment preset reaches Storm as a dome light and a key light. Storm draws no shadows for them.
- **Import checks:** USD and VDB files are opened once in a helper process before the App opens them, so opening shows
  progress with Cancel when it takes longer than 0.6 s.
- **Version History:** single-file USD scenes edited in place are versioned like PDFs and images: Last Opened on open, the
  state before each save (by the session), Before Restore, and Last Saved when Revert To needs the file as saved. The browser
  draws the live scene and the selected version offline with the D3D12 renderer (a version is opened read-only from a temporary
  copy, drawn and closed; images are cached by content hash). Textures and layers next to the document are read from its folder
  as they are now, and the pane says so: with `DocumentOpenOptions.RelativeAssetFolder` (read-only sessions only) the engine opens
  a text rendition of the version from its private working folder in which relative asset paths are absolute paths into the
  document's folder. Nothing is written there, nothing is copied from it, and the native guard judges every path as before.
  A folder on a network share or device is not used. Restore and Revert To › Last Opened / Last Saved replace the open scene in place
  (`IScene3DSession.ReloadFromDiskAsync`); forked, imported and multi-layer documents keep Revert To › Previous Version (as a
  Copy) only.
- **Share:** it shares the file on disk. A scene with changes that are not in its file asks whether to export first. After an
  export, a bar offers Share (up to 100 files) and Show in Folder.
- **Unlocked cameras:** navigating while looking through a scene camera leaves that camera and shows a short notice; the camera
  does not move.
- **Mapped network drives** are allowed for referenced files (the user is already signed in to that server). Device and URL
  paths stay refused, and so do UNC paths outside the share the document itself was opened from.
- **PLY and STL** meshes are drawn from both sides, and PLY triangles are turned to agree with the normals in the file: neither
  format says which side is the outside.
- **Large sequences:** a numbered sequence never replaces files without asking in the Export sheet.
