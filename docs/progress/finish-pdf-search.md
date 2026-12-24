# finish-pdf-search (handoff note)

Assignment: MILESTONES row "PDF viewing" 🟡 -> (1) search results sidebar (ranked/filtered, streaming, per-tab), (2) lazy page parsing at open.

## Status
- [x] baseline measurement (generated 2,000-page PDF artifacts/finish/pdf-search/large-2000.pdf, 4.5 MB, kerned TJ text+table per page)
  - bench: artifacts/finish/pdf-search/bench (dotnet build -c Release -p:BuildProjectReferences=false; run bin/Release/net10.0/PreviewClone.Pdf.Tests.dll 2000 3 [--breakdown]); needs Pdf built -c Release
  - engine BEFORE: open 500 ms (breakdown: FPDF_LoadPage+parse 487 ms, annots 469 ms, sizes-by-index 9 ms, labels 1 ms)
  - App BEFORE (instrumented, log "PDF open timing" in <data-root>/logs): engine open 620-707 ms, first page painted 800-890 ms, private memory after 25 s = 1.42 GB (eager thumbnails for all pages)
- [x] lazy open engine: PageTreeScanner (managed page-tree scan off the worker) + NativeDocument.Lazy.cs (verify with FPDF_GetPageSizeByIndexF) + PdfiumEngine.Load; engine AFTER: open 50 ms
- [x] App instrumentation: Services/PdfOpenTrace.cs (+1 line in DocumentService.OpenFileAsync, +1 line PdfTileScheduler.RenderAsync)
- [x] tests for lazy open (Pdf.Tests/LazyOpenTests.cs, 8 tests) + NativeDocument.ReadGeometry fix: inherited /MediaBox now uses FPDF_GetPageBoundingBox (new binding) instead of collapsing to crop size
- [x] App thumbnails on demand: ViewModels/ShellViewModel.Thumbnails.cs (>48 pages: render realized rows only, LIFO, cache <=192, drop bitmaps of recycled rows) + ContainerContentChanging hook in MainWindow.Sidebar.cs; verified Check-Thumbnails.ps1 (scroll 50% -> pages 982-999 rendered)
- [x] Core (Abstractions/Pdf): PdfSearchHit +ExcerptMatchStart/ExcerptMatchLength/Source (init), PdfSearchTypes.cs (PdfSearchHitSource, PdfSearchSortOrder), PdfSearchSnippet, PdfSearchResultSet (+PdfSearchInsertion/PdfSearchResultChange), PdfIncrementalSearch (+PdfSearchProgress); Core.Tests/Pdf/PdfSearchTests.cs 14 pass
- [x] Pdf: excerpt match offsets (PageText.ExcerptWithMatch); Pdf.Tests/SearchStreamingTests.cs; 148 Pdf tests pass
- [x] App search sidebar: ViewModels/ShellViewModel.Search.cs (live debounce 200 ms, streaming, per-document ConditionalWeakTable state, OCR via OcrSearch, sort, next/prev in list order), ViewModels/SearchResultRow.cs, MainWindow.Search.cs, Canvas/CanvasHost.Search.cs (RevealSearchHit; ICanvasNavigator default member), XAML: SearchResultRowTemplate + SearchResultsPanel; edits: ShellViewModel.cs (InitializeSearch, SearchStatus, IsSidebarVisible, SearchAsync->StepSearchAsync, removed _hits fields), MainWindow.Sidebar.cs (ApplySidebarMode/empty text/pill menu), MainWindow.Toolbar.cs (Match Case/Whole Words restart), Ai/OcrSearch.cs (LiveText source + excerpt offsets)
- [x] UIA verification (Drive-Search.ps1: rows/header/select/per-tab/clear OK) + screenshots light/dark (artifacts/screenshots/finish-search-sidebar-light.png / -dark.png, re-captured after the sample was rewrapped); App AFTER: engine open 134-158 ms, first page painted 310-349 ms, private memory after 25 s 444-473 MB (small 8-page doc: ~355 MB); 2000-page search 'quantum' 1,271 results in ~2.3 s, first rows after ~450 ms
- [ ] MILESTONES/doc update

## Done since
- Search excerpts are cut at word boundaries (`PageText.ExcerptWithMatch`).
- Clearing a crop box on a page with an inherited `/MediaBox` now restores the real media box (`NativeDocument.Edit.cs` `ReadMediaBoxForCropReset`). Before, it fell back to `ReadGeometry`. Test: `LazyOpenTests.InheritedMediaBox_IsReadAsTheBoxPdfiumRenders_AndClearingTheCropBoxRestoresIt`.
- Docs: the MILESTONES PDF viewing row is ✅ with the numbers. A note is added at the end of ARCHITECTURE.md.
- Full `dotnet build PreviewClone.slnx`: 0 warnings, 0 errors. Full `dotnet test PreviewClone.slnx`: 1,967 passed, 0 failed, 1 skipped (the existing HEIC skip). Log: artifacts/finish/pdf-search/test-full.log.

## Next step
Nothing left on this assignment. Open points are in "Known gaps" below.

## Known gaps
- Live Text (OCR) hits in the list are wired through `OcrSearch.AppendAsync`. They were not exercised in the App, because the sample PDFs have a text layer.
- Low-priority prefetch of page content is not done. Pages are parsed on demand only (visible tiles, thumbnails, search, edits).
- Memory 25 s after opening the 2,000-page file is ~450 MB, against ~355 MB for an 8-page file. The difference is the canvas tiles plus the bounded thumbnail cache.

## Gotchas
- DocumentService.WriteAnnotationsAsync + Export ExportHelpers clear PDF annotations on pages without overlay records -> overlay must hold ALL importable annotations before save. Design: import markup at open only from pages whose /Annots has a managed subtype (scan), never defer.
- Parallel engineer: finish-dark-highlights (canvas composite / overlay presenter). Avoid Win2DOverlayPresenter/CanvasHost.cs edits; use new partial files.
- 136 Pdf tests pass after lazy-open change (2 s).
