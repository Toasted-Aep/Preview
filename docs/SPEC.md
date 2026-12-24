# Preview Clone — Master Build Specification (Windows 11)

> Source of truth for product scope. Captured verbatim-in-substance from the master build
> specification. Where this file and `ARCHITECTURE.md` disagree on *implementation*, ARCHITECTURE.md
> wins; where they disagree on *product behaviour*, this file wins.

## 1. Mission & product philosophy

Build a native Windows 11 desktop application that recreates the user experience, visual fidelity and
tri-modal capability of a macOS-27-style Preview app, including a Hybrid Liquid Glass interface.

- **Tri-modal unified engine** — one lightweight window shell hosting three engines: PDF
  (reader/editor/form-filler), raster/HDR image (viewer/retoucher/converter), OpenUSD 3D
  (viewer/editor/exporter).
- **Direct-on-file workflow** — never create proprietary project files. Edits target the underlying file,
  protected by explicit Save (default) plus opt-in Auto-Save backed by a local snapshot Version Store.
- **Progressive disclosure** — launch window is minimal (title bar, compact floating glass toolbar,
  full-bleed canvas). Markup, Form Filling, Adjust Color, Adjust Size, Inspector and Sidebar stay hidden
  until invoked.
- **Multi-file grouping** — open a single multi-page document or a batch of separate files grouped into
  one window sidebar; multi-selection turns single-file actions (Rotate, Flip, Resize, Crop, Export) into
  batch operations.

## 2. Platform, stack & layered architecture

- Target: Windows 11 (x64 / ARM64). C# (.NET 10), WinUI 3 (Windows App SDK 2.x), Win32/DWM interop.
- Shared GPU pipeline: Direct3D 12 + DXGI shared by Canvas, HDR, 3D and Liquid Glass.

Six layers:

1. **Presentation & Hybrid Liquid Glass chrome** — WinUI 3 window/tab/split shell; `SystemBackdropElement`
   (Mica Alt / Desktop Acrylic) for perimeter chrome and flush sidebar; in-app D3D12 HLSL (SM 6.x DXIL)
   refraction pass for floating toolbar capsules.
2. **Session, batch & local versioning** — `WindowSession`/`DocumentGroup` coordination, batch command
   routing, unified per-document Undo/Redo `CommandStack`, SQLite + content-addressed blob Version Store
   keyed by file path and NTFS File ID.
3. **Tri-modal rendering pipeline**
   - PDF: PDFium (Apache 2.0) for tiled rendering, text/search/forms/outlines + QPDF (Apache 2.0) for
     lossless page-tree editing, CropBox and AES-256 encryption.
   - Image & HDR: WIC + Direct2D/D3D12 + DXGI FP16 scRGB swap chain + Magick.NET for extended codecs.
   - 3D: native C++ DLL (OpenUSD + D3D12 PBR + Hydra Storm + DXR/Embree raytracer + D3D12 Gaussian-splat
     compute rasterizer + OpenVDB) sharing the host D3D12 device.
4. **Shared overlay & two-tier on-device AI** — Direct2D/Win2D vector annotation canvas, Windows Ink, a
   unified Vision Service routing to Copilot+ NPU APIs with automatic DirectML ONNX fallback.
5. **Metadata & Inspector hub** — two-way binding for WIC/EXIF/IPTC/TIFF/GPS metadata, Windows Search
   property keywords, PDF security/outlines, live crop telemetry, USD prim/material/camera properties.
6. **Export, print & sharing bus** — multi-codec image exporter, PDF flattening/encryption/compression,
   multi-target 3D exporter (Media Foundation / FFmpeg), Windows Share contract, optional WinSpool
   virtual PDF printer hook.

## 3. Window chrome, layout & Hybrid Liquid Glass UI

### Window management
- Independent windows, tabbed windows (`TabView`) and grouped multi-file container windows.
- Tighter uniform window corners; edge-to-edge flush sidebar (no floating inset card shadow); active-window
  accent colouring on sidebar icons.

### Primary toolbar (floating Liquid Glass capsules over the canvas)
- **Left pill** — Sidebar & PDF layout-view dropdown + Document Title proxy (filename, page/edit indicator,
  inline popover to rename on disk, tag, move or lock).
