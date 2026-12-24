# Preview Clone — Architecture & Engineering Contract

This document is the binding implementation contract for every contributor. Product
behaviour lives in [SPEC.md](SPEC.md); milestone status lives in [MILESTONES.md](MILESTONES.md).

## 1. Toolchain (verified on the dev box, 2026-11-30; C++ row updated 2026-12-14)

| Item | Version / decision |
|---|---|
| .NET SDK | 10.0.403 (`global.json`, `rollForward: latestFeature`) |
| Windows SDK | 10.0.26100 — TFM `net10.0-windows10.0.26100.0`, min OS `10.0.22000.0` (Windows 11) |
| Windows App SDK | **2.7.0** (current stable of the 2.x line the spec calls "Windows App SDK 2.0"; ships `SystemBackdropElement`, `Microsoft.Windows.AI.Imaging`) |
| WinUI build | `dotnet build` works without Visual Studio (probed). App is **unpackaged + self-contained WinAppSDK** (`WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`) |
| Native C++ | **MSVC 14.44 x64** (VS 2022 Build Tools, `VC\Auxiliary\Build\vcvarsall.bat x64`), CMake 4.3.1, Python 3.10 — used since M4 to build the OpenUSD/OpenVDB stack and `Preview3DEngine.dll` from source (M4-DESIGN §2–3). **No ARM64 C++ toolset**: the native 3D engine is x64-only; the ARM64 App build reports 3D as unavailable (`Scene3DEngineCapabilities.Arm64Reason`). PDFium/QPDF stay prebuilt binaries. |
| Platforms | x64 and ARM64. Managed libraries are AnyCPU; the App is `x64`/`ARM64` only. |

All package versions are pinned centrally in `Directory.Packages.props` (Central Package Management).
Never put a `Version=` on a `PackageReference`.

### Third-party binary policy
- **PDFium** — `bblanchon.PDFium.Win32` (de-facto upstream binary distribution; win-x64/win-arm64/win-x86
  `pdfium.dll`). We write **our own `LibraryImport` bindings** (no PDFiumCore) for AOT-friendliness.
- **QPDF** — no trustworthy NuGet exists (only unofficial third-party wrappers), so we P/Invoke the official
  QPDF C API (`qpdf-c.h`, `qpdfjob-c.h`) and load the DLL **optionally** from `native/qpdf/<rid>/` at
  runtime. `scripts/Fetch-Qpdf.ps1` downloads the official GitHub release and verifies its SHA-256; it is
  opt-in and never run automatically. When QPDF is absent, PDFium covers page-tree edits; only AES-256
  encryption/decryption and linearization report `NotSupported` with an actionable message.
- **D3D12 / DXGI / WIC / D2D** — Vortice.Windows (`Vortice.Direct3D12`, `Vortice.DXGI`, `Vortice.Direct2D1`
  which contains `Vortice.WIC`, `Vortice.Dxc` for runtime SM 6.x DXIL compilation).
- **Extended codecs** — `Magick.NET-Q16-HDRI-AnyCPU` (HDRI so float/HDR data never clips).
- **Metadata read** — `MetadataExtractor`. **Win32 misc** — `Microsoft.Windows.CsWin32` (source-generated).

## 2. Solution layout

```
PreviewClone.slnx
global.json · nuget.config · Directory.Build.props · Directory.Packages.props · .editorconfig · .gitignore
docs/      SPEC.md · ARCHITECTURE.md · MILESTONES.md
scripts/   Fetch-Qpdf.ps1
native/    qpdf/README.md (drop official qpdf DLLs in win-x64/ and win-arm64/) · Preview3DEngine/README.md (M4)
src/
  PreviewClone.Core/        net10.0                       Layer 2 + every cross-layer port (interfaces/DTOs)
  PreviewClone.Overlay/     net10.0                       Layer 4 vector markup model, handles, hit-testing
  PreviewClone.Pdf/         net10.0                       Layer 3 PDF engine (PDFium + optional QPDF)
  PreviewClone.Imaging/     net10.0-windows10.0.26100.0   Layer 3 image engine (WIC + Magick.NET)
  PreviewClone.Rendering/   net10.0-windows10.0.26100.0   Layer 3 shared D3D12/DXGI GPU pipeline
  PreviewClone.Metadata/    net10.0-windows10.0.26100.0   Layer 5 metadata + Inspector hub
  PreviewClone.Export/      net10.0-windows10.0.26100.0   Layer 6 export bus
  PreviewClone.Scene3D/     net10.0-windows10.0.26100.0   M4 managed scene layer over Preview3DEngine.dll (§10)
  PreviewClone.Rendering3D/ net10.0-windows10.0.26100.0   M4 3D renderers on the shared D3D12 device (§10)
  PreviewClone.App/         net10.0-windows10.0.26100.0   Layer 1 WinUI 3 shell + composition root
tests/
  PreviewClone.<Project>.Tests/   one xUnit v3 project per src library (not the App)
```

### Dependency rule (enforced; no cycles)

```
Core  ←  Overlay, Pdf, Imaging, Rendering, Metadata, Export   (each depends ONLY on Core + its packages)
App   →  all of the above
```
- Engines never reference each other. Export talks to PDF/Imaging **only through Core ports**
  (`IPdfEngine`, `IImageCodecRegistry`, …), resolved from DI.
- Core references **no packages at all** (BCL only) and no Windows APIs, so its tests run anywhere.
- Every library exposes exactly one DI entry point:
  `public static IServiceCollection AddPreviewClone<Layer>(this IServiceCollection services)` in
  `<Project>/ServiceCollectionExtensions.cs` (namespace `Microsoft.Extensions.DependencyInjection`).
  Libraries other than Core reference `Microsoft.Extensions.DependencyInjection.Abstractions`.

## 3. Cross-cutting conventions

- C# `latest`, nullable **enabled**, implicit usings, file-scoped namespaces, one public type per file
  (small related enums/records may share a file named after the concept).
- Namespaces mirror folders: `PreviewClone.Core.Commands`, `PreviewClone.Pdf.Interop`, …
- Async: engine APIs are `Task`/`ValueTask` + `CancellationToken ct = default`. No `.Result`/`.Wait()`.
- Native interop: `[LibraryImport]` + `partial` (source-generated marshalling), `SafeHandle` for owned
  native objects, `AllowUnsafeBlocks` only in interop projects. Every native handle type is
  `IDisposable`/`IAsyncDisposable` and finalizer-safe.
- **PDFium is not thread-safe.** All PDFium calls go through a single dedicated worker thread
  (`PdfiumWorker`) exposing `Task<T> InvokeAsync(Func<T>)`. No other code touches PDFium. When a call does not return,
  `PdfiumHost` gives the file up and goes on with a new thread in a second copy of the library (`pdfium-spare.dll`, its own
  globals); the first copy is not entered again unless the call comes back. The app is told through `IPdfWorkMonitor`.
- **D3D12**: one shared device per process (`IGpuDeviceProvider`), hardware adapter first, WARP fallback,
  device-removed recovery raises `DeviceLost`. The canvas renders into an offscreen
  `R16G16B16A16_FLOAT` texture; presentation copies/tonemaps it into the swap chain.
- Pixel buffers crossing layers use `ImageFrameBuffer` (Core) — CPU memory, explicit `PixelFormatKind`
  and stride. GPU objects never cross the Core boundary except as opaque `nint` (swap chain pointer).
- Logging via `Microsoft.Extensions.Logging.Abstractions` (`ILogger<T>`), never `Console.WriteLine`.
- Tests: xUnit v3, `Assert.*`; tests must be deterministic and generate their own fixtures (no binary test
  files checked in unless < 50 KB and generated by a script in the repo). Native-dependent tests that
  cannot run on a given machine use `Assert.Skip(...)` with the reason — never silently pass.

### Build commands
Libraries and tests are AnyCPU and never take `-p:Platform`. The App is the only platform-specific project;
the `.slnx` maps it to `x64` under the `Any CPU` solution platform, and its `ProjectReference`s strip the
`Platform` global property so libraries always resolve to their AnyCPU output.
```
dotnet restore PreviewClone.slnx
dotnet build   PreviewClone.slnx
dotnet test    PreviewClone.slnx
dotnet build   src/PreviewClone.App/PreviewClone.App.csproj -p:Platform=ARM64     # cross-build check
dotnet run --project src/PreviewClone.App -p:Platform=x64
```
Per-project inner loop used while several people work in parallel (no cascade rebuild of Core):
```
dotnet build src/PreviewClone.X/PreviewClone.X.csproj --no-restore -p:BuildProjectReferences=false
dotnet test  tests/PreviewClone.X.Tests/PreviewClone.X.Tests.csproj --no-restore -p:BuildProjectReferences=false
dotnet build src/PreviewClone.App/PreviewClone.App.csproj --no-restore -p:Platform=x64 -p:BuildProjectReferences=false
```

## 4. Core domain model (`PreviewClone.Core`)

Spec Appendix A is a sketch; the adopted shape below honours SPEC §10 (state separation), which wins where
they conflict. Concretely: **view state that the spec placed on payloads (`LayoutMode`, `UseDarkAppearance`,
`ActiveHdrHeadroom`, `ActiveCameraPath`, `ActiveRenderer`, `Animation`, `GizmoMode`, selection) lives in
ephemeral `*ViewState` objects, not in the persistent payload.**

### 4.1 Geometry (`PreviewClone.Core.Geometry`)
- `readonly record struct PointD(double X, double Y)`, `SizeD(double Width, double Height)`,
  `RectD(double X, double Y, double Width, double Height)` (+ `Left/Top/Right/Bottom`, `FromLTRB`,
  `Contains`, `IntersectsWith`, `Intersect`, `Union`, `Inflate`, `Normalize`, `Center`, `IsEmpty`),
  `PixelRect(int X, int Y, int Width, int Height)`.
- `readonly struct Matrix2D` — affine 3×2 in **double** (`M11 M12 M21 M22 OffsetX OffsetY`), row-vector
  convention like `System.Numerics.Matrix3x2`: `Identity`, `CreateTranslation/Scale/Rotation(degrees, center?)`,
  `operator *`, `TryInvert`, `Invert` (throws if singular), `Transform(PointD)`, `TransformVector`,
  `TransformBounds(RectD)`, `IsIdentity`.
- `enum PageRotation { None = 0, Rotate90 = 90, Rotate180 = 180, Rotate270 = 270 }` + `PageRotationExtensions`
  (`Add(int quarterTurnsClockwise)`, `ToDegrees`, `FromDegrees` normalising any multiple of 90).
- `enum ExifOrientation { Normal = 1, FlipHorizontal = 2, Rotate180 = 3, FlipVertical = 4, Transpose = 5,
  Rotate90Clockwise = 6, Transverse = 7, Rotate270Clockwise = 8 }` + helpers giving the pixel transform that
  normalises it and whether width/height swap.
- `enum LengthUnit { Pixels, Percent, Points, Inches, Centimeters, Millimeters }` and static `UnitConverter`
  (`ToPixels(value, unit, dpi, percentBasisPixels)`, `FromPixels(...)`, `PointsToPixels`, `PixelsToPoints`).

### 4.2 Coordinate mapping (`PreviewClone.Core.Coordinates`)
- `enum CoordinateSpaceKind { PdfPagePoints, ImagePixels, SceneWorldMeters }`.
- `sealed class ViewportTransform` — `Zoom` (1 = 100 %), `Pan` (PointD, DIPs), `CanvasRotationDegrees`
  (two-finger rotate), `RasterizationScale` (DPI scale); `Matrix2D ViewToScreen`.
- `interface IDocumentCoordinateMapper { CoordinateSpaceKind Space { get; } Matrix2D DocumentToScreen { get; }
  Matrix2D ScreenToDocument { get; } PointD ToScreen(PointD doc); PointD ToDocument(PointD screen);
  RectD ToScreen(RectD doc); RectD ToDocument(RectD screen); }`
- `PdfPageGeometry(RectD MediaBox, RectD? CropBox, PageRotation Rotation)` — effective box = CropBox ∩
  MediaBox (or MediaBox); `DisplaySizePoints` swaps W/H for 90/270.
- `PdfCoordinateMapper(PdfPageGeometry page, RectD pageSlotInView, ViewportTransform viewport)` — PDF user
  space (**bottom-left origin, y-up, 72 pt/in**, offset by the effective box origin, rotated by `/Rotate`
  clockwise on display) ↔ screen pixels. `pageSlotInView` is where the page's display rectangle sits in
  view DIPs (from the layout engine).
- `ImageCoordinateMapper(int pixelWidth, int pixelHeight, RectD placementInView, ViewportTransform viewport)`
  — **top-left origin, y-down, EXIF-normalised physical pixels**. `static class ImagePixelTransforms { Rotate(int
  quarterTurnsClockwise, w, h); Flip(FlipAxis, w, h); Crop(PixelRect); Resize(fromW, fromH, toW, toH) }` returns the
  `Matrix2D` a raster edit applies to pixel space (the App maps image markup through it in the same undo step).
- `SceneCoordinateMapper(Matrix4x4 view, Matrix4x4 projection, SizeD viewportPixels)` — right-handed metres;
  `Project(Vector3)` → screen, `Unproject(PointD, depth)` → world ray (M4 uses it; implement + test now, it is
  pure math).
- `sealed class PdfPageLayoutEngine` — computes page slots for `PdfLayoutMode`
  (ContinuousScroll / SinglePage / TwoPages) given page display sizes, spacing and viewport width; returns
  `IReadOnlyList<RectD>` and total content size. Pure + tested.

### 4.3 Session & documents (`PreviewClone.Core.Documents`, `PreviewClone.Core.Session`)
Base class `ObservableModel : INotifyPropertyChanged` with `SetProperty(ref field, value)`; collections are
`ObservableCollection<T>`.

