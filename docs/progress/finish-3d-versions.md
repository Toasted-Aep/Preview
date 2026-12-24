# finish 3d-versions - handoff checklist

Logs/work: artifacts/finish/3d-versions/
- [x] 0 read code (VersioningShell, VersionHistoryView/VM, ShellViewModel.Versioning, Scene3DSession, Scene3DDocumentView)
- [x] 1 Core: IScene3DSession.CanReloadFromDisk + ReloadFromDiskAsync (default members, additive)
- [x] 2 Scene3D: Scene3DSession.Reload.cs (DocumentCheck + copy-validate on worker, then release + reopen); tests ReloadFromDiskTests (4, pass)
- [x] 3 Versioning: VersionRestoreService keeps 3D current state (was skipped) + rollback on reload failure; VersionTracker.IsTracked
      includes single-file USD (Last Opened); tests
- [x] 4 App (code, builds 0/0): Scene3DPersistenceService.RevertAsync -> reload + clear undo; VersioningShell CanBrowse/CanRestore 3D, prevalidate version,
      LastSaved fallback (snapshot on-disk file); VersionHistoryViewModel 3D sources (offline D3D12 render + cache, icon fallback);
      Revert To menu; restore notice; Scene3DDocumentView.OnReloadedFromDisk (selection, clock)
- [x] 5 App verification: Drive.ps1 phases seed,browser,restore,revert,copy all PASS; shots finish-3d-versions-{browser,restored}-{light,dark}.png
- [x] 6 docs (MILESTONES row -> done, M4-DESIGN deviation, ARCHITECTURE finish-step section)
State: DONE. Final: App x64 build 0/0; Core.Tests 973, Scene3D.Tests 137, Versioning.Tests 69 all pass (new: 4+4+1).
Gotchas:
- OpenUSD layer registry shares layers by identifier: a stage opened while the old one lives gets the old in-memory layer.
  Hence reload validates a temp COPY first, then releases the old stage, then reopens the real path.
- Preview3DEngineCheck.exe only catches crashes/time/memory; a USDA syntax error passes it (copy-validate catches it).
- dotnet test filter: use --filter "FullyQualifiedName~X" (VSTest), not --filter-class.
- Existing test SaveInPlace_RecordsAVersionFirst asserts exactly one snapshot per session save: do not add a LastSaved snapshot in the session.
- Driver races: --3d-steps continue immediately; add wait:N after a mark the driver checks.
- PowerShell 5.1 reads BOM-less scripts as ANSI: match non-ASCII with \u00B7 in regex.
