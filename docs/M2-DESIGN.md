# Milestone 2 — Hybrid Liquid Glass, PDF Dark Appearance, Permanent Redaction, HDR

The owner approved Milestone 2 on 2026-12-04. This document holds the binding technical decisions for M2; product
behaviour is in [SPEC.md](SPEC.md) §3, §4, §5 and §11, and the look is in [design/VISUAL-SPEC.md](design/VISUAL-SPEC.md).
Milestones 3–4 stay locked.

## Scope

| # | Workstream | SPEC refs |
|---|---|---|
| G | Hybrid Liquid Glass: D3D12 SM 6.x capsule refraction pass, scroll-edge separation, intensity slider, accessibility/power fallbacks | §3 Liquid Glass strategy, §9 General pane |
| D | Smart per-document Dark Appearance for PDF (two-bucket OKLCH), dark-aware highlights | §4 Dark Appearance |
| R | True permanent redaction (content scrubber on save/close), Redaction Selection mode | §4 Markup / redaction |
| H | Foreground-gated FP16 scRGB HDR compositing, gain-map decode, linear-FP16 Adjust Color panel | §5 HDR, §5 Adjust Color |

The Adjust Color panel belongs to M2 because SPEC §5 requires every Adjust Color filter to run in unbounded linear FP16
alongside the HDR path, and no milestone listed it explicitly.

## 1. Core contracts (added before any layer work)

All additive; nothing in M1 is renamed or removed. Pure maths lives in Core with CPU reference implementations, so
every shader can be unit-tested against it on WARP.

- **Colour maths** (`PreviewClone.Core.Color`): `ColorSpaces` (sRGB ↔ linear, linear sRGB ↔ OKLab ↔ OKLCH);
  `DarkAppearanceMath.Map(ColorRgba srgb, DarkAppearanceParameters p)`, a hue- and chroma-preserving lightness
  inversion `L' = PaperL + (InkL − PaperL)·(1 − L)`. Defaults: paper ≈ `#1E1E1E` (OKLab L ≈ 0.2) and ink ≈ `#EDEDED`
  (L ≈ 0.94), with chroma reduced to fit the sRGB gamut. `DarkAppearanceParameters` is a record with these defaults.
- **Image content classification**: `ImageContentClassifier.Classify(ImageFrameBuffer sample)` returns
  `ImageContentClass { ContinuousTone, Monochrome, Bilevel, Unknown }` from colour variance, luminance-histogram
  entropy and the share of near-black/near-white pixels. It is deterministic and documented.
- **PDF dark appearance**: `PdfImageRegion(int PageIndex, IReadOnlyList<PointD> Quad /*4 points, page points*/, RectD Bounds,
  ImageContentClass Class)`; `IPdfDocumentHandle.GetImageRegionsAsync(int pageIndex, CancellationToken)`;
  `PhotoMaskRasterizer.Rasterize(regions, page→tile transform, tileWidth, tileHeight)` returns a `Gray8` mask where
  255 marks a continuous-tone photo (kept in original colours). It is pure and anti-aliased.
- **Canvas tile colour pipeline**: new `init` properties on `CanvasTileLayer`: `DarkAppearance`
  (`DarkAppearanceParameters?`), `PhotoMask` (`ImageFrameBuffer?`, Gray8, same size as the tile), `Adjustments`
  (`GpuAdjustmentStack?`), `GainMap` (`GainMapImage?`, the gain-map tile region plus metadata). A null property means
  that stage is off.
