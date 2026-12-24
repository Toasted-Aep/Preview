# M4 app-viewer — handoff (M4-DESIGN §6 + §8 viewer parts; owns src/PreviewClone.App/**)

Legend: [x] done · [~] in progress · [ ] todo

- [x] 0. Read docs + App structure (session 2, 2026-12-20). Engine registration already exists: AddPreviewCloneScene3D registers
      Scene3DEngine as IDocumentEngine -> open dialog / drag-drop extensions come from DocumentService.SupportedExtensions.
      Settings > 3D pane already enabled (SettingsWindow.cs case "3D").
- [x] 1. Native DLL deployment: App csproj copies native/Preview3DEngine/bin/win-x64/** to <out>/3d/ (x64 only)
- [x] 2. Scene3D/Scene3DDocumentView.cs (per-doc view model, ConditionalWeakTable) + Scene3D/Scene3DViewport.cs (renderer,
      input, frame requests, focusable input layer) + Scene3D/RendererBridge.cs (Storm + photoreal hookup) +
      Canvas/CanvasHost.Scene3D.cs (content seam, scroller hidden for 3D)
- [x] 3. MainWindow.Scene3D.cs: 3D toolbar capsule (camera menu, Appearance popover, gizmo W/E/R/Q), scrubber, InfoBars, lock badge, keys
- [x] 4. Sidebar Object Hierarchy + Cameras (MainWindow.xaml templates + MainWindow.Scene3D.Sidebar.cs, ViewModels/Scene3DSidebarItems.cs)
- [x] 5. Inspector General 3D + stage reorientation (Views/InspectorWindow.Scene3D.cs)
- [x] 6. Import 3D Scene menu, View menu 3D items, remove M4 disabled tooltips (viewer entry points)
- [x] 7. Samples (artifacts/m4/app-viewer/make_samples.py + vdbgen/) + screenshots artifacts/screenshots/m4-viewer-*.png

## State (end of session 2)
App builds 0 errors / 0 warnings (x64). No App test project exists (adding one needs PreviewClone.slnx, not mine).
Screenshots (all read and checked): pbr-light, hierarchy-light, storm-cameras-dark, splats-dark, volume-light (raytracer),
appearance-light, appearance-dark, scrubber-dark, camera-menu-light, inspector-light.

## Test switches (CommandLineOptions + MainWindow.Apply3DSwitchesSoon, applied ~1.2 s after a 3D view is shown)
--sidebar hierarchy|cameras · --3d-renderer pbr|storm|raytracer (waits up to ~20 s for the Storm probe) · --3d-photoreal ·
--3d-exposure <ev> · --3d-environment <preset> · --3d-orbit <dx>x<dy> · --3d-camera <path> · --3d-select <path> ·
--3d-time <tc> · --3d-play · --3d-gizmo move|rotate|scale · --3d-popover appearance|camera (re-opened ~28 s) · --3d-inspector.
Inspector window capture: artifacts/m4/app-viewer/Capture-Window.ps1 (PrintWindow by title, no input).

## Samples (no downloads; regenerate with `python -I make_samples.py samples` and `dotnet vdbgen.dll vdb <out> <nativeDir>`)
turntable-scene.usda (hierarchy, 2 cameras, distant light, 96-frame turntable, referenced prop.usda = star, hidden prim),
turntable-scene-unlit.usda (same without the light, for Storm), torus-knot-splats.ply (60k 3DGS), smoke-ball.vdb (64^3).
`vdbgen storm <usda> <nativeDir>` / `vdbgen inspect <file> <nativeDir>` print Storm coverage / snapshot volume diagnostics.

## Open issues found (not in my paths)
- native-engine (storm.cpp): a stage with its own UsdLux light renders black in Storm (default head light is dropped,
  scene lights do not light). Repro: vdbgen storm samples/turntable-scene.usda -> lit=0; the -unlit variant -> lit.
- renderer: the D3D12 PBR volume pass draws nothing for smoke-ball.vdb (non-emissive, DensityScale 1); Raytracer shows it.
- renderer: Storm external frames have no depth, so the grid draws over Storm geometry.

## Gotchas
- Storm hookup needs concrete types: D3D12Scene3DRenderer.SetExternalFrameProvider + Scene3DSession.RenderStormFrameAsync (Scene3D/RendererBridge.cs).
- IScene3DSession.Changed fires on the USD worker thread -> marshal to UI.
- MenuFlyouts are windowed by default and hide behind a TOPMOST capture window: the camera menu sets ShouldConstrainToRootBounds.
- For app-edit: IScene3DViewportTool (Scene3DViewport.Tool) and GizmoProvider are the hooks for gizmo drags; the
  Object/Material/Camera inspector tabs are still the disabled placeholders in Views/InspectorWindow.cs.
