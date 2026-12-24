# M4 deps — handoff (native third-party stack, M4-DESIGN §2)

Status legend: [x] done · [~] in progress · [ ] todo

- [x] .gitignore entries (thirdparty src/build/install/logs/smoke/build, Preview3DEngine/build)
- [x] scripts/Fetch-3DDeps.ps1 + native/thirdparty/deps.lock.json (6 archives, SHA-256 recorded, -VerifyOnly passes 19:18)
- [x] scripts/Build-3DDeps.ps1 (vcvarsall x64, VS 17 2022 generator, MultiToolTask cap <=6, CL_MPCount=1, resume
      without reconfigure, PCH NTFS compression, disk guard, stamps in install/.stamps, vctip cleanup)
- [x] zlib (static zs.lib)  [x] c-blosc (blosc.dll)  [x] oneTBB (tbb12.dll, tbbmalloc.dll)  [x] OpenSubdiv (static osdCPU/osdGPU)
- [x] OpenVDB (openvdb.dll)  [x] OpenUSD (lib/usd_ms.dll 36.7 MB, Storm/HgiGL/hdx/usdImagingGL compiled in)
- [x] native/thirdparty/cmake/Pv3dThirdParty.cmake (consumer import + pv3d_stage_thirdparty_runtime)
- [x] smoke: OK (only System32 on PATH, staged DLLs + merged usd/ tree) -> logs/smoke-run.log, artifacts/m4/deps/
- [x] THIRD-PARTY-NOTICES.txt (160 KB), README.md (versions, hashes, rebuild, time, disk, runtime list)
- [x] build trees deleted; no lingering processes

Facts / gotchas
- Runtime DLLs: usd_ms.dll, openvdb.dll, tbb12.dll, tbbmalloc.dll (+ msvcp140, vcruntime140, vcruntime140_1).
  NOT needed: blosc.dll, zlib DLL, osdCPU DLL (M4-DESIGN §3 list is stale on these). Resources: merge
  install/lib/usd + install/plugin/usd into "<dir of usd_ms.dll>/usd/".
- Consumers must find OpenGL and provide ZLIB::ZLIB before pxr/OpenVDB configs (helper does it).
- OpenVDB 14 vendors Blosc/LZ4 (USE_BLOSC no-op), no delayed-loading option; USE_ZSTD must be OFF.
- OpenUSD 26.11 needs find_package(Boost) with OpenVDB on: satisfied by cmake/boost-shim (empty, no Boost code).
- OpenSubdiv: Storm needs osdGPU, so OpenGL stays ON in OpenSubdiv (static libs only on Windows).
- oneTBB: pass -DTCM_BUILD=OFF explicitly. Call the build script with `&` (not -File) when passing -Steps arrays.
- Git-Bash `df` misreports C: free space; trust Get-PSDrive. compact keeps LastWriteTime (no MSBuild rebuild).

Next step: none (milestone item complete). Rebuild: see native/thirdparty/README.md.
