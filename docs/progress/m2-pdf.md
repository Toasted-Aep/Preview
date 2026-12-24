# M2 PDF engine (key: pdf) - handoff checklist

Owned: src/PreviewClone.Pdf/**, tests/PreviewClone.Pdf.Tests/**. M1 notes: docs/progress/pdf.md (build/test gotchas).

## Items
- [done] PDFium M2 bindings in Interop/PdfiumNative.cs + explicit M2 export test (RedactionGeometryTests)
- [done, tested] Syntax/: PdfLexer, PdfFileReader (xref table/stream/hybrid/ObjStm/recovery), PdfWriter, PdfSanitizer (GC rewrite), PdfRawInspector (raw verifier), PdfContentParser - wired into PdfiumStructureEditor.SaveAsync (Sanitize => PDFium full save -> PdfSanitizer.Rewrite)
- [done, tested] GetImageRegionsAsync (Engine/NativeDocument.Images.cs + handle cache) (form XObject recursion, rotated quads, <=64x64 sample, classifier, cache by revision)
- [done, tested] Redaction/: PdfiumRedactionService, PageRedactor, PageSnapshot (GenerateContent+import page copy), TextShowReader (char codes from content), RedactionGeometry; Engine/NativeDocument.Redaction.cs
- [done] DI registration (AddPreviewClonePdf)
- [done] Tests: RedactionTextTests, RedactionGraphicsTests, ImageRegionTests, SanitizerTests, RedactionGeometryTests (+ TestSupport/RedactionPdfs.cs, RedactionTestHelpers.cs). 72/72 pass (38 M1 + new).

## Next step
None - all M2 PDF items done and verified (Pdf build 0 warnings; 72/72 tests via test exe and dotnet test).
Integration contract for the App: IPdfRedactionService.ApplyAsync(handle, rects, new RedactionOptions { PageOrder = pdfState page ids })
-> IPdfStructureEditor.SaveAsync(handle, path, new PdfSaveOptions { Sanitize = true }) -> reload from disk, clear undo.
GetImageRegionsAsync: quads in PDF user space (unrotated), cache keyed by page index + handle Revision (any mutation clears it).
Known limits: rebuilt text loses its original clip path; zeroing a masked image drops its SMask (warning); shading/pattern
fills crossing a redaction are painted over + warning (Verified=false); widget values stored in a parent field -> warning.

## Gotchas
- Experiment (deleted): FPDFPage_GenerateContent keeps TJ kerning but DROPS Tc/Tw (char/word
  spacing) for every object in a dirty stream -> verify positions after regeneration and rebuild shifted text objects.
- FPDFFormObj_RemoveObject writes the form's regenerated content to a bogus /Contents key on the form dict; the form stream itself
  keeps the old content. So: hoist all children to the page, then remove the form object from the page (PDFium prunes unused
  resource names on GenerateContent - it removed the form's /Font F1).
- FPDFPage_InsertObjectAtIndex in the MIDDLE of the list inherits the neighbour's content stream (z-order kept); at the end
  (== count) it acts like append -> new stream painted last. So insert replacements BEFORE the original, then remove it.
- PDFium renames resources on regeneration (F1 -> FXF1) and writes text as hex strings: `[<48656C> -500 <6C6F>] TJ`.
- A cut path keeps all pieces in ONE path object (no anti-aliasing seams), so its bounds still span the redaction: verify with
  PageRedactor.PathIntersects (geometry), never with bounds.
- Probe: this PDFium build's full save (FPDF_SaveAsCopy NO_INCREMENTAL) already omitted orphaned/unreferenced objects in every
  case tried (redaction orphans, original orphans, superseded revisions). PdfSanitizer is still applied for Sanitize (guarantee
  independent of PDFium internals; object streams; idempotence asserted in tests).
