# M3 Vault (key: vault) — handoff checklist

Owned: src/PreviewClone.Vault/**, tests/PreviewClone.Vault.Tests/**.

- [x] 1 Infrastructure: Security/Dpapi (LibraryImport crypt32), Storage/AtomicFile + FileLock, VaultStorageOptions, JSON DTOs
- [x] 2 PersonalInfoStore (DPAPI JSON, %AppData%\PreviewClone\PersonalInfo\profile.bin)
- [x] 3 SignatureVault local (vault.bin DPAPI, tombstones, Changed, corrupt -> backup + empty)
- [x] 4 Sync: SyncFileFormat (AES-256-GCM header), SyncKeyStore (DPAPI cached master key + salt), VaultMerger (3-way via syncBase)
- [x] 5 Capture pipeline (Capture/*) + SignatureCapture
- [x] 6 DI registration
- [x] 7 Tests (vault, sync, personal info, pipeline accuracy, stroke path)

Next step: DONE (items 1-7). 2026-12-08: Vault + Vault.Tests build clean (0 warnings); 41/41 tests pass, 0 skipped (~14 s).
Pipeline accuracy on the synthetic perspective photo: IoU 0.892, skew 3.96 deg (true 4), relative baseline 0.6426 vs 0.6429.
Design decisions:
- Sync file header (60 B, AAD): "PCSIGVLT" | u16 ver=1 | u8 kdf=1 | u8 0 | u32 iterations | salt16 | nonce12 | keyCheck16; then ciphertext; tag16 at end.
  master = PBKDF2-SHA256(pass, salt, 600000); encKey/checkKey = HKDF-Expand(master, info). Salt reused per sync file, nonce random per write.
- 3-way merge: local doc keeps syncBase (id -> entry hash at last sync). Delete-vs-edit keeps the edit; live-live conflict = LWW,
  loser kept as copy (deterministic id from loser hash) when geometry differs.
Gotchas:
- Tests needing internals: InternalsVisibleTo exists; DPAPI entropies are internal static fields (SignatureVault.VaultEntropy/SyncKeyEntropy, PersonalInfoStore.Entropy).
- Inner loop: build Vault first, then tests (BuildProjectReferences=false uses the old Vault dll otherwise).
- Contour tracing follows pixel edges (corner lattice, 2x2 Moore neighbourhood decides turns) = exact areas, outer CW/holes CCW on screen.
- Deskew is applied to the vector outlines (no second resampling); BaselineY diag is in deskewed rectified pixels.
- Aspect ratio of the rectified paper uses Zhang-He pinhole estimate (principal point = image centre), side-ratio fallback.
- Test fixtures: TestSupport/PhotoRenderer (pinhole camera homography, uneven light, specks, noise) + SyntheticSignature + OutlineRaster (IoU).
