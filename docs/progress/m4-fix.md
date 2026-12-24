# M4 fix (fixer 1 of 2: native + Scene3D + Rendering3D + Core + scripts; NOT the App) - handoff

State 21/12: ALL engine-side items done. Native Release clean rebuild /W4: 0 warnings; CTest 19/19; installed to bin/win-x64 (ABI 2).
Core.Tests 912, Scene3D.Tests 127, Rendering3D.Tests 108 pass (0 failed, 0 skipped). App x64 Debug compiles unchanged (0 warnings).
Helpers: artifacts/m4/fix/b.sh (build|test <Project> [filter]; prints rc, exits 0), nbuild.ps1, ctest.ps1. Logs in the same folder.

Done
- SEC-1, 8, 9, GAP-3 guard.cpp; SEC-2 io.cpp SaveRootLayer + PV3D_E_CONFLICT, Scene3DSession.SaveAsync(bool overwriteChangedFile), HasFileChangedAsync
- SEC-3 Scene3DExportService: frames in a sibling staging folder, placed at the end with roll-back; Scene3DExportConflictException
- SEC-4 Preview3DEngineCheck.exe (own process, memory + time limit) run by Native/DocumentCheck.cs before every USD/VDB open; SEH -> PV3D_E_FAULTED
- SEC-5, 7, 12, SPEC-4, 11 importers; SEC-6 TextureHeader.cs + TextureDecoder.cs; SEC-10 notices (native + repo-root); SEC-11 LoadLibraryExW, env override only in DEBUG
- SPEC-2 normals (native), SPEC-3 MaterialSlots.cs + channels in all 3 renderers, SPEC-5 DomeEnvironment.cs, SPEC-7 SceneChangeKind.Geometry, SPEC-8 fork reset + ScenePrimInfo.IsImageable
- GAP-1 fuzz group, GAP-2 int64 VDB extents, GAP-4 session deletes stream copies, GAP-5 streams/ACL kept; RefusedAssetScope (parallel opens)

For the App (fixer 2)
- Save: catch Scene3DSaveConflictException -> Save As / Overwrite (SaveAsync(true, ct)) / Cancel.
- Export3DSheet: GetExistingSequenceFiles -> "Replace N files?" -> OverwriteExisting = true. Without it a second export to the same name is refused.
- Ship repo-root THIRD-PARTY-NOTICES.txt on x64 and ARM64 (scripts/Write-AppNotices.ps1 regenerates it).
- SceneChangeKind.Geometry: refresh bounds/gizmo, never reload the hierarchy; let a running hierarchy load finish, queue at most one.
- SPEC-1, 6, 8 (IsImageable), 9, 10; start-up sweep of %TEMP%\PreviewClone\scene3d after a crash.
- Then ARM64 build, smoke test, MILESTONES/M4-DESIGN (ABI 2, check helper, dome maps).
