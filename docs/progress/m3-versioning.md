# M3 versioning (key: versioning) — handoff checklist

Owned: src/PreviewClone.Versioning/**, tests/PreviewClone.Versioning.Tests/**.

- [x] 1 NtfsFileIdentityService (Interop/NativeMethods LibraryImport)
- [x] 2 SqliteVersionStore (+ VersionStoreOptions, schema v1, blobs, sweep, GC, prune, rebind)
- [x] 3 VersionTracker + VersioningPersistenceService decorator + DocumentSaveGate
- [x] 4 VersionRestoreService (restore / restore a copy)
- [x] 5 AutoSaveCoordinator
- [x] 6 DI (AddPreviewCloneVersioning decorates IDocumentPersistenceService)
- [x] 7 Tests: 61 pass (store 20, identity 11, tracker 8, decorator 6, restore 4, autosave 10, DI 2), 3 runs stable
- [x] 8 Final review vs M3-DESIGN §8 (engine side complete; App composes Export before Versioning, so the decorator applies)
Next: nothing in this area; App team wires Revert To / Version History / Auto-Save UI to VersionTracker.FindMarkedVersionAsync, VersionRestoreService, IAutoSaveCoordinator.

Decisions:
- File.Replace (Export atomic save) CHANGES the NTFS file id -> tracker records target identity before save and calls
  IVersionChainRebinder.RebindIdentityAsync after save/restore so our own saves continue the chain.
- Single mark per row; SkipIfUnchanged re-marks newest if its mark is None/same, else inserts a row sharing the blob.
Gotchas: UnifiedCommandStack has Clear() (no ClearHistory). PruneAsync(policy, ct) is a DIM: on the class call
PruneAsync(policy, [], ct). Test fixtures must be UTF-8 without BOM (sizes/hashes). VersionTracker is IAsyncDisposable
only -> DI tests use `await using` provider. Tests: dotnet test ... --no-build; details via bin/Debug/*/PreviewClone.Versioning.Tests.exe -class X.
