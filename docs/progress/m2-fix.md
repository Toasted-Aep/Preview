# M2 fix (final fixer) - handoff

Owns whole repo. Findings R1-R8, D1 + gaps G1-G7 from the M2 review.

## Plan (decided)
- R1/R2: PageRedactor marks every removed annot dict (`/PreviewCloneRedacted`), strips /AP (FPDFAnnot_SetAP NORMAL null)
  and blanks V/DV/Contents/RC/TU/T before FPDFPage_RemoveAnnot. PdfSanitizer: marked objects = deleted; prune field
  parents whose /Kids are all deleted; filtered copy of every object drops refs to deleted objs from arrays, OBJR dicts
  pointing at them, /Nums & /Names pairs, dict values -> removed.
- R3: NativeDocument.RedactedText (removed glyph runs) -> sanitizer scrubs matching text strings (outline /Title, /Info,
  StructElem /Alt /ActualText, annot /Contents ...) + XMP (/Type /Metadata stream dropped if it matches) + drops /Thumb.
- R8+R6: new IPdfRedactionService.RedactToFileAsync (Core) = clone live doc (SaveToArray+Load w/ password) -> redact copy
  -> sanitize -> write. Export WritePdfAsync uses it; live doc never scrubbed. IPdfDocumentHandle.OpenPassword (DIM)
  used by RevertFromEngineAsync.
- R4: detect inline images = image objs missing from a PageSnapshot (GenerateContent drops BI images); convert to XObject.
- R5: stencil (bpp1, colorspace 0) -> BGRA with fill colour + alpha, then zero -> SetBitmap.
- R7: clamp HdrCapacityMax / GainMapMax in parsing + peak in ImageCodecRegistry.

## Items
- [x] R1 widget /AP survives via /AcroForm /Fields (critical)
- [x] R2 removed annots survive via StructTree OBJR / ParentTree / IRT / Popup (critical)
- [x] R3 outline / Info / XMP / Thumb leak
- [x] R4 inline images dropped by GenerateContent
- [x] R5 stencil ImageMask zeroed -> opaque RGB
- [x] R6 password dropped on reload after redaction save
- [x] R7 absurd HdrCapacityMax -> open fails
- [x] R8 failed redaction save leaves live doc scrubbed
- [x] D1 MILESTONES.md M2 rows
- [x] Clean build + test + ARM64 + screenshots m2-final-*

## Next step
All items done (final clean pass 2026-12-07: build 0/0 after 1 CS2012 retry, tests 1064+1 skip, ARM64 0/0, smoke clean).
Deferred (owner decisions / hardware): Export of staged redactions, third Dark Appearance bucket, screen-blend highlights, HDR monitor checks.

## Gotchas
- Many .cs files are CRLF although `file` says ASCII; perl patterns with 
 fail. Normalize with sed s/$// first. PageRedactor.cs was CRLF (now LF) - optional restore.
- Never pipe into python3 (Store stub hangs) and never `cat >> /dev/null` (waits on stdin).
- PDFium: SetBitmap(BGRA) writes RGB + /SMask; inline images are dropped by GenerateContent even after in-place SetBitmap (need NewImageObj); stencil fill colour survives GenerateContent; GetBitmap(stencil) = Gray, 255 = painted.
- Done so far (built, Pdf 72/72, Export 52/52 pass): sanitizer marker+prune+scrub, PageRedactor scrub/mark, inline+stencil, RedactToFileAsync, Export uses it, OpenPassword. NEXT: Pdf acceptance tests for R1-R5 + RedactToFileAsync, then R7.
- Session 2: Pdf 81/81. Fixed: removed-text runs now split on advance-box gaps (tight boxes split "4111-2222" into
  "4 1 1 1 -2222"); inline images found by parsing stored content in step with PDFium's object tree BEFORE HoistForms
  (unmodified streams are not regenerated, so a regenerated snapshot could not tell inline images apart); converted after
  hoisting; CheckImagesKept warns if an image is lost; sanitizer scrubs a direct trailer /Info dictionary.
- R7 done: GainMapChannel/GainMapMetadata reject |log2| > 16 (MaxLog2Boost/MaxLog2Headroom) -> parsers fall back to SDR; ImageEngine.ClampHeadroom used by engine + registry. Core 627, Imaging 114+1skip. App revert uses persistence.RevertAsync -> OpenPassword (ok).
- G2 confirmed+fixed: hoisted form children lost their clip (form-space clip incl. /BBox) -> everything clipped away; Hoist now calls FPDFPageObj_TransformClipPath. Test ExpandedForm_KeepsItsClipPathAndBBoxClipOnThePage. Pdf 82/82.
- Clean pass 1 (after R7/G2): rm bin/obj, restore, build slnx 0 err/0 warn (attempt 2; attempt 1 = transient lock),
  test slnx 1065 total: Core 627, Imaging 114+1 skip, Overlay 87, Rendering 79, Pdf 82, Export 52, Metadata 23.
  Docs: ARCH section 7 fix-step additions, M2-DESIGN section 1 + 4 "as implemented". NEXT: ARM64, screenshots, MILESTONES.
- G7 fixed: sidebar image thumbnails apply the committed Adjust Color stack (CPU processor on the reduced thumbnail). Screenshots m2-final-{pdf-dark-appearance-dark(,-images),glass-light,glass-dark,adjust-color-dark}.png taken + read (one dark glass shot showed the Alt menu bar + page 2: one-off, re-shot clean).
- Redaction Selection fix (App Win2DOverlayPresenter.FindTextQuadsAsync): GetTextRectsAsync returns LINE rects, so the
  old per-"char" coverage filter selected nothing for partial-line drags -> thin drag rect staged (glyphs removed, thin bar
  painted). Now char-index range (corner, then mid-line probes) trimmed of whitespace/barely-covered ends; per-char probe
  fallback. UI E2E (scroll 2400, drag 0.610,0.464->0.731,0.470 on m2-dark-reference copy, ^s, Confirm-Redaction.ps1):
  21 glyphs, verified, full-height box; SampleGen --verify-redaction -> artifacts/m2/fix/redaction-verify.txt VERIFIED.
- NEXT: MILESTONES rows, final clean build/test/ARM64.
