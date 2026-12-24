# M2 export-overlay progress (key: export-overlay)

Owns src/PreviewClone.Export/**, tests/PreviewClone.Export.Tests/**, src/PreviewClone.Overlay/**, tests/PreviewClone.Overlay.Tests/**.

## Items
- [x] Export: redaction save flow (staged -> IPdfRedactionService.ApplyAsync -> Sanitize save -> reload/clear-undo result)
- [x] Export: bake ImageDocState.Adjustments (+gain map) via IImageAdjustmentProcessor on save/export
- [x] Export: JPEG gain-map lossless re-mux via ImageEncodeOptions.GainMap; edited gain-map rule documented
- [x] Export: HDR markup linearisation (Rgba16Float/32Float)
- [x] Export: format preserves-HDR flag for dialog
- [x] Overlay: OverlayRenderContext.IsDarkAppearance + dark-aware highlight primitive
- [x] Overlay: Redaction Selection (quads -> StagedRedactionItems, one undo step) + per-page RedactionRect enumeration
- [x] Overlay: Loupe / Markup pill glass capsule geometry
- [x] Export tests: M2SaveExportTests (16) + carrier includeXmp test -> Export.Tests 50/50 pass
- [x] Overlay tests: M2OverlayTests (9) -> Overlay.Tests 87/87 pass

Export built clean. New: ExportHdrSupport, HdrExportPolicy, DocumentSaveResult,
DocumentPersistenceService.SaveDocumentAsync/SaveDocumentAsAsync/ReloadAfterRedaction/HasStagedRedactions,
ExportService.GetHdrSupport/CanFormatStoreHdr, Internal/ImageRenditionBuilder, LinearMarkupCompositor, StagedRedactionCollector.

Overlay built clean: Geometry/DarkAwareHighlight, OverlayBlendHint.Screen, OverlayRenderContext.IsDarkAppearance/ForPdfPage(page,dark),
Interaction/RedactionSelection (+TextSelectionQuads), OverlaySceneGraph.GetStagedRedactions(page)/GetStagedRedactionsByPage, Geometry/OverlayGlassGeometry.

## Next step
All assigned items done (2026-12-07). App wiring belongs to the App engineer: ForPdfPage(page, isDark) in
Win2DOverlayPresenter.GetRenderContext, Screen blend in ToColor/FillGeometry, RedactionSelection.CreateCommand from the
text layer (GetTextRectsAsync), OverlayGlassGeometry capsules into GlassScene, ExportService.GetHdrSupport in the Export sheet.
Known gap: PDF->PDF / PDF->image Export still writes staged redactions as /Redact annots (not scrubbed; only Save scrubs).

## Gotchas
- App calls IDocumentPersistenceService.SaveAsync (interface returns Task) -> service reloads itself after a redaction save (ReloadAfterRedaction=true).
- Ultra HDR save: ImageMetadataCarrier.Carry(..., includeXmp:false) so the encoder's hdrgm XMP survives.
