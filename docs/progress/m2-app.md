# M2 App (key: app) — handoff

Owns src/PreviewClone.App/** only. M1 notes: docs/progress/app.md (build/capture commands, gotchas).
Build: `dotnet build src/PreviewClone.App/PreviewClone.App.csproj --no-restore -p:Platform=x64 -p:BuildProjectReferences=false -nologo -v:quiet`

## Items (all code written; App builds 0 warn / 0 err as of this note)
- [done, unverified on screen] G Liquid Glass: Glass/D3D12GlassSurfaceHost (TransformToVisual vs CanvasHost.PanelElement, loupes via CanvasHost.GetLoupeCapsules, SetGlassScene, luminance hysteresis -> IGlassSurface.ApplyContentTheme, pass handshake: capsules go transparent only after first GlassLuminanceSampled), ElementGlassSurface (More/Search/HiddenSidebarPill), MainWindow.M2.cs StartM2Services; Settings intensity slider live (coalesced SaveAsync)
- [done, unverified] D Dark Appearance: DocumentCanvasController (regions cache, Canvas/DarkAppearanceTiles masks, paper bg), View menu toggle (ShellViewModel.M2.cs ToggleDarkAppearance), thumbnails (MapThumbnailAsync), overlay ForPdfPage(dark)
- [done, unverified] R Redaction: presenter Process -> StageRedactionSelectionAsync (text quads, rect fallback); Sheets PERMANENT text; DocumentService returns DocumentSaveResult; ShellViewModel.CompleteSaveAsync (reload if RequiresReload, re-observe payload, warnings); close prompt Sheets.ConfirmCloseWithRedactionsAsync; export warning
- [done, unverified] H HDR: Interop/WindowSubclass (UnmanagedCallersOnly + GCHandle), Hdr/HdrWindowGate (controller, Rendering tick only while ramping, telemetry logs "HDR gate:"), Hdr/HdrStatusBoard -> Inspector HDR group; View > HDR Display = ShellState.AllowHdr (+ Settings Images card)
- [done, unverified] Adjust Color: Views/AdjustColorPanel (in-window floating panel in CanvasArea), Imaging/PixelSampler; Ctrl+Alt+C, Tools menu
- [done] M2 tooltips removed (soft-proof "Choose Profile" stays disabled with neutral tooltip; M3/M4 untouched)
- [done] Verify (session 2, 2026-12-07): App builds 0/0. Screenshots artifacts/screenshots/m2-app-{pdf-dark-appearance,glass-light,glass-dark,viewmenu-dark,adjust-color-dark,adjust-color-light,redaction-confirm-light,redaction-applied-light,inspector-hdr-dark}.png. Redaction E2E OK (26 glyphs removed, verified, reloaded, file no longer contains the title). Glass refraction visible under toolbar (content scrolls under it); icons follow luminance. Dark Appearance: photo kept, bilevel inverted, thumbnails follow.
  Fixes this session: HDR gate logs input transitions (foreground/key/allowed); Inspector registered as HDR panel (focusing it keeps doc window key; a doc window becoming key revokes others); --scroll re-applied 3x; histogram scale includes luminance; zero-area redaction drags over no text are dropped.

## Next step
All items done. HDR/gain-map visuals need an HDR monitor (none here; gate logic verified via logs on SDR).
Recipes: fixtures `powershell -File artifacts/m2/app/New-M2Fixtures.ps1`; glass `-Extra "--scroll=330"`; menus `-Screen -ExpandMenu View`;
redaction E2E: Capture-App `-Extra "--tool=RedactionSelection" -Drags "0.29,0.19,0.62,0.235" -Keys "^s" -KeepRunning`, then UIA InvokePattern on button "Redact and Save", PrintWindow, CloseMainWindow.
Capture-App reports "STOPPED (forced)" when the doc is dirty (save prompt) or the Inspector is open (CloseMainWindow hits the Inspector) - harness artifact, not a hang.

## Gotchas
- Some App files are CRLF: multi-line perl s/// silently does not match -> use the Edit tool. Never use s|..|..| with `||` in the pattern (it inserted text at file start once).
- `python` in Git Bash = Store stub, hangs on stdin.