- Enums: `DocumentKind { Pdf, Image, Scene3D }`, `SidebarMode { Hidden, Thumbnails, TableOfContents,
  HighlightsAndNotes, Bookmarks, ContactSheet, ObjectHierarchy, Cameras }`, `PersistenceMode { ExplicitSave,
  AutoSaveWithLocalSnapshots, CopyOnEditForked, ReadOnly }`, `PdfLayoutMode { ContinuousScroll, SinglePage,
  TwoPages }`, `OpenGroupingPolicy { GroupInOneWindow, SeparateWindows }`, `ScaleMode { PixelPerPoint,
  PhysicalSize }`, `RendererBackend3D { Direct3D12Pbr, OpenUsdStorm, Raytracer }`, `Format3D { Usd, Usda, Usdc,
  Usdz, Ply, Stl, Vdb, Gltf }`, `TransformGizmoMode { None, Translate, Rotate, Scale }`.
- `[Flags] enum DocumentCapabilities` — `None, MultiPage, MultiFrame, Rotate, Flip, Crop, Resize, AdjustColor,
  Markup, FormFill, Highlight, TextSearch, TextSelection, RemoveBackground, Redact, Encrypt, Hdr, Scene3D`.
  Drives toolbar enable/dim state (e.g. Remove Background dimmed when absent).
- `sealed class WindowSession : ObservableModel` — `WindowId`, `Hwnd` (nint), `Tabs`
  (`ObservableCollection<DocumentGroup>`), `ActiveGroupId`/`ActiveGroup`, `SidebarMode`, `IsMarkupToolbarOpen`,
  `IsFormFillingToolbarOpen`, `IsInspectorOpen`, `Compositor` (`CompositorState`).
- `sealed class CompositorState : ObservableModel` (ephemeral) — `IsForegroundActive`, `GlassPolicy`
  (`LiquidGlassPolicy`), `DisplayMaxHeadroom`, `CanvasScrollOffsetY`.
- `sealed record LiquidGlassPolicy(bool TransparencyEnabled, bool HighContrast, bool EnergySaver,
  float Intensity)` with `bool UseRefraction => TransparencyEnabled && !HighContrast && !EnergySaver` and
  `bool UseSolidFallback`.
- `sealed class DocumentGroup : ObservableModel` — `GroupId`, `Items`, `SelectedItemIds`
  (`ISet<Guid>` exposed read-only + `Select(id, SelectionModifier { Replace, Toggle, ExtendRange })`,
  `SelectAll`, `ClearSelection`, `SelectionChanged` event), `ActiveItemId`/`ActiveItem`, `Move(from, to)`,
  `Remove(id)`. Invariant: active item is always selected or selection is empty; removing the active item
  activates a neighbour.
- `sealed class PreviewDocument : ObservableModel` — `Id`, `FilePath?`, `DisplayName`, `Kind`,
  `PersistenceMode`, `Payload` (`MediaPayload`), `Overlay` (`IOverlaySceneGraph`), `Metadata`
  (`DocumentMetadata`), `UndoStack` (`UnifiedCommandStack`), `Capabilities`, `IsDirty` (mirrors the undo
  stack save point), `ViewState` (`DocumentViewState`, ephemeral), `EngineHandle` (`IAsyncDisposable?`,
  the engine-owned native handle). `IAsyncDisposable`.
- Payloads (`abstract class MediaPayload`; persistent document content only):
  - `sealed class PdfDocState` — `PageOrder` (`ObservableCollection<PdfPageRef>`), `CropBoxes`
    (`Dictionary<Guid, RectD>`), `StagedRedactions` (`ObservableCollection<RedactionRect>`), `Bookmarks`
    (`ObservableCollection<PdfBookmark>`), `Security` (`PdfSecurityInfo`), `HasLogicalPageLabels`.
  - `sealed record PdfPageRef(Guid Id, int SourcePageIndex, string? SourceFilePath, PdfPageGeometry Geometry,
    string? Label)`; `sealed record RedactionRect(Guid Id, Guid PageId, RectD BoundsInPagePoints)`;
    `sealed record PdfBookmark(Guid Id, Guid PageId, string Title, PointD? Location)`.
  - `sealed class ImageDocState` — `Frames` (`ObservableCollection<ImageFrameBuffer>`), `SourceFormatId`,
    `SourceHasAlpha`, `SourceProfile` (`ColorProfileInfo`), `SoftProofProfile?`, `IsHdrContent`,
    `PeakHeadroom`, `Adjustments` (`GpuAdjustmentStack`), `ActiveSelection` (`SelectionMask?`), `DpiX/DpiY`.
  - `sealed class Scene3DState` (M4 data only) — `SourceFormat`, `IsMultiLayerUsd`, `HasGaussianSplats`,
    `HasVolumetrics`, `UserCameras` (`CameraPrimSpec`), `StageUpAxis`, `MetersPerUnit`.
- Ephemeral view state (`abstract class DocumentViewState : ObservableModel` — `Viewport`
  (`ViewportTransform`), `ActiveIndex` (page/frame), `SelectedPageIds`, `ScrollOffset`):
  `PdfViewState` (`LayoutMode`, `UseDarkAppearance` — never persisted, forced off by print/export/copy
  pipelines via `PdfRenderPurpose`, `UseLogicalPageNumbers`, `NavigationHistory`
  (`NavigationStack<PdfDestination>`), `SearchQuery`); `ImageViewState` (`ActiveHdrHeadroom`,
  `SoftProofEnabled`); `Scene3DViewState` (`ActiveCameraPath = "/__ViewportPerspective__"`, `ActiveRenderer`,
  `Appearance` (`Viewport3DSettings`), `Animation` (`AnimationPlayback`), `GizmoMode`, `SelectedPrimPaths`).
- `sealed class NavigationStack<T>` — `Current`, `CanGoBack/Forward`, `Push` (truncates forward),
  `GoBack`, `GoForward`, `Clear`, capacity bound.
- Imaging DTOs: `enum PixelFormatKind { Bgra8Premultiplied, Bgra8Straight, Rgba16Float, Rgba32Float, Gray8 }`
  + `BytesPerPixel`; `sealed class ImageFrameBuffer` (`Width`, `Height`, `Stride`, `Format`, `Pixels`
  (`byte[]`), `DpiX/DpiY`, `FrameDelay` (`TimeSpan?`), `Clone()`, `static Create(...)`, row-span access,
  validation of stride ≥ width×bpp); `sealed record ColorProfileInfo(string Name, ColorSpaceKind Kind,
  byte[]? IccProfile)` with `ColorSpaceKind { Srgb, DisplayP3, AdobeRgb, Rec2020, LinearScRgb, Gray, Cmyk,
  Unknown }`; `sealed record GpuAdjustmentStack` (Exposure, Contrast, Highlights, Shadows, Saturation,
  Temperature, Tint, Sepia, Sharpness, LevelsBlack, LevelsGamma, LevelsWhite; `Identity`, `IsIdentity`);
  `abstract record SelectionMask(SelectionKind Kind, RectD Bounds)` with `RectSelection`,
  `EllipseSelection`, `PathSelection(IReadOnlyList<PointD> Points)`, `BitmapSelection(int Width, int Height,
  byte[] Alpha)` and `SelectionKind { Rectangle, Ellipse, Lasso, SmartLasso, InstantAlpha, Subject }`.
- 3D DTOs (declared now, used in M4): `Viewport3DSettings(Exposure, Gamma, PhotorealRendering, ShadowDistance)`
  with `IsShadowDistanceEnabled(RendererBackend3D)` and `IsRendererSelectable`; `CameraPrimSpec(Path, Kind
  {Standard, Immersive}, FocalLengthMm, VerticalAperture, ResolutionWidth, ResolutionHeight, Ipd,
  ConvergenceDistance, IsLocked)`; `AnimationPlayback(CurrentTime, StartTime, EndTime, IsPlaying, PlayOnce)`.
- `sealed class DocumentMetadata : ObservableModel` — `Entries` (`ObservableCollection<MetadataEntry>`),
  `Keywords` (`ObservableCollection<string>`), `AltText`, `Location` (`GeoLocation?`), `FileSizeBytes`,
  `PixelWidth/Height`, `PageCount`, `ColorSpace`; `sealed record MetadataEntry(MetadataNamespace Namespace,
  string Key, string DisplayName, string? Value, bool IsEditable)` with `MetadataNamespace { General, Exif,
  Tiff, Iptc, Gps, Xmp, Pdf, Icc }`; `readonly record struct GeoLocation(double Latitude, double Longitude,
  double? Altitude)`.
- PDF security DTOs: `[Flags] enum PdfPermissions { None, Print, PrintHighQuality, Copy, Annotate, FillForms,
  Assemble, Modify, ExtractForAccessibility, All }`; `sealed record PdfSecurityInfo(bool IsEncrypted,
  bool HasOpenPassword, bool HasOwnerPassword, PdfPermissions Permissions, string? EncryptionMethod)`;
  `sealed record PdfEncryptionOptions(string? OpenPassword, string? OwnerPassword, PdfPermissions Allowed)`
  (AES-256 only).

### 4.4 Commands & batch (`PreviewClone.Core.Commands`)
- `enum CommandCategory { Structural, Raster, Color, Vector, Scene3D, Metadata, Selection }`.
- `interface IDocumentCommand { string Description { get; } CommandCategory Category { get; }
  ValueTask ExecuteAsync(CancellationToken ct); ValueTask UndoAsync(CancellationToken ct);
  bool TryMergeWith(IDocumentCommand next); }` — `TryMergeWith` coalesces continuous edits (slider drags,
  handle drags) into one undo step; default `false`.
- `abstract class DocumentCommand : IDocumentCommand` convenience base; `sealed class DelegateCommand`
  (execute/undo lambdas, sync or async); `sealed class PropertyChangeCommand<T>` (getter/setter, old/new,
  merge key + merge window); `sealed class CompositeCommand` (children in order; undo in reverse; if child *k*
  fails during execute, already-executed children 0..k-1 are undone and the exception is rethrown).
- `sealed class UnifiedCommandStack` — `ExecuteAsync(cmd)`, `UndoAsync()`, `RedoAsync()`, `CanUndo`,
  `CanRedo`, `UndoDescription`, `RedoDescription`, `IsDirty`, `MarkSaved()`, `Clear()`, `Capacity` (default
  200; overflow drops oldest and makes the save point unreachable ⇒ dirty), `BeginTransaction(description)`
  → `CommandTransaction : IAsyncDisposable` (`CommitAsync`, `RollbackAsync`; nested transactions flatten into
  the outermost), `StateChanged` event, `IsBusy`. All operations are serialised (`SemaphoreSlim`); a command
  that throws during execute is **not** pushed and redo history is left intact.
- Batch routing: `enum BatchScope { ActiveItem, SelectedItems, SelectedPages }`;
  `interface IBatchableAction { string Name; bool AppliesTo(PreviewDocument doc);
  ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds,
  CancellationToken ct); }`; `sealed class BatchCommandRouter` — resolves targets from a `DocumentGroup` +
  view state (multi-selected sidebar items ⇒ one command per document pushed onto **that document's own
  stack**; multi-selected pages inside one PDF ⇒ one composite command on that document) and returns
  `BatchResult` (per-item `Succeeded/Skipped/Failed(Exception)`). Never throws for a single item failure.

### 4.5 Ports (interfaces implemented by other layers) — `PreviewClone.Core.Abstractions.*`
- **Engines** (`.Engines`): `interface IDocumentEngine { DocumentKind Kind; IReadOnlyCollection<string>
  SupportedExtensions; bool CanOpen(string extension, ReadOnlySpan<byte> header);
  Task<PreviewDocument> OpenAsync(DocumentSource source, DocumentOpenOptions options, CancellationToken ct); }`;
  `abstract record DocumentSource` (`FileDocumentSource(string Path)`, `StreamDocumentSource(Stream, string
  NameHint)`, `BitmapDocumentSource(ImageFrameBuffer Bitmap, string NameHint)` for clipboard/screenshot);
  `sealed record DocumentOpenOptions(string? Password = null, PersistenceMode? PersistenceOverride = null)`;
  `interface IDocumentEngineRegistry { IDocumentEngine? Resolve(string path, ReadOnlySpan<byte> header);
  IReadOnlyList<IDocumentEngine> Engines; }` + `DocumentEngineRegistry` default implementation in Core;
  `sealed class PasswordRequiredException`.
