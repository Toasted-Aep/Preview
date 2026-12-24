# M3 fix — handoff (key: fix)

Owns whole repo. Started from m3-integrate end state (no earlier m3-fix edits found).

## Checklist (critical/important first)
- [x] SEC-1/RS-1 IVersionTracker.PurgeHistoryAsync (Core); VersioningPersistenceService skips pre-save + purges on redacting save; export with password/redaction over open file purges (ShellViewModel.PurgeHistoryAfterProtectedExportAsync); sheet text; tests RedactAndSave_*
- [x] SEC-2 OnnxModelSession leases (TryAcquire/ReleaseLease, Dispose retires, Replacement for CPU fallback); test Unload_DuringARun_*
- [x] SEC-3 VersionRestoreService.KeepCurrentStateAsync (store direct, throws IOException); test Restore_WhenTheCurrentStateCannotBeKept_*; also SEC-7 blob files deleted after commit (DeleteUnreferencedBlobFiles)
- [x] SEC-4 PdfFormFieldInfo.IsHidden (annot flags 1|2|32) + AcceptsAutoFill (Core); FormFillingController skips hidden in Tab order, AutoFill uses AcceptsAutoFill + IsMostlyOnPage; Pdf test CraftedForm_*
- [x] SEC-5 RetentionCandidate.FileMissing (unpinned newest), 2nd store-wide cap pass over pinned-unprotected; IVersionStore.DeleteAllAsync + IVersionTracker.DeleteAllHistoryAsync; Settings card Versions/SettingsWindow.Versions.cs; tests NewestVersion_OfAChainWhoseFileIsGone*, TotalCap_HoldsEven*, Prune_LetsTheHistoryOfADeletedFile*
- [x] RS-2 App/Ai/RedactionTextFilter (+ Core OcrGeometry.RemoveWordsIn, test RemoveWordsIn_*): LiveText layers, OcrSearch, Summarize input, Copy Subject BlackOut
- [x] RS-3 Done enabled after a stroke (OnPadReleased), PrimaryButtonClick runs FinishDrawing; key-finish ignores TextBox/buttons
- [x] RS-4 AutoFillKeywords.Qualifiers (8 langs) + QualifiedCap 0.45 in ScorePhrase; tests Suggest_NeverFills*, Qualifiers_InsideTheMatchedPhrase*
- [x] already done by predecessor: SEC-6 SEC-7 SEC-8 SEC-10 RS-10 RS-12
- [x] RS-5 DataDetector.IsUnlikelyPhone (thousands, 1-digit groups, label tokens 8 langs); RS-6 TextLayerProvider _ocrGeneration + LiveText restart; RS-8 FlatFormDetector.OrderInRows; SEC-9 LiveTextController.TryIndex (thread pool). Core 818 / Vision 62 / Versioning 65 pass
- [x] RS-9 chip Alt+Down (FormFillingController.AcceptSuggestion) + focusable corner handles (ContentControl, arrows, KeyUp re-trace); RS-7 GrabCutSegmenter.RelaxForeignBorderSegments (kNN segment colour), test SubjectCutOffByTheBottomEdge; verify-removebg PASS IoU 0.881 (artifacts/m3/fix)
- [x] App: --sign capture-pen-pending (DrawStrokes finish:false) + log "A new signature was saved"; --ai settings-versions; driver artifacts/m3/fix/Run-Final.ps1 (dot-sources integrate driver -Phase none)
- [-] DEFERRED SEC-11 (shared XObject) and RS-11 (sheet footer/segmented tabs/acrylic) - documented
- [x] clean build (rm bin/obj, restore, 0/0) + incremental after App edits 0/0; full tests 1540 pass + 1 skip; ARM64 App 0/0, one onnxruntime.dll per RID
- [x] Run-Final.ps1: 9 m3-final-*.png shot and reviewed (livetext-selection, consent-sheet [Not now default], removebg, forms-autofill, sign-sheet [Done enabled with pending strokes] + sign-placed, versions-browser [seconds], ai-settings, settings-versions); Models folder empty
- [x] MILESTONES rows, M3-DESIGN §8, ARCHITECTURE "Fix-step notes" updated (adjust screenshot names if a scene fails)

## Next step
DONE. Only the structured report remains. Deferred: SEC-11, RS-11.

## Gotchas
- (from m2 fix) no python heredocs in Bash; GNU sed treats \u specially.
- PowerShell 5.1 reads BOM-less .ps1 as ANSI: prefix edit scripts with a UTF-8 BOM (scratchpad rephdr.ps1 + body); single quotes inside replacement strings must be doubled ('' ) or the string silently splits.
- SampleGen is not in the slnx: build it separately (needs its own restore after a clean).