- **HDR**: `HdrDisplayInfo(bool IsHdrActive, double SdrWhiteNits, double MaxLuminanceNits, double MaxFullFrameNits,
  double MinLuminanceNits, string DeviceName)` with `MaxHeadroom` (= max(1, MaxLuminance / SdrWhite) when HDR is
  active, otherwise 1). `IHdrDisplayService.Query(RectD windowRectPhysical)`. `HdrPresentationState(double Headroom,
  double SdrWhiteNits, bool IsHdrDisplay)` and `ICanvasRenderer.SetHdrState(...)`.
  `HdrHeadroomController` is a pure state machine. Its inputs are foreground/active and key-window flags, content peak
  headroom, display max headroom and an injectable clock. It ramps the headroom over **200 ms** with smoothstep
  easing, toward `min(contentPeak, displayMax)` only while foreground, key and the content is HDR, and back to 1.0
  otherwise. It exposes `Current`, `IsRamping` and a `Changed` event.
- **Gain maps** (ISO 21496-1 / Ultra HDR): `GainMapMetadata` (per channel: GainMapMin, GainMapMax, Gamma, OffsetSdr,
  OffsetHdr; plus HdrCapacityMin, HdrCapacityMax and BaseRenditionIsHdr) and `GainMapImage(ImageFrameBuffer Map,
  GainMapMetadata Metadata, byte[]? EncodedMap, byte[]? EncodedMetadata)`. The encoded bytes allow lossless re-muxing on
  save. Also `DecodedImage.GainMap`, `ImageDocState.GainMap` and `ImageEncodeOptions.GainMap` (write Ultra HDR when the
  format is JPEG). `GainMapMath.Weight(displayHeadroom, meta)` and `GainMapMath.Apply(linearSdr, gain, weight, meta)`
  are the reference implementation.
- **Adjustments**: `AdjustmentMath`, the per-pixel reference for the whole `GpuAdjustmentStack` (exposure in stops,
  contrast and highlight/shadow curves that never clip values above 1.0, saturation, temperature/tint as white-balance
  gains, sepia mix, levels black/gamma/white). Sharpness is the one neighbourhood filter: a 3×3 unsharp mask, with the
  formula documented. Also `ImageHistogram` (256 bins for R, G, B and luminance, plus counts above 1.0) and
  `IImageAdjustmentProcessor { Task<ImageFrameBuffer> ApplyAsync(ImageFrameBuffer, GpuAdjustmentStack, GainMapImage?,
  double headroom, CancellationToken); Task<ImageHistogram> ComputeHistogramAsync(ImageFrameBuffer, CancellationToken);
  LevelsSuggestion AutoLevels(ImageHistogram); }`. A `CpuImageAdjustmentProcessor` registers as the fallback.
- **Glass**: `GlassCapsuleKind { Toolbar, MarkupPill, Loupe, Popover }`, `GlassCapsule(int Id, RectD BoundsDips, double
  CornerRadius, GlassCapsuleKind Kind, bool IsAccentFilled)`, `GlassScene(IReadOnlyList<GlassCapsule> Capsules, float
  Intensity, double ScrollOffsetY, double ToolbarBandHeightDips, bool DarkTheme, bool Enabled)`,
  `ICanvasRenderer.SetGlassScene(GlassScene)`, and `event EventHandler<IReadOnlyList<GlassLuminanceSample>>
  GlassLuminanceSampled` with `GlassLuminanceSample(int CapsuleId, double AverageLuminance)`, delivered on the
  render thread with 1–2 frames of latency. Integration additions: `GlassScene.AccentColor` (Windows accent for
  accent-filled capsules; null = renderer default) and `ICanvasRenderer.PollGlassLuminance()` for on-demand hosts.
- **Redaction**: `RedactionOptions(bool RemoveText = true, bool ClipPaths = true, bool ZeroImagePixels = true, bool
  Verify = true)`; `RedactionReport(int GlyphsRemoved, int TextObjectsRebuilt, int PathsRemoved, int PathsClipped,
  int ImagesModified, IReadOnlyList<string> Warnings, bool Verified)`; `IPdfRedactionService.ApplyAsync(IPdfDocumentHandle,
  IReadOnlyList<RedactionRect>, RedactionOptions, CancellationToken)`; `PdfSaveOptions.Sanitize` (a full rewrite with
  no unreferenced objects, never incremental). Save outcome: `IDocumentPersistenceService.SaveDocumentAsync` /
  `SaveDocumentAsAsync` return Core's `DocumentSaveResult` (redaction report, reloaded); `IExportService.GetHdrSupport`
  returns Core's `ExportHdrSupport` for the Export sheet. Fix-step additions: `IPdfRedactionService.RedactToFileAsync`
  (redact a private copy and write it sanitized — the save path, see §4) and `IPdfDocumentHandle.OpenPassword` (reload of
  an encrypted file after a redaction save).

