# finish-integrate (handoff note)

Work/logs: artifacts/finish/integrate/ (drivers Run-App.ps1, Integrate-Search.ps1, Drive-3DVersions.ps1, Live-DarkHighlights.ps1,
fixtures from make_pdfs.py -> fixtures/, data roots under work/, test logs tests/*.log, builds build-*.log)
State: DONE.

## Checklist
- [x] 1a FIX foreign highlights/markup with /AP imported BLACK (FPDFAnnot_GetColor fails once /AP exists) ->
      NativeDocument.Annotations ReadAppearanceColor + ReadAppearanceInteriorColor; test Pdf.Tests/ForeignMarkupColourTests
- [x] 1b test switch --3d-preview-unavailable (Scene3DPreviewRenderer.SimulatedUnavailableReason; App.xaml.cs; CommandLineOptions)
- [x] 1c Live Text rows seen in App (m3-scanned.pdf 'meeting' -> 2 rows "(Live Text)")
- [x] 1d PDF prefetch NOT added by measurement (parse ~0.25 ms/page vs tile render tens of ms; 16-page LRU) - in MILESTONES
- [x] 1e FIX search row half hidden after re-sort -> deferred ScrollIntoView (MainWindow.Search.cs)
- [x] 1f test steps --dark-highlight-steps export (Canvas/MainWindow.DarkHighlightExport.cs), --frame-markup-steps frames-save
      (Overlay/MainWindow.FrameMarkupSave.cs)
- [x] 2 clean: bin/obj src+tests deleted; solution build 0/0 (2nd pass after Defender CS2012 lock); 12 test projects
      1,997 passed / 0 failed / 1 skipped (HEIC); ARM64 App 0/0; Release x64 App 0/0; native engine not rebuilt
- [x] 3 E2E (isolated --data-root, UIA + switches): search light/dark (rank, page order, select->page, clear->thumbnails),
      large-2000 open (engine 105-143 ms, first page 316-353 ms, start->painted 1.75-2.1 s, 0.40 GB @25 s; search 382 hits 1.8 s),
      dark highlights dark/light/live + export hash equal light/dark, foreign markup light/dark, frames save+reopen (light save,
      dark save, dark reopen), HDR markup dark+light (1.000/0.503), 3D versions all phases PASS + placeholder
- [x] 4 smoke: pdf, jpg, gif, tif, exr, ultrahdr jpg, usdz, ply mesh, ply splats -> opened, exit 0, no WRN/ERR in any run log
- [x] 5 docs: MILESTONES (4 rows + finish integration paragraph; QPDF row untouched), ARCHITECTURE "Finish step: integration",
      README unchanged (no build/run change)

## Screenshots (artifacts/screenshots, all retaken this step)
finish-search-sidebar-{light,dark}, finish-dark-highlights-{dark,light}, finish-dark-highlights-live-{ready,added,moved,recoloured,undone},
finish-multiframe-markup-light, finish-hdr-markup-dark, finish-3d-versions-{browser,restored}-{light,dark},
finish-integrate-{foreign-markup-light,foreign-markup-dark,large-pdf-dark,search-large-light,search-livetext-light,frames-reopened-dark,3d-versions-placeholder-dark}

## Gotchas
- First build after deleting bin/obj can hit CS2012 (Defender lock); rerun is clean.
- A dirty document blocks WM_CLOSE with the save prompt: Run-App.ps1 answers "Don’t Save" (U+2019) via UIA.
- UIA rows print U+2026 as '.' in the PowerShell console (encoding only).