- **Zoom capsule** — Zoom Out | Fit/Actual Size | Zoom In.
- **Highlight pill** — active on PDFs (5 colours + Underline + Strikethrough).
- **Primary action capsule** — Remove Background (enabled on images and supported PDF content; dimmed
  otherwise), Rotate Left (holding **Alt** flips icon and action live to Rotate Right), Form Filling toolbar
  toggle, Markup toolbar toggle (solid accent circular pill when active).
- **Utility cluster** — Inspector (i), Share, Search (collapses to a circular magnifier button in narrow
  windows; expands to a search pill when clicked or widened).
- **Customizable toolbar palette** — add/remove Actual Size, Zoom to Fit, Back/Forward hyperlink arrows,
  Page Number jump box, Slideshow, Magnify loupe cursor, Selection Mode, Print.

### Hybrid Liquid Glass technical strategy (critical Windows 11 workaround)
- Do **not** attach custom D2D shaders to lifted `Microsoft.UI.Composition` (unsupported, legacy FXC).
  Do **not** use `Windows.Graphics.Capture` for desktop refraction.
- Render the active document canvas (PDF, image or 3D) into an offscreen FP16 D3D12 texture that extends
  beneath the top toolbar area.
- Render toolbar capsules, Markup pills and loupe chrome with an in-app D3D12 SM 6.x HLSL pixel shader in a
  synchronized `SwapChainPanel` beneath transparent WinUI 3 icons:
  1. Rounded-capsule SDF + curved rim normals.
  2. Sample the offscreen canvas with Snell-law UV refraction + subtle RGB chromatic dispersion at edges.
  3. Dual-pass Kawase/Gaussian blur scaled by the Liquid Glass Intensity slider (ultraclear → tinted).
  4. Mip-level average luminance under each capsule drives adaptive tint and icon contrast.
  5. Fresnel specular rim; stronger top scroll-edge separation when document scroll offset > 0.
- `SystemBackdropElement` (Mica Alt / Desktop Acrylic) for window perimeter, flush left sidebar and popovers.
- Accessibility & power fallbacks: listen to `UISettings.AdvancedEffectsEnabled`, High Contrast and Battery
  Saver; fall back seamlessly to solid Fluent theme brushes when transparency is disabled.

### Collapsible left sidebar (contextual modes)
Hide Sidebar · Thumbnails (PDF pages, images, GIF/TIFF frames: Ctrl/Shift multi-select, drag-reorder,
Delete, drag-out to desktop to extract, drag-in from Explorer/another window to insert/merge) · Table of
Contents · Highlights & Notes (excerpt, author, colour badge) · Bookmarks · Contact Sheet (responsive grid
for sorting/bulk ops) · Object Hierarchy (3D scene graph, eye toggles, star on File Reference Root) ·
Cameras (3D live camera thumbnails, lock toggles, + to add Standard/Immersive cameras).

### Main canvas & floating Inspector (Ctrl+I)
- Configurable canvas backdrop colour showing through transparent image regions; pinch-zoom, two-finger
  rotate, scroll pan; full-screen Slideshow.
- Floating non-modal Inspector with up to 5 tabs: General Info (dimensions, DPI, colour space, file size,
  page or 3D prim/light/material counts); More Info (EXIF, TIFF, IPTC, GPS with map pin and one-click
  Remove Location Info; PDF security/permissions); Keywords (synced to Windows Search properties);
  Annotations (clickable list + comment editor); Selection/Crop Telemetry (live Left/Top/Width/Height in
  px/pt/cm/mm/in with Rotate/Crop buttons); plus 3D Object/Material/Camera editors.

## 4. Domain 1 — PDF engine (PDFium + QPDF)

- **Viewing & navigation** — Continuous Scroll, Single Page, Two Pages; logical page numbers (e.g. Roman);
  Back/Forward internal hyperlink history; Go to Page; live full-text search ranking/filtering the sidebar
  with on-canvas hit highlights.
- **Structural page manipulation** — reorder, delete, insert (from file, blank page, WIA scanner), merge by
  drag-and-drop (between thumbnails inserts; onto document appends), extract by dragging thumbnails out,
  90° rotate (single or batch).
- **Non-destructive crop (Ctrl+K)** — modify CropBox (single or multi-selected pages); warn that cropped-out
  content remains inspectable unless redacted or re-exported.
