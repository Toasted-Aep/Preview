# Fix progress (layer key: fix)

Started from integrate end state (no earlier fixer edits found).

## Checklist
- [x] R3 ReadLinks UAF: NativeDocument.PinPage + TrimCache skips pinned; test GetLinks_WithMoreTargetsThanThePageCache
- [x] R1 ReplaceMarkupAnnotations is differential (AnnotationRecordMatcher), ids via /NM GUID or stamped /PreviewCloneId; tests AnnotationPreservationTests. R8 part: Redact written outline-only + /Subj note
- [x] R2 App/Services/OverlayFollow.cs (OverlayPageTracking.Attach/Sync, OverlayFollowCommand/Action) wraps Find/Crop/Resize/Reorder/InsertFile/InsertBlank; insert-file imports inserted pages annots; presenter uses Attach (R17)
- [x] R5/R18 DeletePagesAction -> PdfDeletePagesCommand (snapshot, no temp file)
- [x] R4 PdfRenderFlags.HideOverlayMarkup (Core) + CanvasDisplayFlags; NativeDocument.Render hides managed non-stamp annots; Overlay builder no longer paints PreservedAnnotationItem; tile hash = geometry+handle Revision+smooth+index (R15); G10 smooth pref wired (CanvasHost)
- [x] R6 Core AdjustSizeCalculator.ScaleLikeReference; CreateResize(result,resample,refW,refH)
- [x] R7 Core ImagePixelTransforms (Rotate/Flip/Crop/Resize) used by OverlayFollowAction; R16 crop geometry fixed. App builds.
- [x] R8 Sheets.ConfirmStagedRedactionsAsync before Save (ShellViewModel.SaveAsync, also close-save) and Export; staged marks written outline-only
- [x] R9 Export/IO/ImageMetadataCarrier (JPEG APP1/APP13, PNG eXIf/iTXt/tEXt/zTXt, Orientation->1) used in DocumentPersistenceService.WriteImageAsync; R11 (returns format/alpha, assigned on caller ctx); R12 ExportFiles.Commit flush+File.Replace; tests ImageMetadataCarrierTests
- [x] R10 Canvas.hlsl PSPresent clamps to MaxPresentHeadroom=1 (premultiplied); R14 ImageFramesCommand Task.Run
- [x] minors: R11 R12 R13 (MainWindow.RunGuarded) R14 R15 R16 R17 R18 done; R19 (lazy annots at open) deferred
- [x] G4 search hits drawn (presenter SetSearchHits via ICanvasNavigator; sidebar filtering NOT done); G7 Delete on image region selection -> ImageEditService erase w/ guardrail sheet (Convert+Erase CompositeCommand); G10 done
- [x] G12 MenuFlyoutItemMargin 4,1,4,1 + padding 11,2,11,2; View menu leading icons (Icon<T> helper, hex code points); overflow capsule KEPT (VISUAL-SPEC s5 requires it)
- [x] G13 + smoke: final-empty/pdf-light/pdf-dark/images, final-pdf-dark-viewmenu (icons, ~24-26 DIP rows), smoke-jpg/png/gif recaptured, final-image-markup-rotated (rect follows Rotate Right); ARM64 App build OK; all logs clean
- [x] clean build/test/arm64/smoke + screenshots
- [x] MILESTONES rewritten with status+notes; ARCHITECTURE 4.2/4.5 + new section 7; README unchanged (commands same)

## Verification
- clean build slnx: 1st pass CS2012 (VBCSCompiler lock, known), 2nd pass 0 err 0 warn; test slnx 832 passed 1 skipped (HEIC)

## Next step
Done. Deferred: R19 lazy annotation load at open; G4 sidebar hit filtering; multi-frame markup (frame 0 only); HDR markup linearisation; metadata carry for Export and non-JPEG/PNG containers.

## Gotchas
- Do NOT run python via heredoc in Bash (python launches an interactive REPL and hangs); use Edit tool.
- GNU sed replacement treats \u as case conversion: never write C# \u escapes via sed.