## 2. Liquid Glass (G)

- **One swap chain, same frame.** The canvas `SwapChainPanel` covers the whole canvas column **including the area under
  the 52 DIP toolbar row**, so document content scrolls under the toolbar. After the canvas composite, the renderer
  runs the glass pass into the same back buffer before Present. Capsule XAML backgrounds are transparent while
  refraction is active, and the WinUI icons sit above the panel. Toolbar and content are therefore always in sync, with
  no second compositor surface, no `Windows.Graphics.Capture` and no `Microsoft.UI.Composition` effects. This satisfies
  SPEC §3's "synchronized SwapChainPanel beneath transparent WinUI icons" in the simplest possible way.
- **Per frame:**
  1. Build a 4–5-level dual-Kawase downsample/upsample pyramid of the FP16 canvas, only over the toolbar band and
     around capsules.
  2. Per capsule, in a pixel shader:
     1. Rounded-box SDF.
     2. Rim normal from the SDF gradient.
     3. Snell-law UV offset that grows toward the rim (refractive index about 1.5, bevel width about 25 % of the
        capsule height).
     4. RGB dispersion (a separate UV per channel near the rim).
     5. Blurred sample chosen by `Intensity`: 0 = tinted/frosted (more blur and tint), 1 = ultraclear (little blur,
        strong refraction).
     6. Adaptive tint from the average luminance under the capsule, read from a low pyramid mip.
     7. Fresnel specular rim and a 1 px inner highlight.
     8. Accent-filled capsules, such as the active Markup button, are solid accent colour with a glass rim.
  3. Scroll-edge separation: a soft gradient band under the toolbar row. Its opacity eases from 0 to its maximum as
     `ScrollOffsetY` goes from 0 to 24 DIP. Markup under the toolbar and Markup rows is part of the canvas picture before this
     pass (`CanvasOverlayLayer`, gaps step), so it blurs and fades with the page.
  4. Copy the per-capsule luminance into a small readback ring buffer and raise `GlassLuminanceSampled`. The App flips
     icon foregrounds (dark icons on light content, light icons on dark) with hysteresis.
- **Fallbacks**: when `LiquidGlassPolicy.UseRefraction` is false (transparency off, high contrast or energy saver), the
  host passes `Enabled = false`, the renderer skips the pass, and capsules switch back to the M1 solid Fluent brushes.
  The Settings › General **Liquid Glass Intensity** slider updates `Intensity` live.

## 3. PDF Dark Appearance (D)

- **Bucket separation by inspection, not mutation.** The PDF engine never edits the document for display.
  `GetImageRegionsAsync` walks every page object, recursing into form XObjects. For each image object it takes the
  rotated quad in page space and a downsampled rendering of the image (≤ 64×64), classifies it with
  `ImageContentClassifier`, and caches the results per page and document revision.
- **Per tile**, when `PdfViewState.ShouldApplyDarkAppearance(purpose)` is true, the App sets `DarkAppearance` and a
  `PhotoMask` rasterised from the ContinuousTone regions. The renderer's tile shader converts each pixel to OKLCH,
  applies the lightness mapping and mixes with the original by the mask, so photos stay in their original colours.
  Bucket 1 (background, text, paths, shading, monochrome and bilevel images) inverts onto the dark paper floor with
  hue and chroma preserved, so blue links and orange diagram boxes stay recognisable. Compare with
  `design/reference/macos-dark-toc-view-menu.png`.