- **Smart per-document Dark Appearance** (View → Use Dark Appearance for PDF) — strictly per document, never
  global; forced off for Print, Export and clipboard copy. Two-bucket draw separation (PDFium object
  inspection + D3D12 shader): Bucket 1 (background, text, vector paths, shading) → OKLCH lightness inversion
  onto a dark-gray paper floor preserving hue/chroma; Bucket 2 (raster XObjects) → classify by colour
  variance/entropy: continuous-tone photos composite uninverted, bilevel/monochrome scans route through
  Bucket 1. Adapt highlight blend modes for legibility on dark paper.
- **Markup, vector annotations & true redaction** — Text Selection, Rectangular Selection, Redaction
  Selection, Sketch (single-stroke freehand with geometric shape snapping and toggle back to raw stroke),
  Draw (pressure-sensitive Windows Ink), Shapes (Line, Straight/Curved Arrow, Rectangle, Rounded Rectangle,
  Oval, Speech Bubble, Star, Polygon), Highlight Mask (dimmed surround spotlight), stackable circular Loupe,
  Text Boxes, collapsible Sticky Notes (with author name).
  - **Dual-colour handle UX** — **Blue** handles = bounding-box resize/position; **Green** handles =
    parametric edits (arrow curve bend, corner radius, polygon vertices, speech-bubble tail, loupe
    magnification).
  - **True permanent redaction** — reversible hatched black boxes while editing; on save/close a
    content-stream scrubber removes underlying glyphs, clips intersecting vector paths and zeroes
    overlapping image pixels.
  - **Editability vs flattening** — Save/Export writes standard editable PDF annotations; Print → Save as PDF
    flattens annotations into page graphics.
- **Forms, AutoFill & Signature Vault** — native AcroForm fields + automatic flat-form detection (underlines,
  grid boxes on scans → clickable fields; double-click manual field insertion; personal-info autofill).
  Synced Signature Vault capturing vector signatures via pen/touch/trackpad and webcam (baseline detection,
  perspective correction, binarization to clean strokes).
- **Security & export filters** — AES-256 Open Password and Owner Password (granular print/copy/annotate/
  page-edit locks); once encrypted, lock further edits until decrypted. Filters: Reduce File Size, Black &
  White, Sepia, Blue Tone, Lightness, PDF/X-3.

## 5. Domain 2 — Image engine & foreground-gated HDR

- **Formats & multi-frame** — read JPEG, PNG, HEIC, WebP, GIF, TIFF, BMP, ICO, OpenEXR, HDR, PSD, RAW, TGA,
  etc. Normalize EXIF orientation on load. Never auto-play GIFs; unpack GIF frames and multi-page TIFFs as
  numbered pages in the Thumbnail sidebar (step, reorder, delete, extract single frame).
- **Foreground-gated HDR compositor** — `IDXGISwapChain4` FP16 linear scRGB (`R16G16B16A16_FLOAT`,
  `RGB_FULL_G10_NONE_P709`). Enumerate all `IDXGIOutput6` and pick the monitor with maximum area
  intersection with `GetWindowRect` (never `GetContainingOutput` or UWP `DisplayInformation`). Subclass the
  HWND for `WM_ACTIVATE`, `WM_ACTIVATEAPP`, `WM_MOVE`, `WM_DISPLAYCHANGE`; ramp HDR headroom ~200 ms from
  1.0 to display max only while foreground+key; ramp back to 1.0 when another app takes focus. Decode
  ISO/Apple gain maps to linear FP16; run all Adjust Color filters in unbounded linear FP16.
- **Selections, masking & alpha guardrail** — Rectangular, Elliptical, Lasso, Smart Lasso (thick pink
  contour band snapping to highest-contrast edge; arrow-key nudge), Instant Alpha (click-drag colour-
  tolerance wand), One-Click Remove Background / Copy Subject. Invert Selection, Delete to transparency,
  Copy/Paste collages, New from Clipboard (Ctrl+N). **Alpha guardrail**: deleting to transparency on opaque
  formats (JPEG, BMP) prompts Convert to PNG / Cancel before mutating pixels.
