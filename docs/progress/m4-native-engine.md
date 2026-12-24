# M4 native-engine — handoff (Preview3DEngine.dll, M4-DESIGN §3)

Status legend: [x] done · [~] in progress · [ ] todo   (files under native/Preview3DEngine)

- [x] CMakeLists.txt, include/pv3d.h (full ABI; function pv3d_prim_get_info — renamed from pv3d_prim_info, which clashed with the struct typedef)
- [x] src: common, guard, api_core, undo (UndoBuilder rolls back in its destructor unless committed), extract(.cpp/_mesh/_shading),
      edit, io (save/export/usdz/unpack), author, vdb, storm — all written
- [x] tests/main.cpp + fixtures.h + test_framework.h (groups: abi open compose traverse extract materials skel instancer points
      edit undo save export usdz vdb guard author storm)
- [x] build: DLL + pv3d_tests compile /W4-clean (artifacts/m4/native-engine/build.cmd <target> [--clean-first])
- [x] all 18 groups pass when run one by one (Storm on Intel Arc GL 4.5 incl. shared D3D12 texture)
- [x] README.md, docs/ARCHITECTURE.md §10 C ABI summary
- [x] clean rebuild (--clean-first, ALL_BUILD): 0 warnings / 0 errors at /W4 (build-clean.log); CFG instrumented; 68 exports
- [x] ctest: 18/18 groups, 35 cases passed, 0 skipped (artifacts/m4/native-engine/ctest.log)
- [x] cmake --install -> native/Preview3DEngine/bin/win-x64 (89 MB); tests rerun from a copy with PATH=System32 only: pass
- [x] leftover vctip/MSBuild node/mspdbsrv from my builds stopped

Decisions / gotchas
- Splats: native UsdVolParticleField3DGaussianSplat (read + authored); UsdGeomPoints primvars previewClone:splat:{scale,rotation,opacity,sh} also read.
- Asset guard = Pv3dGuardResolver (ArDefaultResolver subclass) in pv3d/plugInfo.json, ArSetPreferredResolver in pv3d_init.
- Export/save write into %TEMP%/pv3d-* first, then copy next to the target and MoveFileEx (atomic). USDZ save = re-zip original members + new root.
- VDB read via openvdb::io::Stream (wide-path ifstream / ArAsset buffer), write via io::File (ASCII paths) else Stream.
- _SILENCE_CXX20_OLD_SHARED_PTR_ATOMIC_SUPPORT_DEPRECATION_WARNING needed (OpenUSD hd/dataSource.h).
- pv3d_init: register plug-ins + ArSetPreferredResolver BEFORE SdfLayer::SetDetachedLayerRules (it creates the resolver).
- Storm needs a GL *compatibility* profile context (HgiGL uses GL_POINT_SMOOTH etc.; core profile draws nothing on Intel).
- New additive ABI fn pv3d_storm_adapter_luid (GL_DEVICE_LUID_EXT) so callers create shared textures on the GL adapter.
- PV3D_DIAGNOSTICS_TO_STDERR=1 echoes OpenUSD diagnostics (debugging).
- Machine sleeps: a configure once "took" 8.7 h (suspend). Always run builds in background with logs.
- Stop leftover vctip.exe after builds (MSVC telemetry).

Status: DONE. Logs: artifacts/m4/native-engine/{build-clean,ctest,install}.log.