- **PDF** (`.Pdf`): `interface IPdfEngine : IDocumentEngine` with
  `IPdfDocumentHandle GetHandle(PreviewDocument doc)`; `interface IPdfDocumentHandle : IAsyncDisposable`:
  `PageCount`, `GetPageGeometryAsync(int)`, `GetPageLabelAsync(int)`, `RenderAsync(PdfRenderRequest)` →
  `ImageFrameBuffer` (BGRA8 premultiplied), `GetPageTextAsync(int)`, `SearchAsync(string, PdfSearchOptions)`
  → `IReadOnlyList<PdfSearchHit>` (page index, char range, `IReadOnlyList<RectD>` quads in page points,
  excerpt), `GetOutlineAsync()` → `IReadOnlyList<PdfOutlineNode>` (title, page index, children),
  `GetLinksAsync(int)` → `PdfLinkInfo` (bounds, internal destination or URI), `GetFormFieldsAsync(int)` →
  `PdfFormFieldInfo`, `GetAnnotationsAsync(int)` → `AnnotationRecord`, `GetSecurityAsync()`,
  `GetTextCharIndexAtAsync(int page, PointD pt)`, `GetTextRectsAsync(int page, int start, int count)`.
  `sealed record PdfRenderRequest(int PageIndex, double PixelsPerPoint, PixelRect? Tile, PdfRenderFlags Flags,
  PdfRenderPurpose Purpose)`; `[Flags] PdfRenderFlags { None, Annotations, LcdText, Grayscale, NoSmoothText,
  NoSmoothImage, NoSmoothPath, FormFields, HideOverlayMarkup }` (`HideOverlayMarkup` + `Annotations`: the engine skips
  the markup subtypes the vector overlay draws itself, all but stamps; `PdfRenderRequest.CanvasDisplayFlags` = display
  flags + that, used for canvas tiles only); `enum PdfRenderPurpose { Display, Thumbnail, Print, Export,
  Clipboard }` (Dark Appearance is applied only for `Display`/`Thumbnail`).
  `interface IPdfStructureEditor`: `ReorderPagesAsync(handle, IReadOnlyList<int> newOrder)`,
  `DeletePagesAsync`, `InsertBlankPageAsync(handle, int index, SizeD sizePoints)`,
  `InsertPagesFromFileAsync(handle, int index, string path, IReadOnlyList<int>? pages, string? password)`,
  `RotatePagesAsync(handle, IReadOnlyList<int> pages, int quarterTurnsClockwise)`,
  `SetCropBoxAsync(handle, IReadOnlyList<int> pages, RectD? cropBoxPoints)` (null clears),
  `ExtractPagesAsync(handle, IReadOnlyList<int> pages, string outputPath)`,
  `WriteAnnotationsAsync(handle, int page, IReadOnlyList<AnnotationRecord>)` (differential: annotations whose identity
  — GUID `/NM`, else a private `/PreviewCloneId` stamped on first read — and content match are left untouched, so
  foreign appearance streams, replies and unmodelled keys survive; only removed/changed/new records are written),
  `SaveAsync(handle, string outputPath, PdfSaveOptions)`; `sealed record PdfSaveOptions(bool Incremental =
  false, bool FlattenAnnotations = false, PdfEncryptionOptions? Encryption = null, bool Linearize = false)`;
  `interface IPdfSecurityService { bool IsAvailable; string? UnavailableReason; EncryptAsync(...);
  DecryptAsync(...) }` (QPDF-backed).
  `interface IPdfDocumentFactory { Task CreateFromImagesAsync(IReadOnlyList<ImageFrameBuffer> pages,
  string outputPath, double dpi, CancellationToken ct); Task CreateBlankAsync(string outputPath, SizeD
  pageSizePoints, int pageCount, CancellationToken ct); }` (image → PDF export, Export as PDF).
- **Annotations exchange DTO** (`.Annotations`): `sealed record AnnotationRecord(Guid Id, AnnotationKind Kind,
  int PageIndex, RectD Bounds, ColorRgba Stroke, ColorRgba? Fill, double StrokeWidth, string? Contents,
  string? Author, DateTimeOffset? Modified, IReadOnlyList<IReadOnlyList<PointD>>? InkPaths,
  IReadOnlyList<PointD>? Vertices, IReadOnlyList<RectD>? QuadRects, bool IsOpen)`;
  `enum AnnotationKind { Highlight, Underline, StrikeOut, Ink, Line, Arrow, Square, Circle, Polygon, FreeText,
  Note, Stamp, Redact }`; `readonly record struct ColorRgba(byte R, byte G, byte B, byte A)` with named
  highlight presets (yellow, green, blue, pink, purple).
- **Overlay** (`.Overlay`): `interface IOverlaySceneGraph { int Count; bool IsEmpty; event EventHandler?
  Changed; IReadOnlyList<AnnotationRecord> ToAnnotationRecords(); void LoadFrom(IEnumerable<AnnotationRecord>);
  void Clear(); }`, `interface IOverlaySceneGraphFactory { IOverlaySceneGraph Create(DocumentKind kind); }` and
  `interface IOverlayRasterizer { bool HasMarkup(PreviewDocument, int frameIndex); Task<ImageFrameBuffer>
  RasterizeAsync(PreviewDocument, int frameIndex, ImageFrameBuffer frame, CancellationToken) }` (image markup is
  burned into the pixels Export writes on Save / Export, SPEC §5; the frame index is the overlay page index; the
  App implements it with Win2D, Export takes it as an optional constructor port and writes bare frames without it).
- **Imaging** (`.Imaging`): `static class WellKnownFormatIds` — the **only** format identifiers any layer
  may use: `Jpeg = "jpeg"`, `Png = "png"`, `Tiff = "tiff"`, `Gif = "gif"`, `Bmp = "bmp"`, `Ico = "ico"`,
  `Heic = "heic"`, `WebP = "webp"`, `Jpeg2000 = "jpeg2000"`, `OpenExr = "openexr"`, `RadianceHdr = "hdr"`,
  `Psd = "psd"`, `Tga = "tga"`, `JpegXr = "jpegxr"`, `Dds = "dds"`, `Raw = "raw"`, `Pdf = "pdf"`;
  `enum CodecTier { Standard, Extended }`; `sealed record ImageFormatDescriptor(string
  Id, string DisplayName, IReadOnlyList<string> Extensions, CodecTier Tier, bool CanDecode, bool CanEncode,
  bool SupportsAlpha, bool SupportsQuality, bool SupportsMultiFrame, IReadOnlyList<int> BitDepths,
  bool SupportsHdr)`; `interface IImageCodecRegistry { IReadOnlyList<ImageFormatDescriptor> Formats;
  ImageFormatDescriptor? FindByExtension(string); ImageFormatDescriptor? Sniff(ReadOnlySpan<byte>);
  Task<DecodedImage> DecodeAsync(Stream, string? formatHint, CancellationToken);
  Task EncodeAsync(IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions, CancellationToken); }`;
  `sealed record DecodedImage(IReadOnlyList<ImageFrameBuffer> Frames, ImageFormatDescriptor Format,
  ExifOrientation OriginalOrientation, bool HasAlpha, bool IsHdr, double PeakHeadroom, ColorProfileInfo
  Profile) { bool HasGainMap { get; init; } }` (frames already orientation-normalised; `HasGainMap` reports a
  detected-and-ignored HDR gain map, M2); `sealed record ImageEncodeOptions(string FormatId,
  double Quality = 0.9, bool IncludeAlpha = true, int BitDepth = 8, double? DpiX = null, double? DpiY = null,
  ColorProfileInfo? Profile = null)`; `enum ResampleFilter { NearestNeighbor, Bilinear, Bicubic, Lanczos }`;
  `enum FlipAxis { Horizontal, Vertical }`; `interface IImageTransformService { Crop(ImageFrameBuffer,
  PixelRect); Rotate90(ImageFrameBuffer, int quarterTurnsClockwise); Flip(ImageFrameBuffer, FlipAxis);
  Resize(ImageFrameBuffer, int w, int h, ResampleFilter); ConvertFormat(ImageFrameBuffer, PixelFormatKind) }`
  (all return new buffers); `sealed class AdjustSizeCalculator` (pure; in Core) — inputs: source pixel size,
  source DPI, requested width/height + `LengthUnit`, resolution, `ScaleProportionally`, `Resample`, fit
  preset → `AdjustSizeResult` (target pixels, target DPI, print size in inches, estimated uncompressed bytes);
  with `Resample=false` pixel dimensions are fixed and only DPI changes; `static ScaleLikeReference(result, refW, refH,
  w, h)` applies a reference image's factors to another batch member (keeps its aspect); `interface IAlphaGuardrail {
  AlphaGuardrailDecision Evaluate(PreviewDocument doc, CommandCategory op); AlphaGuardrailDecision
  Evaluate(PreviewDocument doc, CommandCategory op, bool introducesTransparency) /* default method: false →
  NotRequired */ }` → `NotRequired |
  RequiresConversionToPng(string reason)`; default `AlphaGuardrail` in Core uses `ImageDocState.SourceFormatId`
  and the codec registry's `SupportsAlpha`.
- **Rendering** (`.Rendering`): `interface IGpuDeviceProvider : IDisposable { GpuAdapterInfo Adapter; bool
  IsWarp; event EventHandler? DeviceLost; }`; `sealed record GpuAdapterInfo(string Description, long
  DedicatedVideoMemory, bool IsSoftware, string FeatureLevel)`; `interface ICanvasRenderer : IDisposable`
  (one per window) — `nint SwapChainHandle` (an `IDXGISwapChain1*` the App attaches via
  `ISwapChainPanelNative.SetSwapChain`), `Resize(int pixelWidth, int pixelHeight, float compositionScaleX,
  float compositionScaleY)`, `SetBackdropColor(ColorRgba)`, `SetScene(CanvasScene)`, `RenderFrame()`,
  `ReadbackCanvas()` → `ImageFrameBuffer` (tests/screenshots), `CanvasOutputMode { Sdr8, ScRgbFp16 }`;
  `sealed class CanvasScene` — ordered `CanvasLayer`s: `CanvasTileLayer` (stable `TileKey` + `ImageFrameBuffer`
  + destination `RectD` in view DIPs), plus the `ViewportTransform`; renderers cache uploaded tiles by key;
  `interface ICanvasRendererFactory { ICanvasRenderer Create(); }`.
- **Metadata** (`.Metadata`): `interface IMetadataService { Task<DocumentMetadata> ReadAsync(string path,
  CancellationToken); Task RemoveLocationAsync(string path, CancellationToken); Task WriteKeywordsAsync(string
  path, IReadOnlyList<string>, CancellationToken); Task WriteAltTextAsync(string path, string?, CancellationToken); }`;
  `interface IWindowsSearchKeywordService` (System.Keywords via the Windows property system);
  `enum InspectorTab { General, MoreInfo, Keywords, Annotations, Crop, Object3D, Material3D, Camera3D }`;
  `interface IInspectorSectionProvider { InspectorTab Tab; bool AppliesTo(PreviewDocument); 
  IReadOnlyList<InspectorField> Build(PreviewDocument, DocumentViewState?) }`; `sealed record InspectorField(
  string Label, string? Value, bool IsEditable, string? Group)`; `sealed class CropTelemetry` (pure: selection
  rect in document units → Left/Top/Width/Height in any `LengthUnit` given DPI).
- **Export** (`.Export`): `sealed record ExportFormatInfo(string Id, string DisplayName, string Extension,
  CodecTier Tier, DocumentKind[] SourceKinds, bool SupportsQuality, bool SupportsAlpha, int[] BitDepths,
  bool SupportsDpi, bool IsPdf)`; `enum PdfExportFilter { None, ReduceFileSize, BlackAndWhite, Sepia, BlueTone,
  Lightness, PdfX3 }`; `sealed record ExportJobSpec(PreviewDocument Document, string FormatId, string
  OutputPath, double Quality = 0.85, bool IncludeAlpha = true, int BitDepth = 8, double? Dpi = null,
  PdfExportFilter PdfFilter = None, PdfEncryptionOptions? Encryption = null, IReadOnlyList<int>? PageIndices
  = null)`; `sealed record BatchExportSpec(IReadOnlyList<PreviewDocument> Documents, string FormatId, string
  OutputFolder, ExportJobSpec Template, FileNameConflictPolicy Conflict)`; `interface IExportService {
  IReadOnlyList<ExportFormatInfo> GetFormats(DocumentKind source, bool includeExtended);
  Task<long> EstimateSizeAsync(ExportJobSpec, CancellationToken); Task<ExportResult> ExportAsync(ExportJobSpec,
  IProgress<double>?, CancellationToken); Task<BatchExportResult> ExportBatchAsync(BatchExportSpec,
  IProgress<double>?, CancellationToken); }`.
- **Persistence** (`.Persistence`): `interface IDocumentPersistenceService { Task SaveAsync(PreviewDocument,
  CancellationToken); Task SaveAsAsync(PreviewDocument, string path, CancellationToken); Task
  RevertAsync(PreviewDocument, CancellationToken); }`; `interface IVersionStore` (**M3**, implemented by `.Versioning`) —
  `SnapshotAsync(string path, string reason)`, `ListAsync(string path)`, `RestoreAsync(VersionId, string
  targetPath)`; `interface IFileIdentityService` (**M3**) — NTFS File ID lookup.
- **Preferences** (`.Preferences`): `sealed record PreviewPreferences` with the spec fields
  (`ColorRgba WindowBackdropColor`, image/PDF/3D panes, `DefaultSaveBehavior`, `LiquidGlassIntensity`
  clamped 0..1, `PdfAddAuthorName`, `AnnotationAuthorName`) + `Default`; `interface IPreferencesStore {
  PreviewPreferences Current; event EventHandler<PreviewPreferences>? Changed; Task LoadAsync(); Task
  SaveAsync(PreviewPreferences); }` + `JsonPreferencesStore(string filePath)` in Core (System.Text.Json,
  atomic write via temp file + `File.Move(overwrite: true)`, corrupt file ⇒ defaults + logged).
- **AI** (`.Vision`, **M3**, implemented by `PreviewClone.Vision`; `NullVisionService` remains for tests): `enum VisionCapability { TextRecognition, ForegroundExtraction,
  ObjectExtraction, ImageDescription, FormLayoutDetection }`, `enum VisionTier { Unavailable, NpuNative,
  DirectMlFallback, CpuFallback }`, `interface IVisionService { Task<VisionReadiness> GetReadinessAsync(
  VisionCapability); … }` + `NullVisionService` (reports `Unavailable`).
- **3D** (`.Scene3D`, **M4: declared only**): `interface IScene3DEngine : IDocumentEngine` +
  `NullScene3DEngine` is **not** registered (no 3D extensions claimed until M4).

## 5. Layer responsibilities for Milestone 1

| Project | M1 deliverable |
|---|---|
| Core | Everything in §4, fully implemented where pure logic, with unit tests (commands, batch router, coordinate mappers, layout engine, units, adjust-size, navigation, selection, preferences, crop telemetry). |
| Pdf | `PdfiumNative` bindings, `PdfiumWorker`, `PdfiumEngine : IPdfEngine`, `PdfiumDocumentHandle`, `PdfiumStructureEditor : IPdfStructureEditor` (import/delete/move/rotate/crop-box/blank page/save via `FPDF_SaveAsCopy`), `QpdfSecurityService : IPdfSecurityService` (dynamic load; `IsAvailable=false` when DLL absent). Tests build their own PDFs. |
| Imaging | `ImageCodecRegistry` (WIC standard tier + Magick extended tier, sniffing), decode to `ImageFrameBuffer` with EXIF normalisation, GIF coalescing & TIFF page unpacking, `ImageTransformService`, `ImageEngine : IDocumentEngine`, encoders, alpha detection. |
| Rendering | `D3D12DeviceProvider` (hardware → WARP), `D3D12CanvasRenderer` (offscreen FP16 canvas, tile upload cache, DXC-compiled SM 6.0 textured-quad shader, composition swap chain FP16 scRGB with BGRA8 fallback, readback). `DxgiOutputLocator` (max-intersection monitor pick; HDR telemetry consumed in M2). WARP-based tests. |
| Overlay | `OverlaySceneGraph : IOverlaySceneGraph`, shape model (all spec shapes + text box, sticky note, loupe, highlight mask, staged redaction), `HandleKind { Bounds (blue), Parametric (green) }`, handle layout + drag math, hit testing, sketch recogniser (line/arrow/rect/oval/polygon/star snap + revert to raw), undoable `IDocumentCommand`s, `AnnotationRecord` conversion. |
| Metadata | `MetadataService` (MetadataExtractor read; Magick.NET EXIF/XMP/IPTC write for remove-GPS, keywords, alt-text), `WindowsSearchKeywordService`, inspector section providers for General / More Info / Keywords / Annotations / Crop. |
| Export | `ExportService` (format catalog standard vs Alt-extended, single + batch export via ports, size estimation by encoding to a counting stream, conflict policy, PDF export via `IPdfStructureEditor.SaveAsync`; PDF filters other than None return NotSupported until M2). |
| App | WinUI 3 shell per SPEC §3 **and the binding look in [design/VISUAL-SPEC.md](design/VISUAL-SPEC.md)** (owner-supplied macOS reference screenshots) using M1 fallbacks for glass (Acrylic/solid capsule brushes, refraction pass is M2), single unified 52 DIP title/toolbar row, TabView strip below it only when a window has 2+ tabs, hidden Alt-revealed menu bar, flush full-height sidebar with Thumbnails/TOC/Highlights & Notes/Bookmarks/Contact Sheet modes, SwapChainPanel canvas hosting `ICanvasRenderer`, floating capsule toolbar (all groups, Alt-flip rotate, collapsing search), Markup toolbar, Inspector window (Ctrl+I), Settings window (4 panes), open/drag-drop/New from Clipboard, Adjust Size dialog, Export dialog (Alt unlocks extended formats; batch when multi-selected), keyboard accelerators, transparency/high-contrast/energy-saver fallbacks. |

## 6. Milestone guardrail
Milestone 2 (refraction shader, OKLCH dark appearance, permanent redaction scrubber, HDR focus gate, Adjust Color) was
approved on 2026-12-04 — see §7 and [M2-DESIGN.md](M2-DESIGN.md). Milestone 3 (two-tier on-device AI, Live Text, Remove
Background / Copy Subject, Alt-Text, Forms & AutoFill, Signature Vault, Version Store / Revert / Auto-Save) was approved on
2026-12-07 — see §9 and [M3-DESIGN.md](M3-DESIGN.md) (binding). **Milestone 4 (3D OpenUSD engine built from source,
Gaussian splats, volumes, D3D12 PBR + OpenUSD Storm + DXR raytracer without Embree, viewport/selection/gizmos, Object
Hierarchy/Cameras sidebar, 3D Inspector tabs, 3D export) was approved on 2026-12-14** — see §10 and
[M4-DESIGN.md](M4-DESIGN.md) (binding). Until a 3D feature lands, its UI entry point stays present but disabled with a
tooltip naming the reason.

## 7. Milestone 2 contracts

Binding decisions: [M2-DESIGN.md](M2-DESIGN.md). Everything below is additive to §4 (no M1 member renamed or removed) and
pure where it is maths; shaders are tested on WARP against these CPU references.

- **`PreviewClone.Core.Color`** (pure maths):
  - `LinearRgb`, `OkLab`, `OkLch` — colour value types (linear sRGB primaries, unbounded; OKLCH hue in degrees).
  - `ColorSpaces` — exact sRGB transfer (sign-symmetric, extended past 1), 8-bit LUT, linear sRGB ↔ OKLab (Ottosson
    matrices) ↔ OKLCH, `FitChromaToSrgbGamut` (constant L and hue).
  - `DarkAppearanceParameters` (PaperL ≈ 0.235 = `#1E1E1E`, InkL ≈ 0.946 = `#EDEDED`, ChromaScale) and
    `DarkAppearanceMath` — `L' = PaperL + (InkL − PaperL)(1 − L)`, hue kept, chroma gamut-fitted; `ApplyToTile` mixes
    with the photo mask in linear light.
  - `ImageContentClass` + `ImageContentClassifier` (`ImageContentStatistics`) — Hasler–Süsstrunk colourfulness, luma
    entropy and extremes share with documented constant thresholds.
  - `PhotoMaskRasterizer` — exact-area anti-aliased Gray8 mask of ContinuousTone `PdfImageRegion` quads for one tile
    (bucket 3 additions below).
  - `GainMapChannel`, `GainMapMetadata` (GainMapMin/Max and HdrCapacityMin/Max stored **log2**, as XMP `hdrgm:` and
    ISO 21496-1 store them; `PeakHeadroom = 2^HdrCapacityMax`), `GainMapImage` (map + metadata + encoded bytes for
    lossless re-mux) and `GainMapMath` (`Weight`, `LogBoost`, `Apply`, bilinear `Sample`).
  - `AdjustmentMath` — per-pixel reference of `GpuAdjustmentStack`; order gain map → sharpen (3×3 binomial unsharp) →
    levels → exposure → white balance → highlights/shadows → contrast → saturation → sepia; nothing clamps above 1.0.
