# m2s-export-scrub — M2-DESIGN §4 "Export scrubs too"

Owner paths: src/PreviewClone.Export/**, tests/PreviewClone.Export.Tests/**, App export/save confirmation sheets
(Views/Sheets.cs redaction sheets + export execution in ShowExportAsync) and ShellViewModel export command flow
(ExportAsync / ConfirmStagedRedactionsAsync / ConfirmRedactedExportAsync). MILESTONES.md M2 Redaction row (one sentence).

## Checklist
- [x] Export: PDF->PDF with staged redactions via RedactToFileAsync (whole doc direct; page subset = redacted temp copy -> ExtractPagesAsync from the copy)
- [x] Export: PDF->image renders from redacted private copy (Internal/RedactedPdfCopy: temp file in %TEMP%/PreviewClone/RedactedExports, opened via IPdfEngine.OpenAsync with OpenPassword + ReadOnly, disposed, file deleted in finally/catch)
- [x] Export: report returned (ExportOutcome / BatchExportOutcome via ExportService.ExportDocumentAsync / ExportDocumentsAsync; IExportService methods delegate; ExportResult.Message gets a one-line note)
- [x] No redaction engine + staged boxes -> NotSupported, nothing written (never exported unscrubbed)
- [x] Export encryption passes handle.OpenPassword as QPDF currentPassword (was null)
- [x] Tests (fakes; Export.Tests does not reference Pdf) - ExportRedactionTests.cs (15 new), 67/67 pass
- [x] App: ConfirmExportWithStagedRedactionsAsync removed -> Sheets.ConfirmRedactedExportAsync (save wording + "open document keeps its staged boxes"), one confirmation per export/batch (PDFs only), Sheets.ShowExportAsync uses ExportService outcomes and shows "Redactions were applied with warnings." (Sheets.DescribeRedactionWarnings)
- [x] App save confirmation: images no longer get the old export warning (staged boxes burn into pixels like markup)
- [x] MILESTONES.md Redaction row
- [x] Build Export, test Export.Tests, build App x64 - all clean

## Next step
Done. Optional: real-PDFium export test (needs Export.Tests -> Pdf reference, not added per instructions).

## Gotchas
- IPdfDocumentFactory has no Open: the copy is opened through IPdfEngine.OpenAsync (IDocumentEngine).
- ExportResult (Core) has no redaction report: local ExportOutcome types; Core change requested.
- EstimateSizeAsync ignores staged redactions (measured bytes discarded; PDF->PDF estimate still writes a short-lived temp file of the live state).
- MILESTONES.md Markup row (line ~32) still says "Export still writes them as marks after a warning sheet" - not my row.
- PreviewDocument.DisposeAsync nulls EngineHandle: tests use FakePdfEngine.OpenedHandles.
