# M4 integrate — handoff (owns whole repo; no downloads, no camera)

Legend: [x] done · [~] in progress · [ ] todo

- [x] 1 Core: IScene3DSession DIMs GetTransformAsync/GetMaterialChannelAsync (+ MaterialInputValue.FromMaterial; App casts removed);
      IScene3DExportService + export records moved to Core.Abstractions.Scene3D (Scene3DExportServiceOptions stays in Scene3D.Export);
      SceneLight.Normalize/SolidAngle/DistantIrradiance/AreaRadiance (UsdLux/Storm semantics; PBR FramePlanner + RtLights use them;
      3 test fixtures set Normalize=true; Core test SceneLight_FollowsUsdLuxIntensitySemantics); Scene3DEngineOptions.SimulateArm64 +
      App flag --3d-simulate-arm64; Scene3DViewport.WarmUpRaytracer (once, pool thread). Declined: Storm Core seam, GetSnapshotAtAsync.
      VersionOverride: none exist. Builds: Core/Scene3D/Rendering3D/tests/App 0/0 (not yet re-tested)
- [~] 1b Known layer bugs: [x] Storm black = NOT a Storm bug: UsdLux distant intensity is radiance x solid angle (HdSt light.cpp); our renderers now match;; [x] PBR volume invisible = NaN time code (static stage) -> NaN jitter seed (SceneRenderer Emission.w/Exposure.w now finite; regression test CanvasAndBackendTests.SmokeBall_IsVisibleOnAStaticStage + ScatteringVolume_IsVisibleInInteractiveCanvasFrames); [x] grid depth *0.9997 (coplanar ground wins); Storm frames no depth (grid over geometry); raytracer warm-up call at doc open
- [x] 2 Packaging x64: <out>/3d has 176 files (all of native bin except include/pv3d.h): Preview3DEngine/usd_ms/openvdb/tbb12/tbbmalloc + msvcp140/vcruntime140(_1) 14.44 (System32 has 14.50), usd/ 165 files 4.8 MB, pv3d/plugInfo.json, notices; no duplicate DLL names in the whole output; onnxruntime 1.24.4 x1. ARM64: pending build
- [ ] 3 Clean verification (rm bin/obj src/tests/tools, restore, build slnx, test slnx, ARM64, CTest)
- [x] 4 SampleGen --m4 (tools/PreviewClone.SampleGen/M4Samples.cs, +Scene3D ref): 10 samples, all reopen with 0 warnings (~12 s): dotnet run --project tools/PreviewClone.SampleGen -- --m4
- [ ] 5 E2E in App
- [ ] 6 Screenshots m4-int-*.png

## E2E
- Driver: artifacts/m4/integrate/Run-IntE2E.ps1 (copy of app-edit driver; copies artifacts/samples/m4/* to work/<run>; -Scene <file>)
- New App steps (MainWindow.Scene3D.Edit.cs): pan, play:loop|once|pause, time, look, renderer, photoreal, reorient:y|z, add-camera:standard|immersive;
  3D-STATE now logs time/playing/once/backend/photoreal/up/cameras/active/locked/hidden/policy/viewOnly. Eye/lock buttons have
  UIA names "Hide <name>"/"Lock camera <name>" (EyeAutomationName/LockAutomationName).
- Inner tests after item 1: Rendering3D 58/58, Scene3D 107/107, Core 905 (SolidAngle precision fixed -> 4π sin²(a/4)).

- E2E DONE: renderers (PBR/Storm lit/Raytracer/Photoreal) shots m4-int-{pbr,storm,raytracer,photoreal}-light; volume PBR fixed (re-shoot
  pending after fix); splats; navigation (orbit/pan/zoom/zoom-to-selection, 3D-STATE camera values); exports through the sheet
  (UIA invoke Save*, pick Container/Image format): anim.usda/usdz, still.png/jpg/exr, 13-frame seq, MP4+MOV 97 frames HW encoder,
  page.pdf, stereo.heic -> SampleGen --verify-m4-exports artifacts/m4/integrate/exports: 22 files OK (logs/verify-exports.log).
- Also fixed: Rendering3D RS root SRVs + frame SRV table DATA_VOLATILE (debug-layer ERR on radix values A).
- Driver: UIA searches scoped to App windows (desktop-wide Descendants came back empty); invoke:Name* prefix; pick:Combo:Item*; dump:<ControlType regex>.

- E2E DONE (2nd batch): scrubber loop/once (3D-STATE time 35->91 playing, once ends at 96 paused); Storm on skel scene;
  selection click (group /World/Table, 2nd click drills to child), Alt (LegB), Shift add, Alt+Shift -> /World/Looks/Porcelain;
  gizmo move/rotate/scale + undo (dirty False after each undo); Alt+Drag duplicate (/World/Ball_copy, prims 31->32, undo);
  Shift+Drag snap ("Move to Surface"); hierarchy star + eye on layered (hidden=[/World/VaseBlue], forked=True + notice);
  cameras: thumbnails, lock (navigation ignored, "Hero is locked" badge), +Immersive (/ImmersiveCamera1); Inspector
  Translate X=0.6 + Reset Value (Diffuse) on m4-textured.usdz, save, reopen -> persisted; reorient z (+undo); USDA save+reopen;
  PLY auto-fork; open each sample; --3d-simulate-arm64 (USD refused with Arm64Reason, PLY/GLB view-only).
- Fixes from this batch: D3D12Scene3DRenderer cancelled Storm frame now dispatches the queued request (test
  StormBackend_ARequestQueuedBehindACancelledFrame_IsStillRendered) and logs supersede at Debug; debug-layer
  CreateResourceStateIgnored filtered (readback buffers must stay COPY_DEST on older runtimes); App test-switch
  DispatcherQueueTimers held in fields (a GC'd local timer silently dropped --3d-steps; --3d-steps also waits up to 30 s for
  the 3D view); SampleGen --verify-m4-exports + Scene3D InternalsVisibleTo(PreviewClone.SampleGen).

- Grid depth bias is now slope-scaled (fwidth before discard): MSAA samples of a coplanar floor let grid lines through,
  very visibly over Storm frames (tests Grid_IsHiddenUnderACoplanarGround_AtEveryMsaaSample,
  StormBackend_GroundCoplanarWithTheGrid_HidesTheGrid). App 3d/ items are None (not Content): Content files went into
  resources.pri and raised PRI263 on a clean build.
- Docs: ARCHITECTURE §10 "M4 integration decisions", M4-DESIGN §1 SceneLight.Normalize / §3 runtime list / §9 contract
  location, MILESTONES M4 rows.

- FINAL (clean state): bin/obj deleted, restore OK; `dotnet build PreviewClone.slnx` 0 warnings / 0 errors (two retries
  for transient CS2012/MSB3101 file locks, no compiler warnings in any attempt); `dotnet test PreviewClone.slnx` 1797 passed,
  1 skipped (M1 HEIC encode round trip), 0 failed across 12 projects; ARM64 App build 0/0 (no 3d/); native CTest 18/18.
  Logs: artifacts/m4/integrate/logs/clean-*.log, arm64-build.log, ctest.log, verify-exports.log.

## Remaining (known, not fixed)
- Storm has no image-based light from our environment presets (and no shadows): metals look black and floors darker than in
  PBR/Raytracer unless the stage authors a DomeLight.
- UIA-driven shots show keyboard focus rings (Inspector tab, hierarchy eye) because UIA invokes set keyboard focus.
- Navigating while looking through an unlocked scene camera falls back to the viewport perspective camera.
- New cameras are authored at the stage root (/ImmersiveCamera1), outside defaultPrim /World.