- **Bucket 3 — chromatic vector fills keep their colours (owner decision 2026-12-07, macOS parity).** The macOS
  reference keeps the light-blue and orange diagram boxes *and the dark labels on them* in their original colours, while
  neutral (grey/white/black) boxes invert. Rules:
  - The engine's region inspection also walks **filled path objects** (fill mode ≠ none; recursing into forms; fill
    colour from `FPDFPageObj_GetFillColor`, resolved to sRGB). A fill qualifies when its OKLCH chroma ≥
    `DarkAppearanceParameters.ChromaticFillMinChroma` (default 0.035), its alpha ≥ 0.5, and its page-space area is
    between `ChromaticFillMinAreaFraction` (default 0.0005) and `ChromaticFillMaxAreaFraction` (default 0.6) of the
    page (tiny bullets/rules and page-sized backgrounds keep inverting). Shadings and pattern fills are not
    preserved (documented gap).
  - Each qualifying fill becomes a region of class `ChromaticFill` carrying its **exact outline**: the path flattened
    to polygons in page points (Béziers subdivided to ≤ 0.25 pt error) plus its fill rule (nonzero/even-odd) and
    the object's clip bounds. `PhotoMaskRasterizer` gains an anti-aliased polygon path (nonzero and even-odd,
    page→tile transform) and keeps `ContinuousTone` **and** `ChromaticFill` regions (255 = keep). Everything painted
    inside a preserved fill (labels, nested boxes) therefore keeps its original colours, exactly like a photo;
    corners outside a rounded/circular fill still invert.
  - `DarkAppearanceParameters.PreserveChromaticFills` (default true) switches bucket 3 off for tests or future
    settings. The renderer needs no change (it already mixes by the mask).
  - **As implemented (verify step):** the engine applies `DarkAppearanceParameters.Default` thresholds (only
    `PreserveChromaticFills` is honoured at mask time); fill alpha is the constant fill opacity (soft masks and blend
    modes are ignored); a clip is used as its bounding box (non-rectangular and text clips are not cut exactly); form
    objects pass their own clip down to their children. Masks of fills that are axis-aligned rectangles in tile space
    are snapped the way PDFium fills them (`PhotoMaskRasterizer.SnapRectangularFills`), so preserved boxes show no edge
    fringe. **Limits** (bound the inspection, the cache and the per-tile mask work on pages with thousands of paths): an
    outline with more than 20 000 flattened vertices keeps inverting; a page with more than 2 000 qualifying fills or
    200 000 outline vertices in total keeps none of them (the page falls back to two buckets, photos still kept). Known
    effects of the rules: coloured glyphs drawn as filled paths above the minimum area keep their colour, and the outer
    half of a stroke drawn along a preserved fill's edge inverts.
- Strictly per document and never persisted (PdfViewState). It is forced off for Print, Export and Clipboard
  (`PdfRenderPurpose`). Thumbnails follow the document's setting.
