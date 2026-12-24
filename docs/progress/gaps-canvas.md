# gaps-canvas - dark thumbnails, markup under the toolbar, 3D version textures

Work folder: artifacts/gaps/canvas (Run-App.ps1 = isolated App runner, make_overlap_pdf.py, before-bin = App build from before the round for
"before" screenshots, deleted; Check-LongThumbs.ps1 needs `python make_overlap_pdf.py work/long.pdf 600` first).

## Design (decided)
1. Thumbnails = same composition as the canvas: PDFium with CanvasDisplayFlags (overlay markup hidden) -> dark map -> highlight fills on the
   CPU (Core CanvasHighlightMath: screen in dark, multiply in light) -> other primitives with Win2D (Win2DOverlayRasterizer). Cache validity
   = geometry + PageMarkupSnapshot (item references), so any markup change re-renders exactly the changed pages.
2. Toolbar: overlay strip under the glass region is rendered by the presenter into a CPU bitmap and handed to the D3D12 canvas as a
   CanvasOverlayLayer (screen pixels, blended in sRGB-encoded space) BEFORE the glass pass; the Win2D control is clipped below that region.
3. 3D versions: no files are copied. DocumentOpenOptions.RelativeAssetFolder makes the engine open a text rendition of the version from
   its private working folder with relative asset paths rewritten to absolute paths into the document's folder; the native guard
   still judges every path.

## Checklist
- [x] before screenshots gaps-canvas-before-overlap-{light,dark}.png (both bugs reproduced)
- [x] 1 thumbnails: Core CanvasHighlightMath.ApplyMultiply + separable coverage; Overlay Geometry/PageMarkupComposer, PageMarkupSnapshot,
  DarkHighlightFill.TryCreate(blend); App ShellViewModel.MarkupThumbnails.cs, Win2DOverlayRasterizer.DrawPageMarkup. Live check with
  --dark-highlight-steps live. Shot gaps-dark-thumbnails-dark.png OK. Side fix: imported shapes with /BS keep their line width
  (NativeDocument.Annotations.cs ReadAppearanceStrokeWidth), else thumbnails would show thinner strokes than PDFium did.
- [x] 2 toolbar: Core CanvasOverlayLayer + ICanvasRenderer.SupportsOverlayLayers + GlassScene.ToolbarBandFadeDips; Rendering
  Shaders/Overlay.hlsl, Internal/OverlayPixelsPass.cs, D3D12CanvasRenderer.Overlay.cs (tests OverlayLayerTests); Overlay
  OverlayGlassGeometry.GetToolbarStripHeight, OverlayPrimitiveBounds (tests ToolbarStripTests); App ICanvasOverlayStripProvider,
  Win2DOverlayPresenter.CanvasStrip.cs, CanvasHost.OverlayStrip.cs. Test switch --toolbar-markup-steps live|zoom (select, drag under
  the toolbar, drop + hit-test, undo, marquee). Checked light, dark, sidebar edge, image, --no-transparency, Markup row.
- [x] 1 long PDF check: Check-LongThumbs.ps1, 600 pages with markup: memory and speed as before the round
- [x] 3 3D versions: Core DocumentOpenOptions.RelativeAssetFolder, IScene3DSession.ExternalFiles; Scene3D Scene3DEngine.AssetFolder.cs,
  Native/UsdaAssetPathRewriter.cs (tests RelativeAssetFolderTests); App Versions (Scene3DVersionFiles, Scene3DPagePreviewSource.Note,
  Scene3DThumbnailCache stamps, PagePreviewPane note). Live check Drive3D.ps1, shot gaps-3d-version-textures-light.png OK
  (before: gaps-canvas-before-3d-versions.png).
- [x] docs: MILESTONES rows, M2-DESIGN, M4-DESIGN, ARCHITECTURE
- [x] final solution build 0/0; all 12 test projects pass (1 known skip, HEIC encode); before-bin, work and shots deleted
Nothing is left to do for these three items.

## Gotchas
- Scene3D.Tests: tests that look into %TEMP%\PreviewClone\scene3d must be in the "Native 3D engine" collection and find their own folder by
  content; other classes create and delete folders there at the same time (StreamDocumentTests failed in about 1 of 18 runs before).
- PagePreviewPane builds its XAML from a string: a mistake there only shows at run time ("browser could not be opened" in the log).
- Rendering3D.Tests takes about 12 minutes on WARP when other builds run at the same time.
- The light canvas paints highlights as a paler translucent fill (MultiplyApproximationAlpha); light thumbnails use true multiply.
