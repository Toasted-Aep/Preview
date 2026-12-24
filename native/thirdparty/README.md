# native/thirdparty — native 3D stack (Milestone 4, docs/M4-DESIGN.md section 2)

OpenUSD (monolithic `usd_ms.dll`, Storm/HgiGL included), OpenVDB core, oneTBB, OpenSubdiv, c-blosc and zlib, built
from source, Release x64, MSVC 14.44 (VS 2022 Build Tools, vcvarsall x64), Windows SDK 10.0.26100, CMake 4.3.1,
"Visual Studio 17 2022" generator, `/guard:cf` on every DLL. Nothing in this folder except the scripts' inputs is
versioned: `src/`, `build/`, `install/` and `logs/` are git-ignored and are recreated by the two scripts below.

## Sources (the only six downloads; verified by `scripts/Fetch-3DDeps.ps1 -VerifyOnly`)

| Name | Version | Archive (HTTPS, github.com) | Bytes | SHA-256 |
|---|---|---|---|---|
| zlib | 1.3.2 | `madler/zlib/archive/refs/tags/v1.3.2.tar.gz` | 1,566,911 | `b99a0b86c0ba9360ec7e78c4f1e43b1cbdf1e6936c8fa0f6835c0cd694a495a1` |
| c-blosc | 1.21.7 | `Blosc/c-blosc/archive/refs/tags/v1.21.7.tar.gz` | 2,503,372 | `3c81252accfeeabd236fa219a8bf564c4feed9feb7a3291c227b03a00adb976f` |
| oneTBB | 2023.2.0 | `uxlfoundation/oneTBB/archive/refs/tags/v2023.2.0.tar.gz` | 8,043,540 | `80cb62e62defeee67ea1885a6f72d97ac81404f8fde9cded62fb51524808a30c` |
| OpenSubdiv | 3_8_0 | `PixarAnimationStudios/OpenSubdiv/archive/refs/tags/v3_8_0.tar.gz` | 40,732,729 | `e5eab30a97c7cce6b5a9905ae488981759c3d86cbce01d58a6c75e1fd9857a2b` |
| OpenVDB | 14.0.0 | `AcademySoftwareFoundation/openvdb/archive/refs/tags/v14.0.0.tar.gz` | 5,748,548 | `2c38592a42a9dc1f3e9749418cc9d286d88ed912232dafee954ce5156174e5b0` |
| OpenUSD | 26.11.1 | `PixarAnimationStudios/OpenUSD/archive/refs/tags/v26.11.1.tar.gz` | 163,480,467 | `7670896e224ba18cd3cdb7cb58c149eea71af0d83c1120bc7040c1e581c1a559` |

`deps.lock.json` is the authoritative record (URL, size, hash, date). Nothing else is downloaded: FetchContent/CPM are
forced offline, OpenUSD is configured with plain CMake (not `build_usd.py`).

## Rebuild

```powershell
./scripts/Fetch-3DDeps.ps1                      # or -VerifyOnly when src/ is already populated
& ./scripts/Build-3DDeps.ps1 -Detached           # all steps; progress in native/thirdparty/logs/build-3ddeps.log
& ./scripts/Build-3DDeps.ps1 -Detached -Steps OpenUSD,smoke,notices -Jobs 6   # a subset
```

- Steps: zlib, c-blosc, oneTBB, OpenSubdiv, OpenVDB, OpenUSD, smoke, notices. A finished step writes
  `install/.stamps/<step>.json` and is skipped next time (`-Rebuild` ignores stamps).
- An interrupted step keeps `build/<step>`; the rerun skips configure on a generated tree (`-Reconfigure` forces it)
  and MSBuild compiles only what is missing. Build trees are deleted after a successful install (`-KeepBuildTrees`).
- At most 6 compiler processes by default (`-Jobs`, MultiToolTask, `CL_MPCount=1`): 12 parallel compilers grew the
  system-managed page file by several GB and the first OpenUSD run hit the disk guard.
- Disk guard (`-MinFreeGB`, default 4): checked before each step and every 30 s; the running tool is stopped below it.
  OpenUSD's precompiled headers (~100 MB each, ~6 GB in total) are NTFS-compressed in place with `compact` (about 3:1,
  timestamps kept, nothing rebuilds) when a step resumes and whenever free space gets within 1.5 GB of the guard.
- Smoke test: `native/thirdparty/smoke` (see Acceptance). Notices: `THIRD-PARTY-NOTICES.txt` is regenerated from the
  licence files inside the six archives.

## Options that matter (full command lines in `logs/build-3ddeps.log`)

- zlib: static only (`zs.lib`). c-blosc: shared, external zlib, no tests/benchmarks/fuzzers.
- oneTBB: shared `tbb12.dll` + `tbbmalloc.dll`, tests/examples/python/TCM off (TCM would need hwloc).
- OpenSubdiv: static `osdCPU.lib` + `osdGPU.lib`; GLFW/examples/tutorials/tests/docs/PTex/OpenMP/TBB/CUDA/OpenCL/DX/Metal
  off. OpenGL stays on because OpenUSD's Storm (`hdSt`) links `OpenSubdiv::osdGPU` (GLSL patch evaluators); both
  libraries are linked statically into `usd_ms.dll`.
