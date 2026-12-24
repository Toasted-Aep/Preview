# M2 integrate — handoff

Owns whole repo (integration). M1 integrate notes: docs/progress/integrate.md.

## Items
- [x] 1 Core: GlassScene.AccentColor (nullable; renderer prefers it over GlassAccentColor), ICanvasRenderer.PollGlassLuminance DIM, ExportHdrSupport + DocumentSaveResult moved to Core (IExportService.GetHdrSupport, IDocumentPersistenceService.SaveDocumentAsync/SaveDocumentAsAsync DIMs), PhotoMask docs. Skipped: PixelRows public (optional). No VersionOverride exist. No layer failed. Docs synced (ARCH §7, M2-DESIGN §1).
- [x] 2 Wiring: Imaging TryAdds CpuImageAdjustmentProcessor, Rendering swaps GPU; App drops D3D12CanvasRenderer/DocumentPersistenceService casts (CanvasHost.WithAccent, DocumentService via interface); Export sheet HDR row (GetHdrSupport).
- [x] 3 Final clean pass (after all edits): rm bin/obj src+tests, restore, build slnx -> 1st pass CS2012 (Core obj dll lock, Defender), retry after 15 s -> 0 err / 0 warn; test slnx 1051 total: Core 627, Imaging 112+1 skip (HEIC encode), Overlay 87, Rendering 79, Pdf 72, Export 50, Metadata 23 - all pass; ARM64 App build 0/0; smoke launch clean log.
- [x] 4 Samples: tools/PreviewClone.SampleGen/M2Samples.cs -> artifacts/samples/m2-{dark-reference.pdf,glass-long.pdf,photo.jpg,ultrahdr.jpg}; self-verified (page2 regions ContinuousTone+Bilevel, Ultra HDR peak 8). Run: dotnet run --project tools/PreviewClone.SampleGen -- artifacts/samples
- [x] 5 Screenshots: m2-pdf-dark-appearance-{on,on-diagram,on-images,off-diagram,off-images}, m2-glass-{light,dark}-intensity-{low,high}, m2-glass-transparency-off-{light,dark}, m2-adjust-color-photo-{dark,light-edited}, m2-ultrahdr-open-dark. Fixes: dark-theme scroll-edge band too weak (white title over white page) -> Glass.hlsl band tint 0.85 dark/0.5 light, full over 70% of row; luminance now includes the band (icons were light on light capsules). New App switches --glass-intensity <0..1>, --no-transparency (GlassPolicyMonitor overrides).
- [x] 6 Redaction E2E via app automation (Capture-App --tool=RedactionSelection, focusing click then drag over the account number on page 3, ^s, artifacts/m2/integrate/Confirm-Redaction.ps1 invokes 'Redact and Save'): 19 glyphs removed, verified=True, reloaded. SampleGen --verify-redaction (PdfRawInspector via InternalsVisibleTo) -> artifacts/m2/integrate/redaction-verify.txt REDACTION VERIFIED (positive control on original: FOUND).
- [x] 7 HDR telemetry: artifacts/m2/integrate/Hdr-Telemetry.ps1 (own WinForms focus target + Alt-tap SetForegroundWindow) -> hdr-telemetry.log. Fixes: gate missed foreground when window launched inactive then clicked (only WM_NCACTIVATE arrives) -> handle WM_NCACTIVATE + reconcile with GetForegroundWindow; Window.Activated always applied; Inspector deactivation reconciles; telemetry logs content-peak changes. SDR display only (DISPLAY1 HDR=False, max headroom 1.00).

## Next step
All items done. Remaining issues: see orchestrator report (no HDR monitor; dark-appearance diagram fills follow the binding OKLCH inversion so they differ from the macOS reference; Screen blend for dark highlights still source-over; Export of staged redactions not scrubbed).

## Gotchas
- Capture-App drags: --tool=... opens the Markup row and shifts content ~88 px down; add a focusing click first ("0.95,0.9,0.95,0.9;<drag>") or the press is the activation click and the drag is lost.
- powershell -File: $PSScriptRoot is empty inside param defaults here; compute paths in the body.
- python heredoc replacements with Windows paths: use raw strings (backslash-b / backslash-n escapes corrupted a .ps1 once).
- Background-launched app window is active-but-not-foreground; a click then sends only WM_NCACTIVATE.