- **Imaging** (`.Imaging`): `ImageHistogram` (256 bins R/G/B/luminance in the encoded domain + above-1.0 counts;
  `Compute`, `SuggestLevels` = 0.5 %/99.5 % percentiles + median-to-0.5 gamma clamped to [0.5, 2]), `LevelsSuggestion`,
  `IImageAdjustmentProcessor` and the CPU reference/fallback `CpuImageAdjustmentProcessor`; `DecodedImage.GainMap`,
  `ImageEncodeOptions.GainMap` and `ImageDocState.GainMap`.
- **PDF** (`.Pdf`): `PdfImageRegion` and `IPdfDocumentHandle.GetImageRegionsAsync` (default member: no images);
  `RedactionOptions` (+ `PageOrder` to resolve `RedactionRect.PageId`), `RedactionReport`, `IPdfRedactionService`;
  `PdfSaveOptions.Sanitize`.
- **Rendering** (`.Rendering`): `HdrDisplayInfo` (`MaxHeadroom`), `IHdrDisplayService`, `HdrPresentationState`;
  `GlassCapsuleKind`, `GlassCapsule`, `GlassScene` (`ScrollEdgeFactor`), `GlassLuminanceSample`; `CanvasTileLayer`
  init properties `DarkAppearance`, `PhotoMask`, `Adjustments`, `GainMap` (null = stage off); `ICanvasRenderer.SetHdrState`,
  `SetGlassScene` and `GlassLuminanceSampled` as **default interface members that no-op** — the Rendering renderer
  overrides them.
