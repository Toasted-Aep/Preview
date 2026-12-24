# gaps-pdfsec (handoff note)

Assignment: 1 redaction of encrypted PDFs (decrypt, scrub, verify, re-encrypt with the same key), 2 separate text-box border
colour, 3 Remove Background on a shared PDF image object. Work/logs: artifacts/gaps/pdfsec/. State: DONE (2026-12-22).
Review fixes F1 (hostile files) and F3 (text Helvetica cannot show): DONE (2026-12-23), work in artifacts/gaps/fixpdf/.
Review round 2 (R2-2, R2-3, R2-6, R2-7, lost edit): DONE (2026-12-23), work in artifacts/gaps/fixsec/.

## Design (item 1)
- Syntax/PdfStandardSecurity.cs: key from the open password (user or owner), V1/2/4/5 R2-R6, decrypt/encrypt per object.
- PdfFileReader.Open(data, password) unlocks an encrypted file (strings/streams decrypted on load, object streams readable).
- RedactToFileAsync: SaveFileBase (incremental, original bytes) -> plain copy IN MEMORY -> PDFium redacts it -> PdfSanitizer
  scrubs and writes it encrypted with the same key, /Encrypt and /ID -> written bytes reopened, decrypted and searched.

## Design (review fixes)
- F1: Syntax/PdfWorkBudget.cs limits the work per operation (grows with the file) and carries the CancellationToken; the lexer,
  the filters, object loading, the content walks and the inspector spend from it. PdfFileReader.Encryption.cs reads only the
  handler's entries of /Encrypt and two strings of /ID; ReferenceInliner copies the original dictionary for writing back (cycle
  check, 10,000 values). A used-up budget throws NotSupportedException.
- F3: Engine/TextOutlines.cs (DirectWrite, Vortice.Direct2D1) draws what the standard Helvetica cannot show; the decision is
  AppearanceStreams.CanUseHelvetica. No font that has a character: no /AP. Latin output is pinned by hashes (OutlinedTextTests).

## Design (review round 2)
- R2-2: Syntax/PdfiumSaveCorrection.cs corrects the bytes PDFium saved (NativeDocument.Save/SaveToArray): metadata, /Crypt and
  /EFF streams and signatures' time stamps come from the source file, encrypted as it demands. Pages are extracted from and
  inserted out of a decrypted private copy.
- R2-3/R2-6: Syntax/XmlText.cs (XmlReader, no DTD) decides whether a packet is XML and gives its text; Redaction/TextFolding.cs
  is the one spelling both sides are compared in; RedactedTextMatcher.cs searches with a sorted pattern table and a work limit.
- R2-7: Redaction/DocumentScrubber.cs cleans (XMP, XFA, /RC, scripts, named destinations), Redaction/ResidueSearch.cs reads the
  written file back and names the places that still hold the text or could not be searched. Verified needs both lists empty.
- Hits by chance: font codes and binary data count only when a run says more bits than the file has places for it; in page
  content, fonts and character maps a number counts only inside a string.
- Lost edit: DocumentPersistenceService compares the undo stack before it replaces the document (HasLaterChanges);
  Export/Internal/PageOrderGuard.cs refuses a file that was redacted while pages moved (it hit the wrong page before).

## Checklist
- [x] R2-2 EncryptedSaveTests (76; 75 red on the old code), QPDF, and check/py/savecheck.py: 95 files, 0 problems
- [x] R2-3 RedactionSearchTests.HundredsOfEncryptedFiles (300 files, 600 packets) and check/py/many.py (300 files, 0 bad)
- [x] R2-6, R2-7 RedactionSearchTests, TextFoldingTests; noise sweep over 156 PDFs of the repository
- [x] lost edit RedactionSaveRaceTests (6, all red before)
- [x] F1 HostilePdfTests (time limit per file): encryption, object chains, overlapping streams, trees with cycles, nested forms,
      predictors, bombs, cancellation; reviewer's probe: redaction 0.1 s, the other open document still renders
