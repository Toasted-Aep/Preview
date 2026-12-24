# finish-dark-highlights — true screen compositing for dark-appearance highlight fills

## Design (decided)
- Core (Abstractions/Rendering): `CanvasHighlightLayer(Quads in view DIPs, Color)` layer; `CanvasHighlightMath` CPU reference
  (16-sample D3D 16x pattern shifted 1/32 px, union OR coverage, screen in sRGB-encoded space on clamp(d,0,1) + excess);
  `ICanvasRenderer.SupportsHighlightLayers` default false.
- Rendering: highlight batch in RecordCanvas at layer position; per bbox-disjoint group: clear R16_UINT mask rects, draw quads
  (logic-op OR sample masks), copy canvas rects -> scratch FP16, fold pass writes screen result to canvas. Needs
  Options.OutputMergerLogicOp (else SupportsHighlightLayers=false -> Win2D fallback).
- Overlay: `DarkHighlightFill.TryCreate(primitive)` extracts Screen fill quads (NonZero, closed convex 4-pt figures).
- App: presenter partial `Win2DOverlayPresenter.CanvasHighlights.cs` provides layers; Win2D skips those primitives when canvas
  draws them; OnGraphChanged -> host.RequestRender. CanvasHost partial appends layers in RenderNow.
- Search hits: stay in Win2D overlay (UI chrome, source-over) — documented decision. Creation preview stays Win2D.

## Checklist
- [x] Core types + ICanvasRenderer member (Core builds)
- [x] Core tests (CanvasHighlightMathTests 22/22)
- [x] Overlay DarkHighlightFill + DarkHighlightFillTests 6/6
- [x] Rendering pass + shader + renderer wiring + WARP tests (HighlightScreenBlendTests 16/16, Rendering.Tests 95/95)
- [x] App integration (ICanvasHighlightProvider, Win2DOverlayPresenter.CanvasHighlights.cs, CanvasHost.Highlights.cs; 2 tiny edits in Win2DOverlayPresenter.cs Draw/OnGraphChanged; 1 line in CanvasHost.RenderNow). App builds x64.
- [x] App verify: artifacts/finish/dark-highlights/{make_pdf.py,dark-highlights.pdf,Shoot.ps1}; screenshots finish-dark-highlights-{dark,light}.png taken + checked (ink under band 243 > plain 237 => true screen; light unchanged)
- [x] Live-update E2E: switch --dark-highlight-steps live (Canvas/MainWindow.DarkHighlights.cs, hook line in MainWindow.Canvas.cs, value switch in Hosting/CommandLineOptions.cs); driver artifacts/finish/dark-highlights/Live.ps1 -> finish-dark-highlights-live-{ready,added,moved,recoloured,undone}.png verified (band follows add/move/recolour/undo)
- [x] Docs (MILESTONES row -> ✅ with gaps, M2-DESIGN 'As implemented (finish step)', ARCHITECTURE §7 bullet)
- [x] Regression: Rendering3D.Tests 116/116, Rendering.Tests 96/96 (incl. disposal guard test), Core.Tests 960/960, Overlay.Tests 108/108; App x64 build 0 warn/0 err (final state)

## Next step
None - done. Known gaps: thumbnails not screen-blended (documented); Pdf import colour bug (see Gotchas) is another area.

## Gotchas
- PDF import: highlights WITH an /AP (or after PDFium generated one) import as BLACK (NativeDocument.Annotations ReadAppearanceStrokeColor reads stroke colour of a fill path) - pre-existing Pdf-engine bug, not my area; test PDF sets /PreviewCloneStroke to get colours.
- App build may fail from other engineers mid-edit (ShellViewModel.Versioning.cs CS0262 seen) -> wait+retry.
