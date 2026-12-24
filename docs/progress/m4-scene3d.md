# M4 scene3d — handoff (managed scene layer, M4-DESIGN §4)

Legend: [x] done · [~] in progress · [ ] todo   (src/PreviewClone.Scene3D, tests/PreviewClone.Scene3D.Tests; not Export/)

- [x] read docs + Core contracts (no predecessor work existed besides the skeleton)
- [x] Native/Pv3dStructs.cs, NativeUsdBindings.cs ([LibraryImport] mirror of pv3d.h), Pv3dLibrary.cs (resolver: explicit dir,
      env PREVIEWCLONE_PV3D_DIR, <app>/3d, <app>), UsdWorker.cs, NativeStage.cs (typed wrappers + DTO conversion, NativeStorm)
- [x] Import/: ImportedScene (+NodeAnimation, ImportedSceneTransforms), ImportHelpers, PlyImporter, StlImporter, GltfImporter — compile
- [x] Native/NativeSceneBuilder (snapshot build/refresh, reuse by key, time re-extract), Import/ImportConversion (snapshot, skeleton USDA + authoring)
- [x] Scene3DSession (edits/tokens, fork, save/saveas/export, Storm frames), Scene3DEngine (+Options, sniffer, Storm probe, WriteDenseVdbAsync), DI — builds 0/0 (untested)
- [x] src fixes this session: triangle/splat budgets enforced in NativeSceneBuilder.Extract (skip + warning), LayerCount excludes
      the session layer, binary-STL sniff by file length (Sniff(header, length)), UsdWorker cancels queued items at once (never a
      running one), Warnings include session warnings (imports), RevertAsync handles Scene3DCommand-merged drags (ordered
      AppliedEntry list; merged edit = trailing run with same target, first Before / last After)
- [x] more src fixes: StormFrameRequest(View?, Projection?) + Scene3DSession.ToGlProjection (renderer's reverse-Z/off-axis
      projection -> GL); WriteUsd re-anchors texture asset paths by resolving every @path@ (native export writes them RELATIVE)
- [x] Tests (86 pass, 0 skip): UsdFixtures, EngineTests (sniffer, worker, caps, Storm probe, GL projection), NativeSceneTests,
      NativeEditTests (every edit do/undo, merged drag via UndoStack, rollback, save+version, auto-fork+SaveAs, glTF fork->USDZ,
      splat export warning, PLY/STL/GLB -> USDA round trip, USDZ unpack), RealWorldUsdTests, ServiceCollectionExtensionsTests
- Real-world files (source/pxr/...): usdImaging/usdImagingGL/testenv/{testUsdImagingGLSubdivisionOsd3/subdivMesh.usda,
  testUsdImagingGLDoubleSided/Ring.usda, testUsdImagingGLPointInstancer/pi_basic.usda, testUsdImagingGLUsdSkel/arm.usda,
  testUsdImagingGLAnimatedCamera/cameraMoving.usda, testUsdImagingGLInstancingWithMaterials/cubeShaded.usda},
  usd/bin/usddiff/testenv/testDiffToolIterateUsdz/a.usdz, usd/usd/testenv/testUsdUsdzFileFormat/single_usda.usdz
  (nested_anchored_refs.usdz warns "deprecated crate 0.7.0" -> not used)

Next step: final full build of Scene3D + tests (done 0/0, 86 pass) - only polish left.
App hookup (not mine): renderer.SetExternalFrameProvider((r, ct) => session.RenderStormFrameAsync(new StormFrameRequest(r.Width, r.Height,
  r.Camera, r.TimeCode, clear, selection, r.View, r.Projection), ct) -> new ExternalFrame(f.Width, f.Height, f.Rgba16F)).

Design decisions
- Undo tokens: ordered AppliedEntry(edit instance, native token) list; RevertAsync = pv3d_edit_undo (LIFO, merged runs too).
- Native undo records of commands dropped from the undo stack are only freed when the stage closes (no Core hook).
- Fork: multi-layer USD / VDB = flag only (edits stay in the in-memory root layer, Save -> SaveAs). Imports = skeleton USDA
  (Xform hierarchy + time-sampled matrices) in a temp folder, opened natively, then meshes/materials/splats/cameras via helpers.
- Leaves of imports (Mesh/Camera/splats) have identity locals; node Xforms carry transforms/animation.
- Textures are read eagerly (cached per resolved path) - SceneTexture byte funcs never call native off the worker.

Gotchas
- OpenUSD keeps a layer cached while any open stage uses it: a file rewritten on disk reopens stale until the other
  document closes (native pv3d_stage_open does not Reload) - tests close first.
- pv3d_stage_export refuses a target whose folder does not exist.
- Lambdas passed to Pv3dLibrary.CallPacked capture stackalloc pointers (not &local) to avoid CS1686.