- OpenVDB 14.0.0: core shared library only; binaries, Python, unit tests, docs, AX, NanoVDB, Houdini/Maya, EXR,
  Imath half, PNG, zstd, VCL off; zlib on. v14 has no delayed-loading option and vendors the Blosc/LZ4 codec it uses
  (`USE_BLOSC` is a deprecated no-op, `OPENVDB_USE_BLOSC` is always defined), so `openvdb.dll` does not import
  `blosc.dll`; it has no Boost or Imath dependency.
- OpenUSD 26.11.1: `PXR_BUILD_MONOLITHIC=ON`, shared, Python off, imaging + usdImaging + GL on (Storm via HgiGL),
  OpenVDB on, usdview/MaterialX/PTex/Embree/OIIO/OCIO/Alembic/Draco/PRMan/Vulkan/OSL/HDF5/Metal/exec/tools/tests/
  examples/tutorials/docs off. The vendored hioAvif (libavif/aom) and hioOpenEXR plug-ins are part of the OpenUSD
  sources and are compiled in. Every plug-in is inside `usd_ms.dll` (`"LibraryPath": ""` in its plugInfo.json).
- Boost shim: OpenUSD 26.11.1 still calls `find_package(Boost REQUIRED)` when OpenVDB support is on, although nothing
  it compiles includes or links Boost. `cmake/boost-shim/BoostConfig.cmake` (passed as `Boost_DIR`) only sets
  `Boost_FOUND`; it provides no Boost code, headers or libraries.

## Consuming the install (engine, smoke)

```cmake
set(PV3D_THIRDPARTY_ROOT "${REPO}/native/thirdparty/install")
include("${REPO}/native/thirdparty/cmake/Pv3dThirdParty.cmake")
target_link_libraries(Preview3DEngine PRIVATE ${PV3D_USD_LIBRARIES} OpenVDB::openvdb)
pv3d_stage_thirdparty_runtime(Preview3DEngine)   # optional post-build copy next to the target
```

The helper also works around two upstream export quirks: `pxrTargets.cmake` references `OpenGL::GL` without finding
OpenGL, and OpenVDB 14's shared target lists `ZLIB::ZLIB` without finding zlib.

**Runtime files** (verified with `dumpbin /dependents` and by running the smoke program with only System32 on PATH):

- `usd_ms.dll` (imports `openvdb.dll`, `tbb12.dll`, `OPENGL32.dll` + system DLLs), `openvdb.dll` (imports `tbb12.dll`),
  `tbb12.dll`, `tbbmalloc.dll` (loaded dynamically by tbb12 for its scalable allocator; optional but recommended).
- MSVC runtime imported by them: `msvcp140.dll`, `vcruntime140.dll`, `vcruntime140_1.dll` (app-local copies in
  `install/bin`; the other VC runtime DLLs there are not imported).
- Not needed at run time: `blosc.dll`, any zlib DLL (zlib is static), any OpenSubdiv DLL (static).
- Resources: merge `install/lib/usd/` and `install/plugin/usd/` into one `usd/` folder next to `usd_ms.dll`
  (plugInfo.json, glslfx shaders, textures, schema files; about 4.7 MB). `usd_ms.dll` searches
  `<its folder>/usd/` on its own; `pv3d_init` may also call `PlugRegistry::GetInstance().RegisterPlugins(<folder>/usd/)`.

## Acceptance (smoke)

`smoke/main.cpp` links `usd_ms` and OpenVDB through the helper, stages the runtime next to the exe, registers
`<exe>/usd/` explicitly, checks the Storm/HgiGL/hioOpenVDB/usdImagingGL plug-ins are registered, writes a generated
USDA with a reference and a variant selection, verifies composition, exports USDC (layer and flattened) and USDZ and
reads each back, writes/reads OpenVDB grids (zip and blosc), and prints `OK`. Last run (2026-12-14): OK, output in
`logs/smoke-run.log` and `artifacts/m4/deps/smoke-run.log`.

## Build time and disk use (2026-12-14, Core Ultra 7 255H)

| Step | Minutes | Notes |
|---|---|---|
| zlib / c-blosc / oneTBB / OpenSubdiv / OpenVDB | 0.7 / 0.7 / ~3 / 2.2 / 3.3 | oneTBB stamp says 0.1 (resumed tree) |
| OpenUSD | ~38 | 22.6 min with 12 jobs until the disk guard stopped it, 5.2 min PCH compression, 9.9 min resumed with 6 jobs |
| smoke | 0.3 | |

Total about 48 minutes of build time. Peak build tree: OpenUSD 8.1 GB (6 GB of it precompiled headers, before
compression). Kept on disk: `src/` 598 MB (sources + 222 MB of archives), `install/` 95 MB (`usd_ms.dll` 36.7 MB),
`logs/` 0.2 MB. All build trees are deleted.