- **Transforms, resizing, colour & markup** — destructive pixel crop (Ctrl+K; recoverable via Undo or
  Versions), rotate 90°, horizontal/vertical flip. **Adjust Size** modal: Width/Height with units (px, %,
  cm, mm, in, pt), Fit-into presets, Scale proportionally lock, Resolution field, Resample checkbox
  (unchecked changes print DPI metadata only), live Resulting Size byte estimate. **Adjust Color** floating
  panel: GPU Levels histogram (Black/Midtone/White, Auto Levels, gray-point eyedropper) + Exposure,
  Contrast, Highlights, Shadows, Saturation, Temperature, Tint, Sepia, Sharpness, Reset All. ICC profile
  assignment + Soft Proofing. Image markup stays live vector while open and rasterizes permanently on
  save/close; Image Description (alt-text) editor.

## 6. Domain 3 — 3D scene engine, Gaussian splats & 3D export (Milestone 4)

- Load USD/USDA/USDC/USDZ, PLY (meshes and 3D Gaussian splats), STL, OpenVDB (wrapped in a synthetic USD
  stage with default volume material), optional glTF. Edit single-layer USD in place; auto-fork multi-layer
  stages or non-USD imports into a copy on first edit.
- Renderers: D3D12 PBR (default); OpenUSD Hydra Storm + D3D12 compute Gaussian-splat rasterizer (GPU radix
  depth sort + elliptical splat shader) — primary for PLY/ParticleField splats and OpenVDB; Raytracer
  (DXR/Embree) — transparency/refraction, volumetrics, Shadow Distance slider, offline Quality presets.
- Viewport: orbit/pan/zoom, Zoom to Selection; animation scrubber (Space play/pause, loops by default,
  Alt-click Play runs once). Appearance popover: Exposure, Gamma, Photoreal toggle (disables Renderer and
  Environment controls), Shadow Distance (Raytracer + Photoreal off only).
- Selection & gizmos: click mesh/group, Alt-click sub-mesh, Alt+Shift-click material prim; RGB (X/Y/Z) +
  Gray (screen-plane) gizmos for Move/Rotate/Scale, Adjust/Reset Pivot, Alt+Drag duplicates prim,
  Shift+Drag gray handle surface-snaps.
- Inspector: scrubbable Translate/Rotate/Scale (Constrain Proportions), visibility, material channels
  (Diffuse, Emissive, Specular, Opacity; dims when texture-bound until Reset Value detaches texture),
  cameras (Standard/Immersive: focal length mm, vertical aperture, resolution, IPD, convergence distance),
  stage reorientation.
- Export: USD/USDA/USDC/USDZ (unpack USDZ to folder; ASCII/Binary; Compress Textures/Geometry); still image
  & frame sequence from the active viewport camera (Start/End, Raytracer quality presets); MP4/MOV movie
  (Media Foundation/FFmpeg, custom range); Export as PDF; Spatial/Immersive HEIC from user cameras.

## 7. Two-tier on-device AI (Milestone 3)

Single Vision Service with runtime readiness checks for OCR, background removal, subject extraction,
alt-text and flat-form detection:
- **Tier 1 (Copilot+ NPU)** — `Microsoft.Windows.AI.Imaging` (`TextRecognizer`, `ImageForegroundExtractor`,
  `ImageObjectExtractor`, `ImageDescriptionGenerator`) via `GetReadyState()` / `EnsureReadyAsync()`.
- **Tier 2 (GPU/CPU fallback)** — OCR via `Windows.Media.Ocr`; on-demand downloadable ONNX models (RMBG/SAM
  + flat-form layout detector) through ONNX Runtime + DirectML (Intel/NVIDIA/AMD). Prompt once before
  downloading weights.

## 8. Persistence, local versioning, acquisition & export

- Explicit Save (Windows default) and opt-in silent Auto-Save.
- Local Version Store: SQLite index + content-addressed compressed snapshots keyed by path and NTFS File ID
  (`%LocalAppData%\PreviewClone\Versions\versions.db`), with a split-screen Version History browser.
- Acquisition: disk/folder open, drag-and-drop, New from Clipboard (Ctrl+N), WIA scanner and USB camera
  import, built-in screenshot capture (Selection, Window, Full Screen), optional signed WinSpool virtual
  PDF printer bridge.
