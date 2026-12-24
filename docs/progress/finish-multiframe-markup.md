# finish-multiframe-markup — per-frame image markup + HDR markup linearisation

## Findings (before coding)
- Export already burns per frame (OverlayComposite: frame index = position in ImageDocState.Frames) and linearises markup on
  float frames (LinearMarkupCompositor, M2). Gaps are App-side: CanvasHost.DisplayedPageIndices/HitTestPage return 0 for
  images; Win2DOverlayPresenter.GetPageContext/GetRenderContext accept only pageIndex 0; Signatures place on page 0;
  OverlayFollowCommand transforms with frame-0 size; Win2DOverlayRasterizer draws sRGB straight into FP16 frames
  (Version History preview); frame thumbnails show no markup; undo does not switch frames.
- Canvas: image markup is drawn by the Win2D CanvasControl (8-bit, DWM-composited at SDR white) => already SDR-white
  referenced on screen; nothing writes markup into the D3D FP16 canvas for images.
- No App UI deletes/reorders image frames (Imaging has DeleteFramesCommand/ReorderFramesCommand, unused by App).

## Plan / checklist
- [x] Core: FrameScopedCommand (Core.Commands) + LinearMarkupBlend (Core.Color) + tests (12/12); Export LinearMarkupCompositor delegates
- [x] Overlay: OverlayCommandPages.ResolvePageIndex (+ ReorderOverlayItemsCommand.ItemIds) + tests (Overlay.Tests 111/111)
- [x] Export: LinearMarkupCompositor delegates to Core; Internal/ImageResolution keeps per-page DPI (Save + image Export);
      MultiFrameMarkupRoundTripTests 4/4 (Export.Tests now refs Imaging; needed `dotnet restore` of Export.Tests)
- [x] App code (x64 build 0/0): CanvasHost.Frames.cs (+3 one-liners in CanvasHost.cs), Overlay/ImageFrameMarkup.cs,
      Win2DOverlayPresenter.Frames.cs (+4 small edits in presenter), Signatures active frame, MainWindow.Ai Remove Background
      frame-scoped, OverlayFollow per-frame sizes, Win2DOverlayRasterizer rewritten (linear float path + RasterizeScaledAsync),
      ShellViewModel.FrameMarkup.cs (2 call sites switched; old CreateImageThumbnailAsync removed), ToolController.Paste -> CurrentPageIndex
      (+ Overlay test 112/112)
- [x] E2E: Overlay/MainWindow.FrameMarkup.cs `--frame-markup-steps frames|hdr` (hook in MainWindow.Canvas.cs, CommandLineOptions);
      fixtures via `dotnet run --project tools/PreviewClone.SampleGen --no-build -- --finish-frames artifacts/finish/multiframe-markup`
      (FinishFrameSamples.cs) -> finish-frames.gif / finish-pages.tif / finish-hdr.exr (generated)
- [x] finish-multiframe-markup-light.png (artifacts/finish/multiframe-markup/Shoot.ps1; FRAMEMK undo-switch OK, export OK)
      + sidebar selection follows ActiveIndex (OnFrameViewStateChanged; 2 hook lines in ShellViewModel.cs ActiveDocument)
- [x] finish-hdr-markup-dark.png (FRAMEMK hdr-export OK 1.000/0.503; screen pixels exactly 255,0,0 and 188,64,64)
- [x] Docs: MILESTONES row -> ✅, ARCHITECTURE 'Finish step: per-frame image markup' section
- [x] Regression (final state): Core.Tests 972/972, Overlay.Tests 112/112, Export.Tests 86/86, Imaging.Tests 122+1 skip (HEIC),
      Versioning.Tests 69/69, Vision.Tests 63/63; App x64 build 0 warn/0 err; no App/testhost left running

## Next step
None - done. Gaps (documented in MILESTONES): saved Ultra HDR JPEG keeps its original gain map (markup over bright
areas boosted on HDR displays); GIF disposal normalised to 'none' over coalesced frames; App has no frame delete/reorder UI.

## Gotchas
- Export.Tests now references Imaging: after adding the ProjectReference a `dotnet restore` of Export.Tests was needed
  (else Vortice.Direct2D1 FileNotFound at runtime).
- Overlay page of an image = active frame; CanvasHost.OnViewStateChanged relayouts, RenderNow -> presenter.OnViewChanged ->
  SyncShownFrame (frame switch handling).
- Sidebar thumbnails rebuild on every undo-stack change (pre-existing), which refreshes frame markup thumbnails.
