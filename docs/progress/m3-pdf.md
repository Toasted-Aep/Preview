# M3 PDF engine (key: pdf) - handoff checklist

Owned: src/PreviewClone.Pdf/**, tests/PreviewClone.Pdf.Tests/**. Earlier notes: docs/progress/pdf.md, m2-pdf.md (gotchas).

## Items
- [done] Experiments (tests/PreviewClone.Pdf.Tests/ZzExperimentTests.cs = scratch, DELETE before finishing)
- [done, tested] Forms/PdfiumFormFieldService + Engine/NativeDocument.Forms.cs (FORM_ APIs) + Forms/ManagedFormEdits (radio off, inherited MaxLen)
- [done] Syntax/PdfIncrementalUpdate + handle EditFileAsync/EditFileOnWorker/ReadFileAsync (save incr -> patch -> reload)
- [done, tested] Stamp vector /AP (Engine/AppearanceStreams + NativeDocument.Annotations) + read back; canvas hides signature stamps
- [done, tested] FreeText generated AP (comb per cell) + Engine/AppearanceFontPatch (/Resources via file edit in WriteAnnotationsAsync)
- [done, tested] Editing/PdfiumImageObjectEditor (managed in-place XObject + /SMask; Syntax/PdfFileStructure placements by content order)
- [done, tested] Editing/PdfiumAltTextService (ParentTree/tree walk/RoleMap in PdfFileStructure.FindFigure)
- [done, tested] InvisibleText: NativeDocument.InvisibleText.cs + SaveAsync copy path (WinAnsi words only)
- [done] DI registration
- [done] Tests: M3FormFieldTests, M3AnnotationTests, M3ImageObjectTests, M3AltTextAndOcrTextTests, M3InfrastructureTests (30 new; full suite 130/130 via test exe). ZzExperimentTests deleted.

- [done, tested] Polish: editable combo custom text (M3FormFieldTests), encrypted incremental-update refusal (M3InfrastructureTests).
- [done, tested] Invisible text outside WinAnsi (Turkish/Greek/CJK): Engine/InvisibleTextPatch (managed incremental update after the
  PDFium copy save: q-stream + appended BT 3 Tr stream, Type1 Helvetica fonts PCOcrN with /Differences uniXXXX + /Widths + /ToUnicode,
  254 codes/font). Encrypted -> logged + skipped. Full suite 135/135 (dotnet test).

## Next step
DONE. Final report only.

## Gotchas
- Verified: FORM_SetFocusedAnnot+SelectAll+ReplaceSelection+ForceToKillFocus sets text and regenerates /AP (MaxLen truncates,
  comb per-cell Td); FORM_OnChar(' ') toggles check/radio; FORM_SetIndexSelected for combo/list. No NeedAppearances written.
- FPDF_RenderPageBitmap(FPDF_ANNOT) skips widgets when a form env exists: render with FormFields (FFLDraw) to see values.
- FsRectF ctor order is (left, top=max y, right, bottom=min y); inverted rect -> FPDFAnnot_SetAP returns 0.
- PDFium auto-generates a FreeText AP (DA+Contents) WITH a 1pt frame (ignores /Border 0) -> write own AP.
- AP without /Resources renders in PDFium via stock Helvetica fallback.
- FPDFImageObj_SetBitmap does NOT persist without FPDFPage_GenerateContent (new stream object; content must be regenerated)
  -> image replacement done as managed in-place XObject rewrite instead (avoids Tc/Tw loss on regenerated streams).
- Appending text objects (InsertObject at end) + GenerateContent writes a NEW content stream; original stream untouched.
- PDFium save Flate-compresses previously unfiltered streams.
- Combo custom text / clearing: CFFL_ComboBox only saves text when the list selection is -1 -> SelectAll + FORM_OnChar('')
  before ReplaceSelection; non-editable combo is made editable (FPDFAnnot_SetFormFieldFlags) for the clear only.
- Radio previous value = FromText(group export, "" = none); radio Off via ManagedFormEdits (file edit + reload).
- python heredoc on Windows writes CRLF; files in this project are mixed CRLF/LF -> use Edit tool or newline='' handling.