- Export dialog: HEIC, JPEG, JPEG-2000, OpenEXR, PDF, PNG, TIFF, WebP with Quality/Compression slider + live
  byte estimate, Alpha toggle, 8/16-bit depth, DPI, PDF filters, PDF encryption. **Holding Alt** while
  opening the Format dropdown unlocks extended codecs (GIF, ICO, BMP, PSD, TGA, …). Multi-selected sidebar
  thumbnails switch export to batch folder output with unified settings.

## 9. Settings window (4 panes)

1. **General** — canvas backdrop colour, Liquid Glass Intensity (tinted → ultraclear), Default Save
   Behaviour (Explicit Save vs Auto-Save with Local Versions).
2. **Images** — opening policy (group in one window vs separate windows), 100% scale definition (1 px = 1
   screen point vs physical print size).
3. **PDF** — 100% scale definition, start on last viewed page, default layout, use logical page numbers,
   smooth text and line art, add author name to annotations + name field.
4. **3D** — default renderer (D3D12 PBR, OpenUSD Storm, Raytracer).

## 10. Cross-cutting engineering invariants

- **State separation** — ephemeral window/compositor state (focus/HDR headroom, per-doc PDF dark toggle,
  active camera, glass policy) is decoupled from persistent document payloads.
- **Coordinate space mapper** — explicit bidirectional screen↔document transforms: PDF (bottom-left origin,
  72-DPI points, CropBox & rotation), Image (top-left origin, EXIF-normalized physical pixels), 3D
  (right-handed stage metres projected through the active camera).
- **Unified CommandStack** — structural page edits, raster/colour edits, vector markup edits and USD prim
  edits share one per-document Ctrl+Z / Ctrl+Y timeline.
- **Destructive-action guardrails** — any operation that adds transparency on an opaque container prompts
  Convert to PNG / Cancel first.

## 11. Phased execution plan

- **Milestone 1 — Core shell, PDF & Image MVP**: WinUI 3 tabbed/grouped shell, flush sidebar, D3D12
  offscreen canvas, PDFium/QPDF viewing & page ops, WIC/Magick.NET image viewing/resize/crop/GIF-frame
  unpacking, vector markup with blue/green handles, Inspector, batch export.
- **Milestone 2 — Hybrid Liquid Glass, PDF Dark Mode & HDR**: SM 6.x capsule refraction shader + scroll-edge
  separation + accessibility fallbacks, two-bucket OKLCH PDF Dark Appearance, permanent PDF redaction,
  IDXGIOutput6 + WM_ACTIVATE foreground-gated FP16 scRGB HDR compositing.
- **Milestone 3 — Two-tier AI & local versioning**: NPU/DirectML Vision Service (Live Text, Remove
  Background, Flat-Form AutoFill, Alt-Text), Signature Vault, SQLite/NTFS File-ID Version Store with
  rollback browser.
- **Milestone 4 — 3D OpenUSD engine & spatial export**: native C++ OpenUSD DLL sharing the D3D12 device, PLY
  Gaussian-splat compute rasterizer, OpenVDB, DXR/Embree raytracer, RGB/Gray gizmos, Standard/Immersive
  cameras, multi-target 3D/movie/spatial HEIC export.

**Execution rule:** scaffold the repository, dependencies and core domain interfaces for Milestone 1 first;
wait for human confirmation before writing Milestone 2+ functionality. Milestone 2–4 *interfaces* may be
declared (so the domain model is complete) but must not be implemented.

---

## Appendix A — Reference C# data model (from the spec; see ARCHITECTURE.md §4 for the adopted shape)