- **Highlights**: overlay highlight primitives switch to a dark-aware blend (lighter, less saturated fill with screen-like
  compositing) whenever the page is in dark appearance, so highlighted text stays legible.
  - **As implemented (finish step):** the fill is `DarkAwareHighlight.MapFill` (hue kept, chroma × 0.6, OKLab L 0.62) at
    the item's opacity × 0.55. The Win2D overlay sits in its own composition layer above the canvas swap chain and cannot
    read page pixels, so while a page is in Dark Appearance the App hands these fills to the D3D12 canvas as Core
    `CanvasHighlightLayer`s appended after every page tile, and the overlay skips painting them (it keeps hit-testing,
    selection chrome and editing). The renderer's highlight pass (`HighlightScreenPass`, `Highlight.hlsl`) splits the
    highlights into groups with non-overlapping pixel rectangles; per group it writes 16-sample coverage masks of every quad
    into an R16_UINT target with the logic op OR (exact per-sample union, so abutting line boxes leave no seam and
    overlapping boxes of one highlight are screened once), copies the composited canvas under the group and writes
    `1 − (1 − page)·(1 − colour·alpha·coverage)` per sRGB-encoded channel, with `page` clamped to SDR white (any scRGB
    excess above 1.0 is kept unchanged, so the blend never exceeds the dark page's range). Overlapping highlights land in
    different groups and compose as successive screens. `CanvasHighlightMath` is the CPU reference (WARP tests match it).
    Light appearance, Print, Export and Clipboard are unchanged (dark appearance is off there, so no screen primitives
    exist). A device without logic ops reports `ICanvasRenderer.SupportsHighlightLayers = false` and the overlay keeps the
    source-over fallback. **Decisions:** search hits stay overlay chrome drawn source-over in both appearances (transient
    UI state, not document content; the orange current-hit emphasis must stay saturated and identical in both modes); a
    highlight being created (the tool preview during the drag) is also overlay-drawn until it is committed.
  - **Thumbnails (gaps step):** they are composed like the canvas: the page without overlay-managed markup, the dark mapping, the
    same screen blend on the CPU (`CanvasHighlightMath`; multiply on light paper), then the other markup. Saved and unsaved markup
    is shown in both appearances and each item is drawn once.

## 4. Permanent redaction (R)

- **While editing:** staged hatched boxes (M1 overlay items), plus a **Redaction Selection** mode that turns a text
  selection's quads into staged boxes.
- **On save (or close with save)** the App shows a confirmation sheet saying redaction is permanent. Then
  `IPdfRedactionService.ApplyAsync` runs per page:
  - **Text** — find the characters whose boxes intersect a redaction (PDFium text page →
    `FPDFText_GetTextObject`). A text object fully inside is removed. A partially covered one is rebuilt: same
    font (`FPDFTextObj_GetFont` + `FPDFPageObj_CreateTextObj`), size, colours, render mode and matrix. Surviving
    glyph runs are re-emitted with char codes (`FPDFText_SetCharcodes`) at their original origins, so the remaining
    text stays put.
  - **Paths** — removed when fully inside. When partially inside they are clipped by splitting into copies, each clipped
    to one of the up-to-four rectangles around the redaction, or by an equivalent supported technique. Report it.
  - **Images** — `FPDFImageObj_GetBitmap` → zero the covered pixels (mapped through the inverse image matrix) →
    `FPDFImageObj_SetBitmap`.
  - **Form XObjects** that intersect a redaction have their children moved to page level with the form's matrix
    applied (`FPDFFormObj_RemoveObject` + `FPDFPage_InsertObject`) before the steps above. Anything that cannot be
    handled safely (for example Type 3 glyphs or shadings that cross a redaction) gets a black box painted *and* a
    warning in the report.
  - Then `FPDFPage_GenerateContent`, followed by a **sanitized full save** (`PdfSaveOptions.Sanitize`). Old content
    streams must not survive as unreferenced objects. Prove it by inflating every stream in the saved file and
    searching for the redacted strings. If PDFium's saver keeps orphans, implement a managed garbage-collecting
    rewrite: classic xref tables, xref streams and object streams.
- **As implemented (fix step):** the save runs `IPdfRedactionService.RedactToFileAsync`, which performs the steps above on
  a private copy (`SaveToArray` + reload with the open password) and writes the sanitized result, so a failed write
  leaves the open document, its staged boxes and undo history untouched. Additional rules found necessary in review:
  - every removed annotation (and its pop-up) is emptied (appearance streams, `/V /DV /Contents /RC /TU /T`) and stamped
    with a private marker; the managed rewrite deletes stamped dictionaries even when AcroForm `/Fields`/`/Kids`,
    structure-tree `OBJR`/`/ParentTree`, `/IRT` or `/Popup` still reference them, and prunes fields left without kids;
  - the removed glyph runs (and removed field values) are collected; text strings repeating them (outline titles,
    `/Info`, StructElem `/Alt`/`/ActualText`, annotation contents …) are scrubbed, an XMP packet repeating them is
    dropped, and page `/Thumb` images are always dropped; the written file is searched for the removed runs and a hit
    is reported as a warning (e.g. an unredacted copy on another page). Strings are compared decoded, however they are
    spelled (escapes, spaced hexadecimal digits, UTF-16);
  - both sides of a comparison are brought to one spelling first (`Redaction/TextFolding`: accents, ligatures, hyphens,
    language escapes, spaces), and XML is read with a real reader (`Syntax/XmlText`). An XMP packet that does not hold the text
    stays; one that cannot be read is removed with a warning. XFA data, rich text, scripts and named destinations are cleaned
    (`Redaction/DocumentScrubber`), `/ActualText` of the page content goes with the glyphs it stands for;
  - `RedactionReport.Verified` = nothing under the boxes, no copy in a hidden place, and nothing left unsearched
    (`Redaction/ResidueSearch`). What cannot be searched (an attached docx, zip or picture) is named in a warning.
    `AreasVerified` alone = the boxes are clean. A visible copy on another page is a warning only;
  - a document that was edited while its redactions were written is not replaced by the file: it keeps the edit, the staged
    boxes and its undo history and stays unsaved (`DocumentSaveResult.HasLaterChanges`). When its pages moved in the meantime,
    the save or export is refused (`Export/Internal/PageOrderGuard`), because the boxes could land on other pages;
  - an encrypted file is decrypted **in memory** with the key derived from its open password (standard handler, V1/2/4/5,
    R2 to R6, user or owner password), redacted, scrubbed, and written encrypted again with the same key, `/Encrypt`
    dictionary and `/ID`: both passwords and all permissions stay as they were. The written bytes are opened and decrypted
    again before they are searched, so the report can say verified. Clear text never reaches the disk or a log. When the
    key cannot be derived (another handler, a public-key handler), the report says "not verified" or, with object streams,
    the redaction is refused; the user's file is not touched (`Syntax/PdfStandardSecurity`, `Engine/PrivatePdfCopy`);
  - a form field or free-text box whose value was scrubbed also loses its stored appearance, which would still show the
    old text; viewers draw it again (`/NeedAppearances`);
  - inline images (which PDFium's content generator drops) are identified by parsing the stored content in step with
    the object tree and re-created as image XObjects; a page image lost anyway is reported;
  - stencil masks (`/ImageMask`) under a redaction become fill-coloured RGB images with an `/SMask`, keeping their
    transparency; expanded form children get their clip paths (including the `/BBox` clip) transformed with the form.
- **Export scrubs too (owner decision 2026-12-07).** PDF → PDF Export with staged redactions writes the output through
  `RedactToFileAsync` (same confirmation sheet wording: permanent, plus "the open document keeps its staged boxes");
  PDF → image Export renders pages from a redacted private copy (`RedactToFileAsync` into memory/temp file → open →
  render), never from the live handle. The open document, its staged boxes and undo history are untouched by Export
  (no reload). Batch export of several PDFs applies the same rule per document. The old "export writes /Redact marks"
  warning sheet is removed. Tests prove the exported file (or rendered image pixels) contains no redacted content.
  **As implemented (verify step):** the PDF → image copy is a temporary file in `%TEMP%/PreviewClone/RedactedExports`
  (opened read-only with the open password, deleted when the export ends; files older than 12 h left by a crash are swept);
  a PDF → PDF page subset is extracted from such a redacted copy. The report is returned in `ExportResult.RedactionReport`
  and warnings are shown with the Save wording. Without a redaction engine an export with staged boxes is refused
  (NotSupported), never written unscrubbed. The size estimate ignores staged boxes (measured bytes are discarded). The
  same rule covers every other way pages leave the app: sidebar page drag-out writes a redacted copy through the export
  bus, and Print — which hands a file to the shell print verb, possibly a print-to-PDF driver — prints a redacted
  temporary copy instead of the saved file while boxes are staged. There is no clipboard copy of pages.
- After a redaction save the document **reloads from disk** and its undo history is cleared, because redaction cannot
  be undone once written. Each acceptance test checks four things:
  1. Text extraction of the redacted area is empty.
  2. Text outside it is unchanged, and so are its character boxes.
  3. No inflated stream contains the redacted string.
  4. Image pixels under the box are zero.

## 5. HDR (H)

- **Window gate (App):** subclass the HWND with `SetWindowSubclass` for `WM_ACTIVATE`, `WM_ACTIVATEAPP`,
  `WM_WINDOWPOSCHANGED`/`WM_MOVE`, `WM_DISPLAYCHANGE` and `WM_DPICHANGED`.
  - Also `WM_NCACTIVATE` and WinUI `Window.Activated`, reconciled with `GetForegroundWindow`: a window launched without
    the foreground is already its thread's active window, so a later click brings it forward with only `WM_NCACTIVATE`
    (found in the integration telemetry run).
  - On move or display change, query `IHdrDisplayService` with `GetWindowRect`.
  - Its implementation, in Rendering, enumerates every `IDXGIOutput6` and picks the one with the largest intersection
    (never `GetContainingOutput`). It reads `DXGI_OUTPUT_DESC1` luminance and colour space (HDR =
    `RGB_FULL_G2084_NONE_P2020`), and reads the SDR white level with `DisplayConfigGetDeviceInfo
    (DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL)`.
  - The App feeds `HdrHeadroomController` and ticks it only while it is ramping, then calls `SetHdrState`.
- **Renderer:** in ScRgbFp16 output the present pass scales linear content so that 1.0 = SDR white (`SdrWhiteNits/80` in
  scRGB units) and soft-knee tone-maps highlights to the current headroom. Headroom 1.0 reproduces SDR exactly. Gain-map
  tiles apply `GainMapMath` on the GPU with the weight for the *current* headroom, so the 200 ms focus ramp animates
  the gain map smoothly. Other float HDR content is simply tone-mapped.
- **Gain-map decode (Imaging):**
  - Ultra HDR / ISO 21496-1 JPEG (MPF secondary image + XMP `hdrgm:` and/or the ISO APP2 metadata box).
  - Apple HEIC gain maps only if WIC or libheif expose the auxiliary image; otherwise document it.
  - Keep the base frame Bgra8, set `IsHdr`, set `PeakHeadroom = 2^HdrCapacityMax`, and keep the encoded map and
    metadata bytes.
  - Saving a JPEG that has a gain map re-muxes the original map losslessly (Ultra HDR writer).
- **Adjust Color panel (App + Rendering):** a floating non-modal panel (Tools › Adjust Color…, Ctrl+Alt+C) with:
  - a live GPU histogram with Black, Midtone and White level sliders, Auto Levels and a gray-point eyedropper;
  - Exposure, Contrast, Highlights, Shadows, Saturation, Temperature, Tint, Sepia, Sharpness and Reset All.

  Previews run in the tile shader in linear FP16. The panel commits one undoable, merged command per drag
  (`ImageDocState.Adjustments`). Save/Export bake the stack through `IImageAdjustmentProcessor` (GPU, with CPU
  fallback). Markup burned into HDR frames is linearised first.

## 6. Verification

- Every shader has a WARP readback test against its Core CPU reference: dark mapping, photo mask mix, adjustments,
  gain-map weight, glass sanity checks, histogram and HDR tone-map at headroom 1.0 and 4.0.
- Integration screenshots, compared with the dark reference:
  - a sample PDF with coloured diagram boxes, a photo and a bilevel scan, in Dark Appearance;
  - glass capsules over scrolled colourful content in both themes;
  - the Adjust Color panel on a photo;
  - the HDR gate's telemetry log while focus changes.

  HDR brightness itself needs an HDR monitor; if none is attached, record the telemetry and state that.