- **Integration additions (M2 integrate step, from layer change requests)** — all additive:
  - `GlassScene.AccentColor` (`ColorRgba?`, null = renderer default `GlassScene.DefaultAccentColor` #0078D4) carries the
    Windows `SystemAccentColor` for accent-filled capsules; `ICanvasRenderer.PollGlassLuminance()` (default member, returns
    false) delivers finished luminance readbacks for on-demand hosts without rendering.
  - `ExportHdrSupport` (+ `PreservesHdr`/`LosesHdr`) moved from Export to `Core.Abstractions.Export`;
    `IExportService.GetHdrSupport(document, formatId, bitDepth)` default member (NotApplicable), implemented by Export.
  - `DocumentSaveResult` (path, written, `RedactionReport?`, reloaded, HDR support) moved from Export to
    `Core.Abstractions.Persistence`; `IDocumentPersistenceService.SaveDocumentAsync` / `SaveDocumentAsAsync` default members
    (call SaveAsync/SaveAsAsync, report a plain write), implemented by Export, so the App needs no concrete casts.
  - `CanvasTileLayer.PhotoMask` is sampled in normalized tile coordinates (same-size mask = exact CPU reference).
  - Imaging registers `CpuImageAdjustmentProcessor` as the `IImageAdjustmentProcessor` fallback; Rendering replaces it with
    `GpuImageAdjustmentProcessor` (which itself falls back to the CPU path on GPU failure).
- **Fix-step additions (M2 review findings)**:
  - `IPdfRedactionService.RedactToFileAsync(handle, redactions, options, outputPath, ct)` — the **save path** for staged
    redactions: redacts a private copy of the open document (current unsaved state, opened with its password), writes it
    sanitized and checks the written bytes; the open document is never scrubbed, so a failed or cancelled write changes
    nothing. `ApplyAsync` (scrub the open document; caller saves with `PdfSaveOptions.Sanitize`) remains for the editor.
  - `IPdfDocumentHandle.OpenPassword` (default member, null) — the reload after a redaction save / revert reopens an
    encrypted file with the same password.
  - `GainMapChannel.MaxLog2Boost` / `GainMapMetadata.MaxLog2Headroom` (16 stops): larger `GainMapMin/Max` or
    `HdrCapacityMax` are rejected by the constructors, so malformed Ultra HDR / ISO metadata falls back to the SDR base
    instead of producing an infinite peak headroom.
- **Owner decisions 2026-12-07 (M2-DESIGN §3 bucket 3, §4 "Export scrubs too")** — all additive:
  - `ImageContentClass.ChromaticFill` (appended; never returned by `ImageContentClassifier`) and `PdfFillRule { NonZero,
    EvenOdd }`; `PdfImageRegion` init properties `Outline` (closed rings in page points), `FillRule`, `Clip` (page-space
    bounds; image regions may carry one too), plus `KeepsOriginalColors` and `FromOutline(...)` (positional constructor and
    `FromQuad` unchanged). `IPdfDocumentHandle.GetImageRegionsAsync` now also returns ChromaticFill regions in painting
    order — callers select by `Class`/`IsPhoto`/`KeepsOriginalColors`, never assume an image.
  - `DarkAppearanceParameters.PreserveChromaticFills` (true), `ChromaticFillMinChroma` (0.035),
    `ChromaticFillMinAreaFraction` (0.0005), `ChromaticFillMaxAreaFraction` (0.6); `ChromaticFillClassifier` (`Chroma`,
    `IsChromatic` with alpha ≥ 0.5, `IsAreaInRange`, `Qualifies`, fill-rule-correct clipped `FillArea`).
  - `PhotoMaskRasterizer.IsKept(region, parameters)` (photos, and chromatic fills while preserved),
    `Rasterize(..., DarkAppearanceParameters)` (the 4-argument overload uses Default) with an anti-aliased polygon path
    (non-zero/even-odd, region clip, tile clip), and `SnapRectangularFills` (masks of axis-aligned rectangles snapped the
    way PDFium fills them, so preserved boxes show no edge fringe).
  - `ExportResult.RedactionReport` (+ `HasRedactionWarnings`): the scrubber's report when a PDF with staged redactions was
    exported (the export is redacted; the open document never is).
  - Dark-aware highlight screen compositing (finish step, M2-DESIGN §3): `CanvasHighlightLayer(Quads, Color)` (+ `ItemId`,
    `EffectiveAlpha`, `GetBounds`) — convex quads in view DIPs whose union is screen-blended in display-referred space into
    everything before it in `CanvasScene.Layers`; `CanvasHighlightMath` (CPU reference: 16-sample pattern
    `SampleOffsets`, `CoverageMask`/`UnionMask`/`Coverage`, `ScreenEncoded`, `BlendLinear`, `Apply` for FP16 canvases and
    BGRA thumbnails); `ICanvasRenderer.SupportsHighlightLayers` (default member, `false`; the D3D12 renderer returns true when
    the device has output-merger logic ops). Overlay: `DarkHighlightFill.TryCreate` extracts the quads of a dark-aware
    highlight primitive. App: `ICanvasHighlightProvider` (implemented by the Win2D presenter).
- **Session**: `HdrHeadroomController` — foreground/key-gated headroom state machine with an injectable `TimeProvider`,
  200 ms smoothstep ramps that retarget from the current value (no jumps), `Current`, `IsRamping`, `Changed`.

## 8. Implementation notes (fix step)

- **Markup follows geometry edits.** The App wraps every page/pixel geometry command in `OverlayFollowCommand`
  (`src/PreviewClone.App/Services/OverlayFollow.cs`): PDF items carry `PageId` (stamped at open by
  `OverlayPageTracking.Attach`, resolved through the document's current payload) and are re-indexed with
  `OverlaySceneGraph.SyncPageIndices` after reorder/insert/delete (items on deleted pages are removed); image items are
  mapped through `ImagePixelTransforms`. Undo restores the overlay snapshot. Inserting another PDF imports the inserted
  pages' annotations into the overlay. Page deletion uses the engine's snapshot-undo `PdfDeletePagesCommand`.
- **No double painting.** Canvas tiles use `PdfRenderRequest.CanvasDisplayFlags`; thumbnails, slideshow, print and
  export keep the full annotation rendering. `PreservedAnnotationItem`s (stamps and other records the overlay cannot
  edit) are painted by PDFium only.
- **Save keeps foreign data.** PDF annotation writes are differential (see `WriteAnnotationsAsync`); image Save splices
  the original metadata (JPEG, PNG, GIF, WebP, TIFF, PSD) into the re-encoded file (`Export/IO/*MetadataCarrier`,
  Orientation reset to 1). Files with picture data the document does not hold are never saved over (`ProtectedFilePolicy`). Atomic commits flush to disk and replace the target with `File.Replace`.
- **Staged redactions** (M1) were written as outlined `/Square` annotations with a private kind (such files still open
  as staged boxes). Since M2 they are never written as annotations: Save, Export, Print and page drag-out apply them
  permanently through `IPdfRedactionService.RedactToFileAsync` (M2-DESIGN §4).

## 9. Milestone 3 contracts and projects

Binding decisions: [M3-DESIGN.md](M3-DESIGN.md) (read §0 ground rules: no model/binary downloads during development, ONNX
paths tested with hand-built models, no webcam/microphone, fake personal data only). Everything below is additive to §4/§7
(no M1/M2 member renamed or removed; new members of existing interfaces are default members where an implementation
already existed). Pure logic is fully implemented and tested in `tests/PreviewClone.Core.Tests/M3`.

**New projects** (each with one DI entry point and a `tests/PreviewClone.<X>.Tests` project; App references all three):

```
Core  ←  Vision      (Windows TFM; Microsoft.ML.OnnxRuntime.DirectML)  AddPreviewCloneVision()      skeleton: NullVisionService
Core  ←  Versioning  (Windows TFM; Microsoft.Data.Sqlite)               AddPreviewCloneVersioning()  skeleton: NullVersionTracker
Core  ←  Vault       (Windows TFM; BCL crypto + DPAPI via P/Invoke)     AddPreviewCloneVault()       skeleton: registers nothing
```
The §2 dependency rule applies unchanged: the three projects depend only on Core + their packages, never on each other or
on other engines (Vision reaches PDF pages only through `IPdfDocumentHandle`; Export/App reach the new layers only through
Core ports). Registrations use `TryAdd*` so a later real implementation replaces the skeleton defaults.

**Geometry** (`Core.Geometry`): `QuadD` (rotated word/line boxes: `Bounds`, `Contains`, `DistanceTo`, `Slice`, `Transform`,
`AngleDegrees`) · `CubicBezier` (`Evaluate`, derivatives, `Line`, Wang-bounded `Flatten`) · `BezierContour` (validated closed
contiguous contour, non-zero winding, `FromPolygon`, `Flatten`, `SignedArea`, `Transform`, `Reverse`).

**Vision** (`Abstractions.Vision`): `VisionCapability.TextSummarization` · `VisionReadiness` init `RequiresDownload`,
`DownloadSizeBytes`, `ModelId`, `Licence` · `IVisionService` default members (throw `NotSupportedException`)
`RecognizeTextAsync`, `ExtractForegroundAsync`, `ExtractObjectAsync`, `DescribeImageAsync`, `DetectFormFieldsAsync`,
`SummarizeAsync` + event `ReadinessChanged` (`VisionReadinessChangedEventArgs`) · `OcrOptions`, `OcrResult` → `OcrLine` →
`OcrWord` (quads in source pixels; `FilterByConfidence`) · `AlphaMask` (Gray8, 255 = subject; `Coverage`, `GetBounds`,
`IntersectionOverUnion`, `ToSelection`) · `ForegroundOptions`, `ObjectPrompt`, `FormDetectOptions`, `DetectedFormField` +
`DetectedFormFieldKind` · `AiDownloadConsent` · `IModelManager` + `ModelDescriptor` (permissive SPDX licences only, HTTPS,
SHA-256) + `ModelInputSpec` (`TensorLayout`, `ChannelOrder`) + `ModelInstallState` + `ModelStateChangedEventArgs` ·
`TextLayer` (document-space lines, `TextLayerSource`, `PageId`/`Revision`) + `ITextLayerProvider` (+ `TextLayerUpdatedEventArgs`).
Pure (`Core.Vision`): `DataDetector` (`DataDetection`, `DataDetectionKind`: URL, e-mail, phone, date in en/de/fr/es/it/nl/pt/tr,
mod-97 IBAN; priority masking) · `OcrGeometry` (`PagePixelsToPoints` via `PdfPageGeometry.DisplayToPage`,
`ToPdfTextLayer`/`ToImageTextLayer` via `ImagePixelTransforms.Resize`, X–Y-cut `SortReadingOrder` with deskew, `HitTest`,
`Nearest`, `Select`, `SelectAll`, `GetText`, `GetSelectionQuads`, `ToScreen`) · `TextPosition`, `TextRange` ·
`TextNormalization.StripDiacritics`.

**Forms** (`Abstractions.Forms`): `PersonalInfoProfile` + `PersonalInfoKeys` · `IPersonalInfoStore` (DPAPI, never synced) ·
`FormFieldSuggestion`, `AutoFillField` · `VirtualFormField` (+ `VirtualFormFieldOrigin`; document-space bounds, comb cells,
`FromDetected`) · `IFormFieldService` (AcroForm read/write via the PDF handle) + `FormFieldValue` + undoable
`FormFieldValueCommand` (typing merges within 2 s). `PdfFormFieldInfo` init `MaxLength`, `Flags` (`PdfFormFieldFlags`),
`AlternateName` (`/TU`), `ExportValue`, `WidgetIndex`, `FontSize`, `IsEditable`. Pure (`Core.Forms`): `AutoFillKeywords` (the
documented multilingual table) · `AutoFillMatcher` (`Tokenize`, `Rank`, `Match`, `Suggest`, `SuggestAll`, `FormatDate` with
label hints such as `TT.MM.JJJJ`, `Levenshtein`).

**Signatures** (`Abstractions.Signatures`): `VectorSignature` (normalised: ink height 1, baseline y = 0.75; `Strokes` |
`Outlines`, `ModifiedAt`, `StrokeWidth`, `GetFillContours`) · `SignatureStroke`, `StrokePoint`, `SignatureSource` ·
`ISignatureVault` (+ `SignatureSyncReport`) · `ISignatureCapture` (+ `SignatureCaptureOptions`, `SignatureCaptureResult`,
`SignatureCaptureDiagnostics`). Pure (`Core.Signatures`): `CatmullRom` (centripetal) · `BezierFitter` (Schneider,
error-bounded, corners) · `StrokeOutliner` + `PressureWidthOptions` · `SignatureNormalizer` (`ComputeTransform`,
`EstimateBaseline`, `Normalize`, `TightBounds`) · `SignatureGeometry` (`CreateFromStrokes`, `CreateFromOutlines`, `Smooth`).

**PDF / Overlay exchange** (`Abstractions.Annotations`, `.Pdf`, `.Export`): `AnnotationRecord` init `VectorAppearance`
(`AnnotationVectorAppearance`: filled `BezierContour`s in page points → `/Stamp` `/AP`), `PrivateMarker`
(`AnnotationPrivateMarkers.Key = /PreviewCloneMarker`: `Signature`, `FormText`), `SignatureId`, `HasBorder` (borderless
FreeText), `FontSize`, `CombCells`, `IsSignatureStamp` · `IPdfImageObjectEditor` (`PdfImageObjectRef`, `PdfImageObjectInfo`,
`PdfImageObjectSnapshot`: read / replace with `/SMask` / restore) · `IPdfAltTextService` (+ `PdfAltTextResult`) ·
`PdfSaveOptions.InvisibleText` (OCR layers written as render-mode-3 text, written file only) ·
`ExportJobSpec.EmbedRecognizedText`. The Overlay item records `SignatureItem` / `FormTextItem` live in Overlay.

**Versioning** (`Abstractions.Persistence`): `IVersionStore` gains `SnapshotAsync(VersionSnapshotRequest)`, `GetAsync`,
`OpenReadAsync`, `DeleteAsync`, `PruneAsync(policy, protectedVersions)` (+ default overload), `StatsAsync`,
`ListByIdentityAsync`, `MarkAsync` · `VersionInfo` init `Identity`, `Mark`, `StoredBytes`, `DocumentKind`, `Label` ·
`VersionMark`, `VersionReasons`, `VersionSnapshotRequest`, `RetentionPolicy` (default 24 h / 7 d / 30 d / 1 y / 512 MB / 4 GB),
`PruneReport`, `VersionStoreStats` · `FileIdentity.IsPathKeyed` + `FromPath` · `IVersionTracker` (`OnDocumentOpenedAsync`,
`OnBeforeSaveAsync`, `OnAfterSaveAsync`, `OnBeforeRestoreAsync`, `OnDocumentClosed`, `GetProtectedVersions`; never throws) +
`NullVersionTracker` · `IAutoSaveCoordinator` (+ `AutoSaveTrigger`, `AutoSaveBlockReason`, `AutoSaveOutcome`,
`AutoSaveResult`, `AutoSaveEventArgs`); `PersistenceMode.AutoSaveWithLocalSnapshots` documents the Auto-Save behaviour.
Pure (`Core.Versioning`): `RetentionPlanner` (`RetentionCandidate`, `RetentionPlan`, `DistinctBytes`; deterministic, newest
and protected versions never pruned) · `AutoSaveEligibility` (staged redactions / read-only / no file / forked / 3D block).

**Preferences**: `DefaultSaveBehavior` (Explicit / Auto-Save, now enabled; other modes sanitize to Explicit),
`IsAutoSaveDefault`, `AiDownloadConsent`, `SignatureSyncFolder`, `LiveTextEnabled` (default true), `PreferredOcrLanguage`.

**ONNX Runtime in the App output** (verified 2026-12-07 after adding Vision, resolved in the App): WinAppSDK 2.7 already brings
`Microsoft.Windows.AI.MachineLearning` 2.5.96 (WinML), whose native `onnxruntime.dll` (file version 1.28.3) and `DirectML.dll`
(1.15.4) are copy-local next to the App; `Microsoft.ML.OnnxRuntime.DirectML` 1.24.4 (Vision) brings `onnxruntime.dll` 1.24.4,
`onnxruntime_providers_shared.dll` 1.24.4 and (via `Microsoft.AI.DirectML` 1.15.4) another `DirectML.dll`. The SDK's
package-conflict resolution would silently keep the higher file version (WinML's 1.28.3) next to the managed 1.24.4 binding.
**Decision:** the App target `_PreviewCloneDropWinMLOnnxRuntime` (after `ResolveLockFileCopyLocalFiles`, before
`_HandlePackageFileConflicts`; same item mechanism as WinML's own `_SuppressWindowsMLNativeCopyLocal`) removes WinML's
`onnxruntime.dll`, so the App output for x64 and ARM64 holds exactly one `onnxruntime.dll` = 1.24.4 plus its
`onnxruntime_providers_shared.dll`; `DirectML.dll` is WinML's copy, the same 1.15.4 that `Microsoft.AI.DirectML` pins.
(`WindowsAppSDKMLPassthroughOnnxRuntime` is not an option: it errors with `WindowsAppSDKSelfContained`.) WinML itself is not
used by the app.

**Integration additions (M3 integrate step, all additive, from the layer teams' change requests):**
`GpuAdapterInfo.Luid` (init; DXGI LUID `HighPart << 32 | LowPart`, set by Rendering; the ONNX DirectML EP picks that adapter) ·
`IPdfDocumentHandle.Revision` (default `0`; the PDFium handle's mutation counter, used by text-layer and image-object caches) ·
`FormDetectOptions.TextLines` / `ExistingWidgets` (init, page pixels; `null` text lines → the Vision service runs OCR for labels) ·
`ISignatureVault.SyncFolder` (default `null`) and documented `ConfigureSyncAsync` exceptions (`DirectoryNotFoundException`,
`CryptographicException` for a wrong passphrase) · `PersonalInfoProfile.Custom` never `null` · `FormFieldValue.AppliesTo`
accepts a text value for radio buttons (the group's export value, `""` for none — the undo value `SetValueAsync` returns).
Package versions: `Microsoft.WindowsAppSDK.AI` 2.7.0 is pinned in `Directory.Packages.props` (Vision references it
compile-only; the App gets the runtime through `Microsoft.WindowsAppSDK`).

**Integration notes (M3 integrate step).**
- *Composition root* (`App.xaml.cs`): `AddPreviewCloneVision()` replaces `NullVisionService`; `AutoSaveRedactionGuard` is
  registered before `AddPreviewCloneVersioning()`, which decorates the persistence service exactly once (chain
  `VersioningPersistenceService → AutoSaveRedactionGuard → DocumentPersistenceService`); Vault and personal-info stores are
  registered once (`TryAdd`). At start-up the App logs one `Composition root:` line with the registration count and resolved
  implementation of every M3 service, and runs `VersionTracker.RunMaintenanceAsync()` 10 s after start.
- *Native runtime*: exactly one `onnxruntime.dll` (1.24.4, the managed package's) is copied for win-x64 and win-arm64; the
  App csproj target `_PreviewCloneDropWinMLOnnxRuntime` drops WinML's copy before package conflict resolution.
- *Soft edges*: `SubjectCutout.ApplyMask` (Imaging) re-estimates the colour of partially covered opaque pixels with
  `ForegroundColorEstimator` (two-level blur fusion, radii 45/3 px, tiled), so Remove Background / Copy Subject edges do not
  carry the old background colour; the App's PDF-image and Copy Subject cut-outs delegate to it.
- *Verification tooling* (no downloads, no camera, no real mouse/keyboard input): `tools/PreviewClone.SampleGen` writes the
  M3 samples (`artifacts/samples/m3-*`: scanned PDF, text photo, product photo PNG/JPEG, flat form, AcroForm with every field
  kind, tagged PDF, synthetic signature photo) and checks engines with `--verify-m3 ocr|removebg|alt|autofill|pdf`; the App
  accepts `--data-root DIR` (isolated settings, logs, Versions, Models, Vault), `--clipboard-capture DIR` (clipboard payloads
  written to files), `--e2e save|save-twice|autosave`, `--ai`, `--forms`, `--sign`, `--versions`, `--save-behaviour`;
  `artifacts/m3/integrate/Run-AppE2E.ps1 -Phase livetext|ai|forms|sign|versions|autosave` drives them through UI Automation
  invoke patterns and `PrintWindow` screenshots.

**Fix-step notes (M3 review findings).**
- *Contract additions*: `IVersionTracker.PurgeHistoryAsync` (Redact and Save / password re-write deletes the file's
  earlier versions; failures throw) and `DeleteAllHistoryAsync` (Settings › General › Version History › Delete All
  Versions…), `IVersionStore.DeleteAllAsync`; `RetentionCandidate.FileMissing` (a deleted file's newest version is no longer
  pinned; the store-wide cap may also drop the newest versions of the least recently touched chains, never protected ones);
  `PdfFormFieldInfo.IsHidden` (annotation flags Invisible/Hidden/NoView) and `AcceptsAutoFill` (AutoFill skips hidden,
  read-only, password and mostly off-page fields); `OcrGeometry.RemoveWordsIn` (words under staged redaction boxes).
- *Versioning*: a redacting save takes no pre-save snapshot and purges the chain; Restore aborts when the current file
  cannot be kept as a `BeforeRestore` version; blob files are deleted only after the deleting transaction commits; the
  App sweeps `%TEMP%\PreviewClone\Versions` copies older than an hour at start-up.
- *Vision*: `OnnxModelSession` counts runs in flight (leases); `Unload`, CPU fallback and app exit retire a session and the
  native session is released after the last run. `TextLayerProvider` drops OCR/Mixed layers when the preferred OCR language
  changes. `GrabCutSegmenter.RelaxForeignBorderSegments` downgrades border segments a subject crosses to probable background.
- *App*: `Ai/RedactionTextFilter` keeps words and pixels under staged redaction boxes out of Live Text copy / Look Up /
  Summarize input, OCR search hits, Search Results rows (also native-text hits, finish review fixes) and Copy Subject; Live Text data detection is built on the thread pool; a drawn
  signature is finished by Done (no key press needed); the AutoFill chip is accepted with Alt+Down; paper-corner handles take
  focus and move with the arrow keys; the consent sheet's default button is Not now. New screenshot switches:
  `--sign capture-pen-pending`, `--ai settings-versions`; `artifacts/m3/fix/Run-Final.ps1` shoots `m3-final-*.png`.

## 10. Milestone 4 contracts and projects

Binding decisions: [M4-DESIGN.md](M4-DESIGN.md) (read §0 ground rules: only the six listed source archives are downloaded,
by the deps engineer; x64 only; GPU tests on forced WARP, DXR tests skip without tier 1.1). Everything below is additive
(no M1–M3 member renamed or removed; `NullScene3DEngine` keeps compiling; new members of existing interfaces are default
members). Pure logic is fully implemented and tested in `tests/PreviewClone.Core.Tests/M4`. The native engineer adds the
`Preview3DEngine` C ABI summary below.

**New projects** (each with one DI entry point and a `tests/PreviewClone.<X>.Tests` project; the App references both):
```
Core             ←  Scene3D      (Windows TFM, AllowUnsafeBlocks; P/Invokes Preview3DEngine.dll)  AddPreviewCloneScene3D()
Core, Rendering  ←  Rendering3D  (Windows TFM, AllowUnsafeBlocks; Vortice D3D12/DXGI/Dxc)        AddPreviewCloneRendering3D()
native/Preview3DEngine (C++/CMake, x64)  →  OpenUSD, OpenSubdiv, oneTBB, OpenVDB, zlib, c-blosc  (C ABI only; no C++ types cross it)
```
Dependency rule: Scene3D depends only on Core (+ Imaging/Pdf ports through Core only if needed later) and is the **only**
managed caller of `Preview3DEngine.dll`. Rendering3D depends only on Core + Rendering (the one sanctioned engine→engine
reference, through Rendering's public seam below) and never on Scene3D: scenes cross as Core `SceneSnapshot`/`SceneChange`.
The App and Export reach both only through Core ports (`IScene3DEngine`, `IScene3DSession`, `IScene3DRendererFactory`).

**Scene model** (`Core.Scene3D`): `SceneStageInfo` · `ScenePrimInfo` (+ `PrimVisibility`, `IsFileReferenceRoot`) ·
`ScenePrimProperty` · `ScenePath` (USD path validation, parent/name/append, `MakeUniqueSiblingName`) · `BoundingBox3D` ·
`SceneMesh` + `MeshPart` (validated triangulated geometry, instance transforms) · `ScenePbrMaterial` (+ `MaterialChannel`,
`MaterialChannels` flags, `BoundChannels`) · `SceneTexture` (+ `TextureWrap`, `TextureColorSpace`, `TextureTransform2D`,
lazy bytes) · `SceneCamera` (+ `CameraProjection`; film-back FOV; ↔ `CameraPrimSpec`) · `SceneLight` (+ `SceneLightKind`) ·
`SceneSplatCloud` · `SceneVolume` (+ `VolumeDimensions`, `VolumeMaterial`) · `SceneSnapshot` (+ `ISceneTransforms`,
`StaticSceneTransforms`, world bounds, effective visibility) · `SceneChange` (+ `SceneChangeKind` flags).

**Pure logic** (`Core.Scene3D`): `CameraState` (reverse-Z view/projection, rays, projection, `FromSceneCamera`) ·
`ReverseZProjection` (symmetric + off-centre) · `OrbitCameraController` (up-axis-aware turntable, pitch clamp, pan, zoom to
cursor, `FrameBounds`, `LookThrough`, lock) · `GizmoMath` (+ `GizmoHandleKind`, `GizmoLayout`, `GizmoSnapSettings`: axis /
screen-plane / ring drags, scale factors, constant screen size, handle hit-testing, Ctrl snapping) · `TransformTrs` (USD
`rotateXYZ` + pivot ops, world drag under a parent, rotate about parent/local axes) · `AnimationClock` (loop, `PlayOnce`,
Space toggle, step/scrub, seconds ⇄ time codes) · `StereoCameraRig` (+ `StereoEyeView`: off-axis eyes converging at the
convergence plane) · `SceneBudget` (+ `SceneBudgetKind`, `SceneBudgetViolation`; volume downsampling, texture fit) ·
`SplatMath` (+ `SymmetricMatrix3`, `Covariance2D`: 3D covariance, EWA Jacobian, conic, alpha, SH degree 0–3 with the 3DGS
constants).

**Ports** (`Abstractions.Scene3D`): `IScene3DEngine` gains default members `Capabilities` (`Scene3DEngineCapabilities`) and
`GetSession` · `IScene3DSession` (+ `UsdFileFormat`, `UsdSaveOptions`, `UsdExportOptions`) · `Scene3DEdit` cases
`SetTransformEdit`, `SetVisibilityEdit`, `SetMaterialInputEdit` (+ `MaterialInputValue` cases, `MaterialDetachTexture` =
Reset Value), `DuplicatePrimEdit`, `AddCameraEdit`, `RemoveCameraEdit`, `SetCameraEdit`, `SetPivotEdit`, `ResetPivotEdit`,
`ReorientStageEdit` · `Scene3DCommand` (`CommandCategory.Scene3D`; one undo step, rollback on failure, drag merging) ·
`Scene3DEditPolicy` + `Scene3DEditMode` (in place / fork on first edit / view only, "Edited copy", Save As extension, splat
warning) · `IScene3DRenderer`, `IScene3DRendererFactory`, `Scene3DFrameRequest`, `Scene3DOfflineRequest`, `GizmoOverlay`,
`PickMode`, `ScenePickResult`, `EnvironmentPreset`, `RaytraceQuality` (+ `RaytraceQualitySettings`).
`Abstractions.Rendering`: `ICanvasContent` (opaque GPU content token with `RedrawRequested`) + `ICanvasRenderer`
default members `SupportsContent` / `SetContent`. Preferences: `Default3DEnvironment` (Studio), `Scene3DShowGrid` (true).
Versioning: `AutoSaveEligibility.IsSingleFileUsd` — single-file USD edited in place may auto-save and version.

**Rendering seam** (`PreviewClone.Rendering`, public): `D3D12DeviceProvider.SharedDevice` → `D3D12SharedDevice` (device,
direct queue, factory, adapter, generation; borrowed, never disposed) and the public `DeviceRemoving` event ·
`HlslCompiler` (`Compile`, `CompileLibrary` for DXR `lib_6_3+`, `IsSignedDxilContainer`) · `ICanvasContentSource :
ICanvasContent` (`RecordCanvasContent(in CanvasContentContext)`, `ReleaseDeviceResources`) · `CanvasContentContext` (command
list, FP16 canvas + RTV, size, DPI scale, HDR state, frame serials, device generation) · `D3D12CanvasRenderer.SetContent`
records the content after the backdrop clear and before tile layers, so the M2 glass pass and the present pass are unchanged.

**Preview3DEngine C ABI** (`native/Preview3DEngine/include/pv3d.h` is authoritative, ABI version 3; details in
`native/Preview3DEngine/README.md`). Flat C, x64.

- Every entry point is `noexcept` and returns `pv3d_status`. `pv3d_last_error_utf8()` holds the calling thread's last
  error message.
- Handles are 64-bit: [type:8][generation:24][slot:32]. A stale, closed or wrong-type handle returns
  `PV3D_E_INVALID_HANDLE`.
- A stage and everything made from it belong to the thread that opened it; any other thread gets `PV3D_E_WRONG_THREAD`.
- Text is UTF-8. Buffers use two calls: query `required` with NULL, then fill. Lists are packed NUL-terminated strings.
- Matrices are row-major and row-vector (translation in elements 12–14), the same layout as `System.Numerics`. A NaN time
  code means Default.

Function groups:
- **Lifecycle and policy:** `pv3d_abi_version` `pv3d_version` `pv3d_init(pluginRoot)`. It registers `usd/` and `pv3d/`
  explicitly, selects the guard resolver before the asset resolver exists, and makes layers detached (no file locks).
  Also `pv3d_capabilities` `pv3d_last_error_utf8` `pv3d_set_asset_policy` `pv3d_asset_path_allowed`.
- **Stages:** `pv3d_stage_open` (usd/usda/usdc/usdz; `.vdb` becomes a synthetic UsdVol stage with a default volume
  material) `pv3d_stage_create_in_memory` `pv3d_stage_close` `pv3d_stage_get_info` `pv3d_stage_default_prim`
  `pv3d_stage_warnings` `pv3d_stage_layers` `pv3d_stage_is_multilayer` `pv3d_stage_read_asset` (ArAsset bytes, USDZ
  members included).
- **Traversal:** `pv3d_prim_children` `pv3d_prim_get_info` `pv3d_prim_properties` `pv3d_world_transforms`
  `pv3d_time_varying`.
- **Extraction** (snapshot handle): `pv3d_extract_begin`/`_end`/`_warnings`.
  - `pv3d_extract_mesh_info`/`_mesh_data`: triangulated; GeomSubset parts; OpenSubdiv levels 0–3; computed normals and
    tangents; UsdSkel posed; PointInstancer per-instance matrices; implicit gprims.
  - `pv3d_extract_material` (UsdPreviewSurface; volume material) and `pv3d_extract_texture`.
  - `pv3d_extract_camera` (with `previewClone:immersive`/`interpupillaryDistance`/`convergenceDistance`/`resolution`)
    and `pv3d_extract_light`.
  - `pv3d_extract_points_info`/`_points_data`: plain points; Gaussian splats from `UsdVolParticleField3DGaussianSplat` or
    from `previewClone:splat:*` primvars.
  - `pv3d_extract_volume_info`/`_volume_data`: dense OpenVDB sampling under a voxel budget with box down-sampling.
  - `pv3d_extract_time_varying`.
- **Edits:** each returns the previous value and an undo token. `pv3d_xform_get`/`_set` (common API; incompatible op
  stacks rewritten) `pv3d_visibility_set` `pv3d_material_get_channel`/`_set_channel` (value / texture reconnect /
  DETACH = Reset Value) `pv3d_prim_duplicate` (`_copy`, `_copy2`… via SdfCopySpec) `pv3d_camera_get`/`_add`/`_set`/
  `_remove` `pv3d_stage_set_up_axis` (± 90° `xformOp:rotateX:previewCloneUpAxis`). `pv3d_edit_undo` restores the
  captured specs exactly; `pv3d_edit_release` drops a token.
- **Save and export:**
  - `pv3d_stage_save`: in place; a USDZ is re-packaged into a temporary file and replaced atomically. It writes nothing and
    returns `PV3D_E_CONFLICT` when another program changed the file since it was opened or last saved.
  - `pv3d_stage_export`: usda/usdc/usd/usdz, with `FLATTEN`, `ASCII`, `COMPRESS_TEXTURES` (opaque 8-bit → JPEG q90,
    ≤ 4096 px) and `COMPRESS_GEOMETRY` (drops inactive/class prims, unused prototypes and unread primvars). It writes in
    `%TEMP%` first, then renames atomically.
  - `pv3d_usdz_unpack`: stored members only; rejects `..`, drive and absolute member names.
- **Authoring** (importers): `pv3d_author_mesh` `_mesh_subsets` `_points_splats` (native splat schema) `_material_pbr`
  (glTF conventions) `_bind_material` `_volume_from_vdb` `_camera` `_xform` `_stage_metadata` and `pv3d_vdb_write_dense`.
- **Storm:** `pv3d_storm_probe` (once per process) `pv3d_storm_adapter_luid` `pv3d_storm_create` `pv3d_storm_render`
  `pv3d_storm_render_shared` `pv3d_storm_pick` `pv3d_storm_destroy`.
  - It runs `UsdImagingGLEngine` + HgiGL on a dedicated thread with a hidden window and a WGL OpenGL 4.5 context
    (compatibility profile first).
  - The guaranteed output is linear RGBA16F readback, rows top-down.
  - `pv3d_storm_settings.environment_map` (a lat-long `.hdr`) and `key_light_*` light the stage with the App's environment
    preset. The stage's own lights stay on; a stage with a dome light keeps its own dome. The background is never drawn.
  - The shared D3D12 texture and fence path needs `GL_EXT_memory_object_win32` + `GL_EXT_semaphore_win32`, and
    resources on the adapter whose LUID `pv3d_storm_adapter_luid` reports.
  - Any failure is `PV3D_E_UNAVAILABLE` with a reason.

A native fault (access violation, stack overflow) is contained and returned as `PV3D_E_FAULTED`; the engine then refuses
every further call until the App restarts. `Preview3DEngineCheck.exe` opens each USD/VDB document once in a separate process
with a memory and time limit before the App itself opens it, so a file that crashes the libraries never reaches the App.

The DLL is Release x64 with `/W4 /permissive- /EHsc /guard:cf`, plus a PDB. `cmake --install` lays out
`native/Preview3DEngine/bin/win-x64/`:
- `Preview3DEngine.dll`/`.pdb` and `Preview3DEngineCheck.exe`;
- `usd_ms.dll`, `openvdb.dll`, `tbb12.dll`, `tbbmalloc.dll`;
- the app-local MSVC runtime DLLs;
- the `usd/` resource tree, `pv3d/plugInfo.json`, `include/pv3d.h` and `THIRD-PARTY-NOTICES.txt`.

Native tests: `ctest` runs `pv3d_tests` in 19 groups (`fuzz` feeds damaged files). Every fixture is generated by the tests. The Storm tests need an
OpenGL 4.5 driver, and the shared-texture test needs the interop extensions; otherwise they skip with the reason.

**M4 integration decisions** (integration engineer; all additive):
- `IScene3DSession` default members `GetTransformAsync(primPath)` (local TRS decomposed from snapshot world matrices) and
  `GetMaterialChannelAsync(materialPath, channel)` (snapshot material, texture connection when bound); `Scene3DSession`
  overrides both with the native `pv3d_xform_get` / `pv3d_material_get_channel`. The App reads current values through the
  port instead of casting to `Scene3DSession`. `MaterialInputValue.FromMaterial` maps a snapshot material to a channel value.
- The export contract (`IScene3DExportService`, `Scene3DExportTarget`, `Scene3DExportAvailability`, `Scene3DRenderSettings`,
  the per-target option records, `Scene3DExportProgress`, `Scene3DExportResult`) moved to `Core.Abstractions.Scene3D`;
  `Scene3D.Export` keeps the implementation and `Scene3DExportServiceOptions` (renderer hook, temp directory). The App
  depends only on the Core port.
- `SceneLight.Normalize` (UsdLux `inputs:normalize`) with `SolidAngle`, `DistantIrradiance` and `AreaRadiance(area)`: an
  un-normalized DistantLight's intensity is radiance over the disc of `angle` (irradiance = intensity × 4π sin²(angle/4)),
  normalized lights keep intensity as irradiance/power; area lights divide by area only when normalized. The PBR and path
  tracer use these so their exposure matches Storm. (This explained the "Storm renders black" report: an un-normalized
  0.53° sun of intensity 3 is ~2e-4 W/m² in Storm.)
- `Scene3DEngineOptions.SimulateArm64` + App switch `--3d-simulate-arm64` report `Scene3DEngineCapabilities.Arm64Reason`
  on x64 so the ARM64 behaviour (USD refused with the reason, PLY/STL/glTF view-only) is testable on the dev machine.
- Declined: a Storm seam in Core (Rendering3D must not depend on Scene3D; the composition root connects the Storm frame
  provider and `Scene3DExportServiceOptions.ConfigureRenderer`, which is the sanctioned place); `GetSnapshotAtAsync`
  (needs time-sampled native extraction for every prim kind; range exports scrub the session instead).
- Packaging (x64 App output): `3d/` holds the whole `native/Preview3DEngine/bin/win-x64` install minus `include/` (177
  files: engine DLL/PDB, the document check, `usd_ms`, `openvdb`, `tbb12`, `tbbmalloc`, app-local `msvcp140`/`vcruntime140`/`_1`, the `usd/`
  plugin tree, `pv3d/plugInfo.json`, `THIRD-PARTY-NOTICES.txt`); each DLL name appears once in the output and none collides
  with the WinAppSDK or ONNX Runtime/DirectML DLLs. zlib, c-blosc and OpenSubdiv are linked statically into `usd_ms` /
  `openvdb` (no separate DLLs). ARM64 builds without `3d/` and reports the engine as unavailable (`Arm64Reason`).
- Renderer fixes found in the App: a NaN time code (static stage) no longer poisons the volume jitter seed (volumes were
  invisible in the interactive PBR view); the frame SRV table and root SRVs are `DATA_VOLATILE` (radix-sort buffers change
  between recordings); a cancelled Storm frame dispatches the request queued behind it.
- Verification tools: `PreviewClone.SampleGen --m4 [out] [nativeDir]` writes and verifies every M4-DESIGN §10 sample;
  `--verify-m4-exports <folder>` reads back exported USD/USDZ (scene layer), PNG/JPEG/TIFF/EXR (codecs), PDF (PDFium),
  MP4/MOV (Media Foundation reader) and spatial HEIC (HEIF parser + HEVC decoder for both eyes).

**M4 final fixes** (contracts added after integration; all additive):
- **Save conflict:** `IScene3DSession.SaveAsync()` throws `Scene3DSaveConflictException` when the file changed on disk;
  `SaveAsync(overwriteChangedFile: true)` overwrites and `HasFileChangedAsync()` asks beforehand. The App offers Save As,
  Overwrite or Cancel. Auto-Save never overwrites: it leaves the document edited and shows one notice per conflict.
- **Sequence conflict:** `IScene3DExportService.GetExistingSequenceFiles` lists the files an export would replace. Without
  `Scene3DSequenceExportOptions.OverwriteExisting` the export throws `Scene3DExportConflictException`. The sheet asks first.
  Frames are rendered into a staging folder, so a failed or cancelled export changes no existing file.
- **Scene changes:** `SceneChangeKind.Geometry` (skinned or animated points) refreshes bounds only. Only `Topology` reloads
  the Object Hierarchy.
- **Viewport input** (`Core.Scene3D`): `ViewportGesture` decides between click and drag with any modifiers;
  `SceneSelection` maps a click to a prim, and chooses where a new camera is added. The pointer handlers and the scripted
  `--3d-steps` `click:`/`swipe:` steps share this path.
- **Undo:** edits whose merge key is an `EditGestureKey` become one undo step however long the drag pauses.
- **Auto-Save of single-file USD** goes through `Scene3DPersistenceService`, a decorator the App puts around
  `IDocumentPersistenceService` (the Export implementation does not handle 3D documents).
- **Environment for external renderers:** `Rendering3D.EnvironmentMap` writes a preset as a lat-long `.hdr` and returns its key
  light; `Scene3D.StormEnvironment` carries both to Storm. `RendererBridge` in the App connects them.
- **Offline tiles:** exports are rendered in 2048-pixel tiles; `FrameInputs.ExternalRect` is a tile's part of the Storm frame.
- **Temporary files:** `Scene3DTempFolders` names working folders after the process; a sweep at start-up removes those of
  processes that ended (`%TEMP%\PreviewClone\scene3d`).
- **Licences:** the App ships the repository's `THIRD-PARTY-NOTICES.txt` on x64 and ARM64 (`scripts/Write-AppNotices.ps1`
  regenerates it); the native libraries keep their own in `3d/`.

## Finish step: PDF live search sidebar and lazy open (additive, 2026-12-22)

- **Core** (`Abstractions.Pdf`): `PdfSearchHit` gains the init properties `ExcerptMatchStart` (-1 = unknown),
  `ExcerptMatchLength` and `Source` (`PdfSearchHitSource { Text, LiveText }`). `PdfSearchSortOrder { SearchRank, PageOrder }`.
  `PdfSearchResultSet` holds one search's results: hits in arrival order, the display order (Search Rank = pages with more hits
  first, ties in document order, hits in found order), streaming `Add` → `PdfSearchResultChange` (insertions or reset), the
  current hit, and `Step` (next/previous in list order). `PdfSearchSnippet` splits a row's text before/match/after and builds
  the row's accessible name ("Page 4: …"). `PdfIncrementalSearch.SearchIncrementallyAsync(handle, query, options)` yields
  `PdfSearchProgress` page batch by page batch (each batch is one `SearchAsync` call with `PageIndices`, sized for ~25 ms),
  so PDFium's single worker renders tiles between batches.
- **Pdf**: engine search hits carry the exact match offset inside their excerpt, which is cut at word boundaries.
  **Lazy open:** `PageTreeScanner` reads every page's `/MediaBox`, `/CropBox`, `/Rotate` (inherited) and `/Annots` subtypes
  with the managed `PdfFileReader`, off the PDFium thread. The engine compares each page with `FPDF_GetPageSizeByIndexF`, which
  does not parse the page content. A page that disagrees is loaded through PDFium. A missing or wrong `/Count`, a recovered
  xref or a file over 256 MB fall back to the eager path. Markup is imported at open from pages whose `/Annots` hold an
  overlay subtype, so the overlay is complete before any save, export or redaction. Every other page is loaded on demand.
  `NativeDocument.ReadGeometry` now uses `FPDF_GetPageBoundingBox` for an inherited `/MediaBox`. Before, it collapsed to the
  crop box size at 0,0.
- **App**: `ShellViewModel.Search.cs` (per-document search state, 200 ms debounce, streaming rows, Live Text via `OcrSearch`),
  `SearchResultRow`, `MainWindow.Search.cs` and `SearchResultsPanel`/`SearchResultRowTemplate` in `MainWindow.xaml`,
  `ICanvasNavigator.RevealSearchHit` (default member; `CanvasHost.Search.cs` scrolls the hit into view).
  `ShellViewModel.Thumbnails.cs` renders thumbnails of PDFs over 48 pages only for realized rows (bounded cache).
  `Services/PdfOpenTrace` logs "PDF open timing" (engine open, first page painted, private memory) for every opened PDF.

## Finish step: per-frame image markup and HDR markup colours (additive, 2026-12-22)

- **Model:** every frame of a multi-frame image (GIF frame, TIFF page, icon size, any frame the Image engine unpacks) owns the
  overlay items whose `PageIndex` is its frame index, exactly like PDF pages (`IOverlayRasterizer`'s frame index was already
  the overlay page index). There is no image markup sidecar: markup lives in the overlay until Save/Export burns it in.
- **Core:** `Commands.FrameScopedCommand(inner, viewState, frameIndex)` ties an edit to a frame on the document's undo stack:
  undo and redo first set `DocumentViewState.ActiveIndex` (the first execution does not); merging delegates to the inner
  command for the same frame. `Color.LinearMarkupBlend` converts sRGB markup colours to SDR-white-referenced linear scRGB
  (`ToScRgb`) and composites an 8-bit sRGB markup layer over a float frame in linear light (`CompositeOver`; uncovered HDR
  pixels kept bit for bit). Export's internal `LinearMarkupCompositor` delegates to it.
- **Overlay:** `Commands.OverlayCommandPages.ResolvePageIndex(command, graph)` (page shared by the items a command adds, edits,
  deletes or reorders; looks through `FrameScopedCommand`/`CompositeCommand`); `ReorderOverlayItemsCommand.ItemIds`.
  `ToolController.Paste` pastes onto `CurrentPageIndex` for images too (the frame shown).
- **App:** the overlay page of an image is its active frame (`CanvasHost.Frames.cs`: `DisplayedPageIndices`, `HitTestPage`,
  `RevealPage` switches frames); `Win2DOverlayPresenter.Frames.cs` resolves page contexts with the frame's own size and, when the
  frame changes, commits a text edit to its frame, cancels a gesture and drops other frames' items from the selection.
  `Overlay/ImageFrameMarkup.ScopeToFrame` wraps markup commands (presenter, signatures, ink colour) and Remove Background of
  multi-frame images in `FrameScopedCommand`. `OverlayFollowCommand` maps each item through the pixel transform of its own
  frame (rotate/flip/crop/resize; TIFF pages may differ in size). `Win2DOverlayRasterizer` linearises on float frames and
  draws scaled markup into the sidebar frame thumbnails (`ShellViewModel.FrameMarkup.cs`; the selected thumbnail follows
  `ActiveIndex`). Test switch `--frame-markup-steps frames|hdr` (`Overlay/MainWindow.FrameMarkup.cs`).
- **Export:** Save and multi-frame Export burn each frame's markup into that frame and keep frame count, order and delays
  (GIF frames are coalesced at decode and written with disposal "none", which shows the same animation); single-frame
  targets write the active frame. Frames whose resolutions differ keep their own DPI (`Internal/ImageResolution`).
- **Screen:** image markup is drawn by the Win2D overlay (8-bit sRGB, composited by DWM at the SDR white level), so on the
  FP16 scRGB canvas it is already SDR-white referenced; HDR burn-in (EXR, Radiance HDR, 16/32-bit float TIFF, the float
  rendition of a gain-map image) goes through `LinearMarkupBlend`.

## Finish step: Version History and in-place restore of 3D scenes (additive, 2026-12-22)

- **Core:** `IScene3DSession.CanReloadFromDisk` and `ReloadFromDiskAsync(ct)` (default members: `false` / `NotSupportedException`).
  A reload replaces the scene with the file, drops the engine's undo records, keeps the time code when the file's range still
  holds it, restarts the file-changed-by-another-program check from the file as it is, and raises one `SceneChange` of every kind.
- **Scene3D:** `Scene3DSession.Reload.cs`. The file is checked by `Preview3DEngineCheck.exe`, then a temporary copy is opened and
  extracted on the worker (another layer identifier) while the current stage stays; only then is the stage released (OpenUSD
  shares layers by identifier, so a stage opened next to the old one would get the edited in-memory layer back) and the file
  opened again. A file that cannot be opened leaves the session, its edits and its undo records as they were.
- **Versioning:** `VersionTracker.IsTracked` includes single-file USD scenes (`AutoSaveEligibility.IsSingleFileUsd`), so they get
  Last Opened snapshots; their saves are still snapshotted by the session. `VersionRestoreService` keeps the current file of a
  3D scene too (Before Restore; a failure aborts the restore), and when the reload after the replace fails it writes the kept
  state back over the file, reloads the document from it and throws `IOException`.
- **App:** `Scene3DPersistenceService.RevertAsync` reloads a single-file USD scene and clears its undo history.
  `VersioningShell.CanBrowse/CanRestore` accept those scenes (`IsInPlaceScene`, `CanReloadFromDisk`); before a 3D restore the
  version is opened read-only from a temporary copy (`Versions/Scene3DVersionFiles`), so a version that cannot be opened changes
  nothing. Revert To › Last Saved stores the scene file as Last Saved when the store does not hold it yet. The browser draws 3D
  scenes with `Versions/Scene3DPreviewRenderer` (one D3D12 renderer per browser, renders serialised, framing as a newly opened
  document) through `Scene3DPagePreviewSource` (live session, or the version opened read-only per render) and
  `Scene3DThumbnailCache` (by content hash, 96 MB); without the native engine or renderer both panes show the 3D icon with the
  reason (`PreviewPlaceholderSource`). After a restore `Scene3DDocumentView.OnReloadedFromDisk` clears the selection, renews the
  animation clock and re-frames only when the scene left the view; the window shows a notice that the undo history was cleared.
  Forked, imported and multi-layer documents keep Revert To › Previous Version (as a Copy) only (`CanRestorePreviousCopy`);
  single-file scenes offer it next to Last Opened / Last Saved (`CanWritePreviousCopy`). New `--3d-steps`: `revert-to:opened|saved`,
  `versions`. End-to-end driver: `artifacts/finish/3d-versions/Drive.ps1`.

## Finish step: integration (2026-12-22)

No new Core contracts. Behaviour and test-switch changes made while integrating the four finish items:
- **Pdf (import colours):** PDFium's `FPDFAnnot_GetColor` refuses to report `/C` (and `/IC`) once an annotation has an
  appearance stream, which other editors write for every highlight. `NativeDocument.Annotations` now falls back to the
  appearance: `ReadAppearanceColor` takes the fill of the first path object that is filled (always the fill for a highlight
  band), otherwise its stroke; `ReadAppearanceInteriorColor` takes a square's or oval's interior from the first filled path.
  Before, foreign highlights were imported black. The private `/PreviewCloneStroke` keys still win for markup Preview Clone wrote.
- **App (search):** after a re-sort the Search Results list reveals the current row again once layout has run
  (`MainWindow.Search.cs`), so it is never left half hidden.
- **App test switches:** `--dark-highlight-steps export` (`Canvas/MainWindow.DarkHighlightExport.cs`: adds a highlight, exports
  page 1 as a 72 DPI PNG through the export bus and logs a pixel hash; equal in light and dark appearance);
  `--frame-markup-steps frames-save` (`Overlay/MainWindow.FrameMarkupSave.cs`: the frames steps, then Save in place and a
  per-frame check of the file decoded again from disk); `--3d-preview-unavailable`
  (`Versions.Scene3DPreviewRenderer.SimulatedUnavailableReason`: Version History shows the 3D placeholder on a PC that has the
  engine and renderer).
- **Drivers:** `artifacts/finish/integrate/` (`Run-App.ps1`, `Integrate-Search.ps1`, `Drive-3DVersions.ps1`, fixtures from
  `make_pdfs.py`); every run uses an isolated `--data-root` under `artifacts/finish/integrate/work/`.

## Finish step: review fixes (2026-12-22)

Fixes for the review of the four finish items (`docs/progress/finish-fix.md`). Core additions are additive, in `Abstractions.Pdf`:
- **Core:** `PdfSearchSession` — the UI-independent state of one document's search (query, options, `PdfSearchResultSet`,
  `ShowsResults`, `IsRunning`, `Truncated`, `IsStale`) and its rules: `Restart()` (same query/options/sort, a dismissed list
  stays dismissed, the current hit becomes `PendingAnchor`), `Select(hit, pageId)` / `RestoreAnchor(firstNewHit, pageIdAt)`
  (the current hit is selected again on its moved page; `PdfSearchHitAnchor` = page id + character range + source), `MarkStale()`
  (a stale search never `Matches`, so retyping the query searches again) and `InvalidatesHits(NotifyCollectionChangedEventArgs)`
  (a `PageOrder` change invalidates hits unless it replaces pages by the same page: rotate, crop, label).
  `PdfSearchRedaction` — `Apply(hits, boxesOnPage, query)` drops hits under staged redaction boxes and reduces the excerpt of the
  other hits on those pages to the match (`WithoutContext`), because an excerpt's context can come from anywhere in the page's
  reading order.
- **App (search):** `ShellViewModel.Search.cs` keeps a `PdfSearchSession` per document. The search re-runs by itself when the
  content changes under it: page insert/delete/move (debounced; rotate and crop do not re-run), the payload replaced in place
  (`OnDocumentReloaded` → `OnSearchDocumentReloaded`: Revert To, Version History Restore, the reload after a redaction save;
  immediately) and staged redaction boxes changed (`RedactionTextFilter.Signature`, watched through `PdfDocState.StagedRedactions`
  and `IOverlaySceneGraph.Changed`). An `ObjectDisposedException` from a replaced engine handle ends the search as stale instead
  of leaving it "Searching…". Choosing a sidebar view (setting `ShellViewModel.SidebarMode`, also to the view under the list:
  View menu, Ctrl+Alt+1…6, pill) dismisses the list; the View menu checks "Search Results" while the list shows and offers it to
  bring a dismissed list back. When the active search finishes (`SearchFinished`), `MainWindow.Search.cs` raises
  `LiveRegionChanged` on the header (a WinUI live region is only read after that event) or, when the list is not shown, a
  notification on the search box.
- **Pdf (import colours):** a foreign `/FreeText` takes its text colour from `/DA` (last `g`/`rg`/`k`), else from the fill of the
  appearance's first text object, else black — never the appearance's background fill; its background (record fill) from `/C`
  or the appearance's first filled path; its border width from the appearance's first stroked path (none when it strokes nothing
  or for `/IT /FreeTextTypeWriter`). A foreign note takes the fill of its icon body (default note colour when there is none).
  The border colour is a separate value since the gaps step (below).
- **App test switch:** `--search-steps redact:<text>` (`MainWindow.SearchSteps.cs`) stages a redaction over the first occurrence
  of the text with the Redaction Selection command. Driver: `artifacts/finish/fix/Fix-Search.ps1` (scenarios `pages`, `hidden`,
  `redact`); fixture `artifacts/finish/fix/make_freetext.py`.

## Gaps step: encrypted PDFs, text-box borders, shared images (2026-12-22)

Handoff note: `docs/progress/gaps-pdfsec.md`. One additive Core member: `AnnotationRecord.BorderColor` (null = the border has
the text colour, as before).
- **Pdf (encryption):** `PdfFileReader.Open(data, password)` unlocks a file with the standard security handler
  (`PdfStandardSecurity`: V1/2/4/5, R2 to R6, RC4 and AES-128/256, crypt filters, `/EncryptMetadata`) and then returns clear
  strings and streams; `Protection` carries the key, the `/Encrypt` dictionary and the `/ID`. `PdfSanitizer`,
  `PdfIncrementalUpdate` and `PdfPlainCopy.Protect` write objects encrypted with that same key. `PrivatePdfCopy` is the only
  way the redactor and the sanitized save get a copy to work on: the clear copy lives in memory only. `ExtractPagesAsync`
  keeps the protection of the source, so a page-subset export or drag-out of an encrypted PDF is encrypted as well.
  Without a derivable key: `NotSupportedException`, or a report that is not verified.
- **Pdf (what PDFium saves wrongly, 2026-12-23):** `FPDF_SaveAsCopy` knows one cipher per file and writes metadata streams
  unencrypted, whatever `/EncryptMetadata`, `/EFF` or a stream's own `/Crypt` filter say; in any file it drops the `/Filter` of a
  compressed packet. Every save in `NativeDocument` therefore goes through `Syntax/PdfiumSaveCorrection`, which takes these
  streams from the source bytes and writes them as the file demands. A packet in clear in an encrypted source (one earlier save)
  is encrypted again. `PrivatePdfCopy` gives PDFium decrypted pages for extraction and import.
- **Pdf (hostile files):** everything the managed reader does is taken out of a `PdfWorkBudget` (about one unit per token or 16
  bytes; 16 to 256 million units plus a share of the file size), which also polls the cancellation token. A used-up budget is a
  `NotSupportedException` (`PdfContentDraws`: "shared", the inspector: "not verified"). The `/Encrypt` dictionary is read entry
  by entry; its copy for the written file follows references with cycle detection, 10,000 values at most, and a dictionary
  beyond that counts as damaged (`UnlockFailure`). Object loads nest 32 deep, object numbers end at 8,388,607.
- **Pdf (text boxes):** `BorderColor` comes from the first stroked path of a foreign box's appearance; without an appearance
  from the stroking colour of `/DA`, or from the fill colour of `/DA` when `/DS` names the text colour (Adobe's convention).
  PDFium generates an appearance for a box that has none, with the border as a filled frame: it is recognised and never read
  as the background. A box whose border differs from its text is written with the private key `/PreviewCloneBorderColor` and a
  generated appearance, because `/DA` has room for one colour; so is a box with characters outside WinAnsi, because the
  appearance PDFium generates on the first render (and the next save keeps) leaves them out. Every other box is written as before.
- **Pdf (text in generated appearances):** `AppearanceStreams.FreeText` writes Latin text with the standard Helvetica (WinAnsi
  plus at most 37 other Latin letters by glyph name). Any other text is drawn as filled glyph outlines (`TextOutlines`):
  DirectWrite (`Vortice.Direct2D1`, new reference of `PreviewClone.Pdf`) shapes it with the fonts of the canvas (Segoe UI for
  boxes, Arial for form values) and the system's fallback; no font resource, no file-structure edit. The layout runs in pieces
  of 1,000 characters and stops at the lower edge of the box, because font fallback takes quadratic time and this is the PDFium
  thread; at most 8 MB of paths. A text no installed font can show gets no `/AP`; `/Contents` always has the text.
- **Pdf (images):** `IPdfImageObjectEditor.ReplaceImageAsync` changes only the addressed placement. `PdfContentDraws.IsShared`
  tells whether the XObject is used elsewhere (other draws, forms drawn twice, annotations, patterns, soft masks);
  `PdfImagePlacementSplitter` then renames that one `Do` operand in a copy of the content stream and gives the page (or a copy
  of the form) its own resource entry. An image that is drawn once is still replaced in place.
- **Tools:** `artifacts/gaps/pdfsec/Run-Redact.ps1` (App run) and `probe/` (fixture maker and QPDF check).

## Gaps step: dark thumbnails, markup under the toolbar, 3D version textures (2026-12-22)

Handoff note: `docs/progress/gaps-canvas.md`. Core additions are additive: `CanvasHighlightMath.MultiplyEncoded` / `ApplyMultiply`,
`CanvasOverlayLayer`, `ICanvasRenderer.SupportsOverlayLayers` (default `false`), `GlassScene.ToolbarBandFadeDips`,
`DocumentOpenOptions.RelativeAssetFolder` and `IScene3DSession.ExternalFiles` (default empty).
- **Thumbnails:** `ShellViewModel.MarkupThumbnails.cs` renders the page without overlay-managed markup, maps it to Dark Appearance,
  and `Win2DOverlayRasterizer.DrawPageMarkup` runs the steps planned by `PageMarkupComposer` (Overlay): highlight fills are blended
  on the CPU with `CanvasHighlightMath` (screen in the dark, multiply on light paper), the rest is painted by the presenter's code.
  A cached thumbnail is valid while geometry, appearance and `PageMarkupSnapshot` (compared by content) are unchanged.
- **Markup under the toolbar:** the presenter draws the part of the overlay that lies under glass (`GetToolbarStripHeight`: toolbar
  band, fade, Markup row and blur reach) into a bitmap, which `CanvasHost.OverlayStrip.cs` appends to the scene as a
  `CanvasOverlayLayer`. The renderer (`D3D12CanvasRenderer.Overlay.cs`, `OverlayPixelsPass`, `Overlay.hlsl`) blends it in
  sRGB-encoded space after tiles and highlights and before the glass pass; the Win2D control is clipped below that strip. Input still
  goes to the presenter. Without `SupportsOverlayLayers` the overlay draws everything itself, as before.
- **3D version textures:** `Scene3DEngine.AssetFolder.cs` and `Native/UsdaAssetPathRewriter.cs`. A binary layer is opened normally
  first and only exported to text when it reports missing files. The working folder is deleted with the session. If the rewritten
  layer cannot be opened, the plain copy is shown. `Scene3DThumbnailCache` keys previews by content hash and folder and checks size
  and write time of the external files; previews with missing files are not cached between selections.
- **Test switch:** `--toolbar-markup-steps live|zoom` (`Overlay/MainWindow.ToolbarMarkup.cs`). Drivers: `artifacts/gaps/canvas/`
  (`Run-App.ps1`, `Drive3D.ps1`, `Check-LongThumbs.ps1`; every run has its own `--data-root` under `work/`).