```csharp
public sealed class WindowSession {
    Guid WindowId; nint Hwnd; List<DocumentGroup> Tabs; Guid ActiveGroupId;
    SidebarMode SidebarMode; // Hidden, Thumbnails, Toc, HighlightsAndNotes, Bookmarks, ContactSheet, ObjectHierarchy, Cameras
    bool IsMarkupToolbarOpen; bool IsFormFillingToolbarOpen;
    bool IsForegroundActive;            // WM_ACTIVATE / WM_ACTIVATEAPP → HDR gate
    LiquidGlassPolicy GlassPolicy;      // transparency, reduce transparency, battery saver, high contrast
}
public sealed class DocumentGroup {
    Guid GroupId; List<PreviewDocument> Items; HashSet<Guid> SelectedItemIds; Guid ActiveItemId;
}
public sealed class PreviewDocument {
    Guid Id; string? FilePath;          // null for clipboard / screenshot / unsaved fork
    PersistenceMode PersistenceMode;    // ExplicitSave, AutoSaveWithLocalSnapshots, CopyOnEditForked, ReadOnly
    MediaPayload Payload; OverlaySceneGraph OverlayGraph; DocumentMetadata Metadata; UnifiedCommandStack UndoStack;
}
public sealed record PdfDocState(List<PdfPageRef> PageOrder, PdfLayoutMode LayoutMode, bool UseDarkAppearance,
    bool UseLogicalPageNumbers, Dictionary<Guid, RectF> CropBoxes, List<RedactionRect> StagedRedactions,
    NavigationStack HyperlinkHistory) : MediaPayload;
public sealed record ImageDocState(List<ImageFrameBuffer> Frames, int ActiveFrameIndex, ColorProfileInfo SourceProfile,
    ColorProfileInfo? SoftProofProfile, bool IsHdrContent, float ActiveHdrHeadroom, GpuAdjustmentStack Adjustments,
    SelectionMask? ActiveSelection) : MediaPayload;
public sealed record Scene3DState(Format3D SourceFormat, bool IsMultiLayerUsd, bool HasGaussianSplats,
    bool HasVolumetrics, RendererBackend3D ActiveRenderer, Viewport3DSettings Appearance, string ActiveCameraPath,
    List<CameraPrimSpec> UserCameras, AnimationPlayback Animation, TransformGizmoMode GizmoMode,
    HashSet<string> SelectedPrimPaths) : MediaPayload;
public sealed record PreviewPreferences(Color WindowBackdropColor, OpenGroupingPolicy ImageOpenPolicy,
    ScaleMode ImageScale100Mode, ScaleMode PdfScale100Mode, bool PdfRememberLastPage, PdfLayoutMode PdfDefaultLayout,
    bool PdfUseLogicalPageNumbers, bool PdfSmoothTextAndLineArt, string? AnnotationAuthorName,
    RendererBackend3D Default3DRenderer, PersistenceMode DefaultSaveBehavior,
    float LiquidGlassIntensity /* 0 tinted … 1 ultraclear */);
```

## Appendix B — Windows-specific technical notes

- **HDR**: DWM composes in CCCS (linear scRGB, BT.709 primaries, FP16). Use `IDXGIOutput6::GetDesc1()`
  (`DXGI_OUTPUT_DESC1`) for luminance; never `IDXGISwapChain::GetContainingOutput()` (stale when
  `IDXGIFactory::IsCurrent()` is false). HDR active when output colour space is
  `DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020`. Gain maps per ISO 21496-1.
- **Glass perimeter**: `MicaBackdrop { Kind = MicaKind.BaseAlt }` for title bar/tabs; `SystemBackdropElement`
  for the flush sidebar and popovers; fallback brushes `SolidBackgroundFillColorBase` /
  `LayerFillColorDefaultBrush`. Subscribe to `UISettings.AdvancedEffectsEnabledChanged`,
  `AccessibilitySettings.HighContrastChanged`, `PowerManager.EnergySaverStatusChanged`.
- **Redaction scrubber**: remove intersecting `Tj`/`TJ` glyph operators, clip intersecting paths, paint
  zeroed pixels over intersecting image XObjects, strip orphaned text (MuPDF only if licensing permits;
  otherwise custom PDFium/QPDF pass).
- **AI tiers**: OCR — `TextRecognizer` (NPU) → `Windows.Media.Ocr.OcrEngine`; cutout —
  `ImageForegroundExtractor`/`ImageObjectExtractor` (+ `ImageObjectExtractorHint`) → RMBG-2.0/SAM ONNX on
  DirectML; alt-text — `ImageDescriptionGenerator` → optional local VLM or manual editor; flat-form — ONNX
  layout detector (DirectML/NPU) + OpenCV-style line/grid heuristic.
- **3D DLL** (`Preview3DEngine.dll`) shares the app D3D12 device so 3D frames land in the same offscreen
  texture the glass pass samples. PLY→USD conversion is non-standard: warn on export.
- **Version Store**: `%LocalAppData%\PreviewClone\Versions\versions.db` + content-addressed snapshots;
  identity via `GetFileInformationByHandle` (NTFS File ID).
