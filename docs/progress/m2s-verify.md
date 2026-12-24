# m2s-verify — review + verification of M2-DESIGN §3 (bucket 3) and §4 (export scrubs)

Owner: whole repo (single engineer).

## State found (predecessor cut off ~16:44 without notes; changes present in tree)
- Core ExportResult.RedactionReport + HasRedactionWarnings applied (ExportOutcome types retired); App Sheets uses it.
- ExportFiles.CreatePrivateTempPath sweeps stale (>12 h) files; drag-out of thumbnails exports redacted via ExportService.
- Export.Tests references Pdf (RealPdfExportRedactionTests.cs, real PDFium); Pdf InternalsVisibleTo Export.Tests.
- NativeDocument.Fills: per-page budget (2000 fills / 200k pts, page falls back to two buckets), outline cap 20k.
- Tree builds 0/0 (after transient CS2012 reruns).

## Checklist
- [x] Read design §1/§3/§4 + both handoff notes
- [x] Adversarial review: export paths. Fixed: Print sent the saved (unredacted) file to the shell print verb (may be
      print-to-PDF) -> ShellViewModel.PrintAsync prints a redacted temp copy written by ExportService when boxes are staged.
      Export.Tests needed a restore for pdfium.dll (3 real tests were skipping). Added real multi-page TIFF test (71/71).
      No clipboard copy-out exists; Share/Print use the saved file; drag-out already redacted.
- [x] Adversarial review: bucket 3. Fixed: PolygonFill.Accumulate resolved/cleared the full tile width for every row of
      every fill (thousands of fills x 512 px per row, on the UI thread) -> only touched columns. ReadChromaticFill reads
      the clip path only after the unclipped bounds pass the min-area check. Transforms/fill rule/cache verified OK.
- [x] ARCHITECTURE §7 contracts (bucket 3 + ExportResult.RedactionReport), §8 staged-redaction note refreshed
- [x] Clean verification: rm bin/obj (src/tests/tools), restore, slnx build 0/0 on 3rd pass (1st CS2012 on Core, 2nd one
      MSB3026 retry warning: pre-existing parallel double-build race), tests 1149 pass + 1 skip (1150), ARM64 App 0/0.
- [x] Samples regenerated (SampleGen offline restore). Screenshots: artifacts/screenshots/m2s-dark-fills-{page1,diagram,
      images,disc}.png — match the reference rules (blue/orange kept + dark labels, grey boxes/text invert, photo kept,
      scan inverted, disc corners invert).
- [x] Export end-to-end: SampleGen `--verify-export` (new ExportVerifier.cs, SampleGen now references Export) on
      m2-dark-reference.pdf -> artifacts/m2/export-scrub/{export-redacted.pdf, export-redacted-page.png, verify-export.log}:
      EXPORT SCRUB VERIFIED.
- [x] MILESTONES.md (Last verified, Markup, Dark, Redaction rows) / M2-DESIGN.md §3 + §4 "As implemented (verify step)"
- [x] Clean verification ran after every src/test edit; SampleGen (tools, not in slnx) built 0/0 separately. Build
      servers shut down; no background processes left.

## Next step
Done. Remaining (documented, not fixed): clip bounds only (non-rectangular clips), stroke outer half on preserved
fills inverts, chromatic glyph outlines kept, shadings/patterns not preserved; slnx parallel double-build race (CS2012).

## Gotchas
- slnx build hits transient CS2012 (obj dll locked) 1-2 times; just rerun.
