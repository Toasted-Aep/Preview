# M3 docs (Overlay + Export + Metadata + Imaging) - handoff checklist

Owned: src/PreviewClone.{Overlay,Export,Metadata,Imaging}/**, tests/PreviewClone.{Overlay,Export,Metadata,Imaging}.Tests/**.

## Items
- [done, tested] Overlay: Model/SignatureItem (contours in doc space, KeepsAspectRatio, Create/FitRect/RectAt), Model/FormTextItem (auto size, comb), OverlayOutline/GeometryBuilder (CreateSignature, CreateFormText), BezierContourJsonConverter
- [done, tested] Overlay: OverlayCommands.PlaceSignature/FillFormField(s)/SetInkColor, SetText(FormText), Interaction/SignaturePlacement, converter ToSignatureRecord/ToFormTextRecord + FromRecord (M3OverlayTests 15; Overlay.Tests 102/102)
- [done, tested] Export: burn-in of SignatureItem/FormTextItem = App Win2DOverlayRasterizer via OverlayGeometryBuilder.BuildPage (test uses CPU GeometryBurnInRasterizer); PDF export uses document.Overlay.ToAnnotationRecords() like Save (Export.Tests now references Overlay)
- [done, tested] Export: ExportService(textLayers: ITextLayerProvider?) EmbedRecognizedText -> PdfSaveOptions.InvisibleText (Internal/RecognizedTextPlanner: Ocr+PdfPagePoints only, Renumber for subset via private temp copy opened by engine); redactions -> not embedded + note; no provider -> note
- [done, tested] Export: DocumentPersistenceService(metadata: IMetadataService?) PersistAltTextAsync after image save (skip gain map, NotSupported logged)
- [done, tested] Imaging: Commands/RemoveBackgroundCommand + ImageEditService.CreateRemoveBackground(doc, mask, frame, convertToPngIfRequired) / CreateRemoveBackgroundAsync(doc, IVisionService, ...) (snapshot now carries IsHdrContent/PeakHeadroom)
- [done, tested] Imaging: Subject/SubjectCutout (ApplyMask, CreateCutout, CopySubjectAsync, CreateClipboardDataAsync -> SubjectClipboardData PNG + CF_DIB opaque + CF_DIBV5 alpha) (M3SubjectTests 7; Imaging.Tests 121 pass/1 skip)
- [done, tested] Metadata: XmpAltText + SetAltTextEdit(alt, UpdateDescription, UpdateExifDescription) resolved by MetadataService.CreateAltTextEdit (mirror only empty/equal desc); WIC query /xmp/{wstr=ns}:AltTextAccessibility works (JPEG/TIFF), PNG via XmpEditor; parser snapshot.XmpAltText; General tab Alt Text field (Accessibility group). HEIC refused (lossy). M3AltTextTests 9; Metadata.Tests 32/32
- [done] Tests: M3OverlayTests 15, M3SubjectTests+RemoveBackground 7, M3AltTextTests 9, M3ExportTests 11 (Export.Tests 82/82, Metadata.Tests 32/32)

## Next step
All items done. Final verification 2026-12-13: 8 owned projects build 0 warn/0 err; Overlay 102, Imaging 121+1 skip, Metadata 32, Export 82 pass.
Known gaps: Mixed text layers not embedded (needs per-line source in Core TextLayer); redaction exports skip embedding (note); image->PDF export does not embed OCR; HEIC/gain-map saves do not get alt text.

## Gotchas
- Bash-tool python heredoc turns '\n' inside strings into a real newline: never emit C# escape sequences via python; use Edit.
- Overlay items for PDFs are y-up PDF points; SignatureItem stores contours already in doc space (no axis knowledge needed later).
- FormText writes explicit FontSize = EffectiveFontSize to PDF; FromRecord treats size == auto size as auto (null).
- Burn-in of images = App Win2DOverlayRasterizer drawing OverlayGeometryBuilder primitives (no Export change needed).
- WIC XMP query by namespace URI works: "/xmp/{wstr=http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/}:AltTextAccessibility" (JPEG + TIFF /ifd/xmp).
- Export.Tests references PreviewClone.Overlay (restore with -p:RestoreRecursive=false after csproj edits).