- [x] F3 OutlinedTextTests: PDFium's rendering of the saved file against Direct2D's of the same text (13 texts as box and form
      value, comb cells, long text, encrypted, flattened, scrubbed); looked at in Windows.Data.Pdf as a second viewer
- [x] F3 also plain text boxes with characters outside WinAnsi (PDFium's own appearance left them out after a render and a save)
- [x] F3 canvas: a comb cell shows a whole character, not half a surrogate pair (OverlayGeometryBuilder)
- [x] item 1 security handler + reader + sanitizer + verification + tests (EncryptedRedactionTests, EncryptedPdfTests)
- [x] item 1 page-subset export / drag-out keeps the encryption (ExtractPagesAsync used to drop it); EncryptedPdfExportTests
- [x] item 1 follow-up: PdfIncrementalUpdate encrypts -> alt text, image replacement, OCR text, appearance fonts work
- [x] item 2 border colour (AnnotationRecord.BorderColor; ForeignMarkupColourTests, Overlay SerializationTests); also /DS text colour
      and boxes without /AP (PDFium's generated frame was read as the background)
- [x] item 3 shared image placement (Syntax/PdfContentDraws, Editing/PdfImagePlacementSplitter; SharedImagePlacementTests)
- [x] written-file search also decodes every string and name (PdfRawInspector.CollectObjectText; PdfRawInspectorTests)
- [x] App check: artifacts/gaps/pdfsec/Run-Redact.ps1, then probe `check` (QPDF, both passwords, 0 leaks); screenshots
      gaps-encrypted-redaction-light.png and gaps-foreign-textbox-border-light.png
- [x] docs (M2-DESIGN section 4, ARCHITECTURE "Gaps step", MILESTONES rows), CRLF, full solution build 0 warnings, tests
- [x] RealPdfExportRedactionTests: the leftover check no longer fails when another process exports at the same time

## Open (not done, by choice)
- Outlined text is not selectable in other viewers (they show and search /Contents); colour emoji are drawn in the text colour.
- Long form values of wide characters can be wider than the field and are cut off there (FormTextItem.GetAutoFontSize assumes an
  average Latin width); the canvas lets them overflow.
- Files whose key cannot be derived (public-key or third-party handler) stay "not verified", or are refused with object streams.
- Attachments are never changed. Text files are searched; docx, zip, pictures, PDF, rtf and mail are only named.
- A metadata packet that was saved twice by an earlier version is destroyed and stays lost.
- The alternate text of a redacted picture stays; names (spot colours, button states) with the text are reported, not changed.
- Encrypted PDFs over 2 GB cannot be saved (the correction needs the file in memory).
- Remove Background on a shared placement was tested through the engine, not clicked through in the App.

## Engine step (fixengine, 2026-12-23): text boxes, made-up appearances, PDFium that does not respond
Work and probes: artifacts/gaps/fixengine/ (handoff.md, probe/, hostile/, app/).
- R2-5 text boxes: a box is written with what the canvas shows (font as outlines or Helvetica, size, alignment, padding, text
  rotation, page rotation, own opacity of text, fill and border, dashes). Core AnnotationTextLayout + BorderDash; keys
  /PreviewCloneTextLayout and /PreviewCloneBorderDash; /DA has the real size, /DS is written too. Engine/TextBoxAppearance.cs draws
  it; opacities are ExtGState resources added by AppearanceFontPatch. A box without the keys (older files, other editors) opens as
  before and stays untouched until it is changed. Form text: the opacity of its fill was lost, fixed.
  Tests: Export.Tests TextBoxFidelityTests (34, PDFium against Direct2D; all fail on the state before).
- OTHER-1: annotations without /AP are noted when a page is loaded; what PDFium makes up for them (appearance, and the wider /Rect
  of an ink annotation) is taken away before a save (NativeDocument.GeneratedAppearances.cs, GeneratedAppearanceTests). On screen and
  when flattening, a foreign text box shows its non-Latin text with our outlines.
- CRASH in FPDF_LoadPage (Export tests): the last PdfiumWorker of one DI container ended the library (FPDF_DestroyLibrary) on its
  thread while the first worker of the next container was already using it. Reproduced in 3 of 3 runs of the old code; with one
  worker kept alive the same code does not crash. The app has one worker, so it was not affected. Now a thread takes the
  library only after the last one has left it (PdfiumLibrary.TryTake; Export.Tests PdfWorkerLifetimeTests).
- R2-4, before native code: HostileContent checks the field tree (100,000 steps; opened without its form, with a notice), files that
  have to be rebuilt from unterminated streams and code tables of fonts (2,000 ranges) (both refused with the reason).
- R2-4, watchdog: PdfiumHost looks every second. After 10 s without progress of one native call the app names the file and offers
  Stop; after 60 s (+1 s per 5 MB), or once a slow call took a quarter of the PC's memory, the file is given up.
  PDFium's state is global in its module, so nobody else may enter it while a call hangs. pdfium-spare.dll is a second
  copy of the same file with its own globals: the other documents go on there, changed ones from the state kept before foreign work.
  The lost thread is suspended while it is in PDFium's own code (Interop/StuckThread.cs), never terminated.
- Closing a window gives up a file that does not respond as soon as it is known; then the other documents are asked about and
  saved. App check (UI Automation, app/run.sh a1..a6): Stop, close with an unsaved rotation of another PDF (asked, saved), a form
  that is left alone, a refused file.

### Open after the engine step
- There is no separate process. A crash inside PDFium still ends the app. The file that hangs loses its unsaved changes. Its memory
  is free only after the app is closed. There is one spare copy: a second file that hangs makes PDFs unavailable until a restart.
- Not checked before native code (only the watchdog helps): files over 256 MB, fonts and drawing inside form XObjects.
- Changed documents over 512 MB cannot be moved to the spare copy with their changes.
- Slow, but not endless: redacting a page with a 40,000 x 40,000 one-bit image keeps the other PDFs waiting for about 28 s, a page
  with a very large number of text strings for about 17 s (measured with artifacts/gaps/fixengine/hostile).
- PDFium's key /PDFIUM_HasGeneratedAP can stay in an annotation without its appearance: PDFium has no function that removes a key.
- Text boxes an older version saved with PDFium's incomplete appearance are not repaired by opening them.
- Text boxes of other programs are shown on the canvas at 14 pt Segoe UI, whatever their /DA says (as before).
- Form text on a rotated page is drawn sideways, on the canvas and in the file.

## Gotchas
- PDFium's own copies: never load pdfium.dll twice under the same path for "a second library" (same module, same globals).
- The fake objects, code tables and field tree of the review are in artifacts/gaps/fixengine/hostile and in WatchdogTests.
- DirectWrite's font fallback takes quadratic time (20,000 Chinese characters: 9 s), so TextOutlines lays text out in pieces.
- TextRendererBase snaps baselines to whole units unless IsPixelSnappingDisabled says true; every GlyphRun.FontFace is a new
  COM reference that has to be disposed.
- PDFium's incremental save of an xref-stream file writes an xref stream WITHOUT /Type (PdfFileReader.IsCrossReferenceStream).
- PDFium garbles streams with their own /Crypt or /EFF filter and writes metadata in clear; never save around NativeDocument.
- PDFium's text API reports /ActualText instead of the glyphs of marked content, and only at the first object of the mark.
- qpdf ignores /EFF and "decrypts" the /Contents of time stamps, so it is no judge for those two.
- QPDF derives /O of a 64-bit RC4 file with a 128-bit key, so its owner-password check fails on that fixture only.
- PDFium generates an /AP ("/GS gs q ...", border as an even-odd filled frame) for a FreeText without one while loading a page.
- Build runner that waits for file locks: artifacts/gaps/pdfsec/b.sh <Pdf|Export|...>.
- Test runner: artifacts/gaps/pdfsec/t.sh <Pdf|Export|...> [-class "*Name"].
