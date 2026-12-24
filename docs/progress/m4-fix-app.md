# M4 fix-app (fixer 2 of 2: App + final verification) - handoff

State: started 21/12. Helpers: artifacts/m4/fix/b.sh (build|test); my logs: artifacts/m4/fix-app/.

Todo (in order): App findings SPEC-1,6,7,8,9,10; App handling of save conflict (SEC-2), sequence conflict (SEC-3), engine faulted
(SEC-4), notices in csproj (SEC-10), %TEMP%\PreviewClone\scene3d sweep (GAP-4); gaps: Share after export, keyboard orbit/pan, SampleGen
extension, Release warnings D3D12DeviceProvider; Storm environment/shadows, VDB budget; clean verification; screenshots; docs.
Done (code, App compiles): SPEC-1/6/7/8/10; save conflict sheet; Auto-Save of single-file USD + conflict notice; opening bar with Cancel;
exported bar (Share / Show in Folder); sequence overwrite question in the Export sheet; engine-stopped messages; temp folder sweep;
notices shipped on both platforms; 3D keys in Shortcut help; Storm environment = dome light (ABI 3, native + managed + tests).
Native: build ALL_BUILD, then `cmake --install native/Preview3DEngine/build --config Release` (tests and the App read bin/win-x64).
Also done and checked in the running App: SPEC-9 (sheet waits for its template), save conflict, Auto-Save + conflict notice, sequence replace/cancel,
opening bar + Cancel, movie cancel, row names for screen readers; Storm key light; NEW BUG fixed: Storm exports > 2048 px were tiled wrongly
(FrameInputs.ExternalRect + test); Release warnings gone. E2E driver: artifacts/m4/fix-app/Run-E2E.ps1, Env.ps1, Opening.ps1, Cancel.ps1.
PLY/STL drawn from both sides (inverted winding was drawn inside out); Revert To > Previous Version (as a Copy) for 3D.
Final state verified: native clean 0 warnings, CTest 19/19; slnx 0/0; 1,891 tests passed, 1 skipped, 0 failed; ARM64, Release, SampleGen 0/0. Docs updated.
Window screenshots m4-final-*.png taken and checked (Shoot-Final.ps1, Bars.ps1; both need an unlocked PC).
Open for the owner: Storm draws no shadows; Version History cannot show 3D versions; navigating leaves an unlocked scene camera unmoved.
