# App (WinUI shell) progress — attempt 6 (resumed)

Build: `dotnet build src/PreviewClone.App/PreviewClone.App.csproj --no-restore -p:Platform=x64 -p:BuildProjectReferences=false -nologo -v:quiet`
Exe: src/PreviewClone.App/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/PreviewClone.App.exe [--theme light|dark] [files]

## Checklist
- [x] Infrastructure from attempts 1-4 (Canvas tile math/cache/scheduler, Glass seams, Overlay seams, logging, interop, ShellState, DocumentService, BatchActions, SheetPresenter, ThemeResources, CommandLineOptions, App.xaml styles) — compiles clean
- [x] STEP 1 visible shell: App.xaml.cs composition root, MainWindow.xaml (+ .Sidebar/.Toolbar/.Canvas partials), ShellViewModel, --theme; screenshot artifacts/screenshots/app-step1.png matches VISUAL-SPEC §1-4 (welcome state)
- [x] STEP 2 documents on screen (attempt 5 screenshot app-step2-dark-pdf.png: PDF renders, thumbnails, title bound)
- [x] STEP 3 menus/accelerators/tabs/Inspector/Settings (code present; app-step3-dark-toc-viewmenu.png)
- [x] STEP 4 sheets + Markup toolbar contents (code present; app-step4-*.png)
- [x] attempt 6: re-verified launch empty/PDF (log clean; PNG fails only because the Imaging dll copied into bin is stale -> engine side), removed stray empty QpdfSecurityService.cs
- [x] attempt 6: menus per VISUAL-SPEC §5: checkmarks instead of radio bullets, compact 13 px items (App.xaml copies of the WinUI 2.7 MenuFlyoutItem/Toggle/Radio/SubItem templates with ShellMenuItemPadding), OverlayCornerRadius 10; screenshot app-viewmenu-dark.png
- [x] attempt 6: two-finger view rotation: CanvasHost.EnableRotationGesture sets _extent.ManipulationMode = System|Rotate|RotateInertia (DManip keeps pan/pinch), live RotateView, snaps to 90 deg on completion. Not validated on touch hardware (none on this machine).

## Gotchas / verified APIs
- Exceptions escaping DispatcherQueue callbacks = stowed exception 0xC000027B crash: always wrap with UiThread.Guard (done for CanvasHost, glass host, UiThread.Post).
- AccessibilitySettings.HighContrastChanged subscribe throws 0x80070490 unpackaged: GlassPolicyMonitor now tolerates it and refreshes on window activation.
- PdfiumEngine needs IOverlaySceneGraphFactory: App TryAdds InMemoryOverlaySceneGraphFactory until Overlay registers its own.
- CanvasHost: ScrollViewer (zoom 0.1-32) over SwapChainPanel; layout recomputed on settle with centre anchor; view space 1pt / 1px = 1 DIP.
- Microsoft.UI.Xaml.Controls.SystemBackdropElement exists in WinAppSDK 2.7 (winmd); property SystemBackdrop.
- InputNonClientPointerSource / NonClientRegionKind / SetRegionRects in Microsoft.UI.winmd (interactiveexperiences).
- Core PreviewPreferences.WindowBackdropColor default #2B2B2B is treated as "theme default" (VISUAL-SPEC canvas #ECECEC / #1E1E1E).

## Next step
All assignment items present. Remaining verification needs other layers: PNG open (rebuild Imaging so its fresh dll is copied), 2+ DocumentGroups tab strip with images, touch rotation on hardware. Fixtures: %TEMP%/pcfix/sample.pdf|png (generated, never commit binaries).

## Known external issues
- Rendering D3D12DeviceProvider logs a debug-layer WRN (ClearRenderTargetViewMismatchingClearValue) every frame -> log spam (Rendering owner).

## Capture
Menus: add `-Screen -ExpandMenu View` (UI Automation reveals the bar with Alt and expands the item; deterministic). The in-app `--menu=` switch is flaky because activation light-dismisses popups.
powershell -File artifacts/screenshots/Capture-App.ps1 -Theme light|dark -Out <png> [-Files <path>] (DPI-aware PrintWindow PW_RENDERFULLCONTENT; screen is 200 % scale).
