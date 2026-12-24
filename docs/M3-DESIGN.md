# Milestone 3 — Two-tier on-device AI, Forms & Signature Vault, Local Versioning

Approved by the owner on 2026-12-07 ("Settle both, then M3"). This document is **binding** for Milestone 3 work; it
extends SPEC §4 (forms, Signature Vault), §5 (Remove Background / Copy Subject), §7 (two-tier AI), §8 (persistence,
Version Store) and Appendix B. Milestone 4 (3D) stays locked: interfaces/disabled UI only.

## Scope

| Key | Feature | Section |
|---|---|---|
| V | Unified Vision Service: readiness, tier routing, model manager with one-time consent | §2 |
| T | Live Text: OCR text layer for images and scanned PDF pages, selection/copy/search, data detectors | §3 |
| B | Remove Background / Copy Subject (images; PDF image objects) | §4 |
| A | Alt-Text (NPU generator or manual editor) | §5 |
| F | Forms: native AcroForm editors, flat-form detection, double-click field insertion, personal-info AutoFill | §6 |
| S | Signature Vault: draw / webcam / image capture → clean vector signature, encrypted vault, optional sync, placement | §7 |
| L | Local Version Store, Revert To, Version History browser, opt-in Auto-Save | §8 |

## 0. Ground rules for this machine and for the product

- **No downloads during development.** Model weights and binaries are never downloaded. Every ONNX code path is
  tested with tiny ONNX models the tests generate themselves (hand-encoded protobuf: e.g. `Input → Sigmoid(ReduceMean)`
  producing a mask of the right shape). Real model files are fetched only by the shipped app, at runtime, after the
  end user consents (§2).
- **Tier 1 (Copilot+ NPU, `Microsoft.Windows.AI.Imaging`/`.Text` from WinAppSDK 2.7.0 `Microsoft.WindowsAppSDK.AI`)**
  needs a Copilot+ PC and, for an unpackaged app, may need package identity. The adapter must call
  `GetReadyState()`/`EnsureReadyAsync()` defensively (catch `COMException`/`TypeLoadException`/
  `UnauthorizedAccessException`, `ApiInformation` checks) and report `VisionTier.Unavailable` with a precise reason
  ("needs a Copilot+ PC" / "needs package identity" / "model not installed") instead of crashing. It cannot be exercised
  here; keep it thin and covered by fakes.
- **ONNX Runtime**: `Microsoft.ML.OnnxRuntime.DirectML` 1.24.4 (pinned). The App output must contain exactly one
  `onnxruntime.dll` (check that the WinAppSDK ML component does not ship a conflicting one; if it does, resolve it
  deliberately — exclude one side — and document). Sessions use the DirectML EP on the shared D3D12 adapter
  (`AppendExecutionProvider_DML(adapterIndex)` matching `IGpuDeviceProvider.Adapter` LUID) with CPU EP fallback.
- **Licences**: only permissively licensed models in the catalog (MIT/Apache-2.0/BSD). RMBG-1.4/2.0 are
  non-commercial and **must not** be the default. Default cutout model: an Apache/MIT matting/segmentation model
  (e.g. BiRefNet-lite or IS-Net/u2netp class); SAM-class (Apache-2.0, e.g. MobileSAM/EfficientSAM) for
  point-prompted object extraction. The catalog records name, licence, URL, size and SHA-256; URLs are configuration,
  not hard-coded in engines.
- All personal data (signatures, personal info, version snapshots) stays on the device unless the user turns on sync
  to a folder they choose.

## 1. Core contracts (added before any layer work)

Additive only (no renames/removals of M1/M2 members); defaults on interfaces where an existing implementation must
keep compiling. Namespaces: `Abstractions.Vision`, `Abstractions.Forms`, `Abstractions.Signatures`,
`Abstractions.Persistence`, pure logic under `PreviewClone.Core.Vision` / `.Forms` / `.Signatures` / `.Versioning`.

- **Vision**
  - `VisionCapability` gains `TextSummarization` (Tier 1 only; the M1 "Summarize with AI…" menu item).
  - `VisionReadiness` gains init props `RequiresDownload`, `DownloadSizeBytes`, `ModelId`, `Licence`.
  - `IVisionService` gains (default members throwing `NotSupportedException` so `NullVisionService` compiles):
    `RecognizeTextAsync(ImageFrameBuffer, OcrOptions, ct) → OcrResult`; `ExtractForegroundAsync(ImageFrameBuffer,
    ForegroundOptions, ct) → AlphaMask`; `ExtractObjectAsync(ImageFrameBuffer, ObjectPrompt, ct) → AlphaMask`;
    `DescribeImageAsync(ImageFrameBuffer, ct) → string`; `DetectFormFieldsAsync(ImageFrameBuffer, FormDetectOptions,
    ct) → IReadOnlyList<DetectedFormField>`; `SummarizeAsync(string, ct) → string`; event `ReadinessChanged`.
  - DTOs: `OcrOptions(LanguageTag?, MinConfidence)`; `OcrResult(Lines, LanguageTag, Tier)` → `OcrLine(Text, Words,
    Quad, Angle)` → `OcrWord(Text, Quad, Confidence)` in **source-pixel** coordinates; `AlphaMask(Width, Height,
    byte[] Alpha, Tier)` (Gray8, 255 = subject); `ForegroundOptions(Refine)`; `ObjectPrompt(Points, Box?)`;
    `FormDetectOptions(DpiX, DpiY)`; `DetectedFormField(Kind {Text, Comb, Checkbox, Signature}, RectD Bounds (pixels),
    int CombCells, string? NearbyLabel, double Confidence)`.
  - `IModelManager`: `GetModels()`, `GetState(modelId)` (`NotInstalled/Downloading/Installed/Corrupt`),
    `DownloadAsync(modelId, IProgress<double>, ct)` (HTTP range-resume into a temp file, SHA-256 verify, atomic move to
    `%LocalAppData%\PreviewClone\Models\<id>\`), `Delete(modelId)`, `ModelPath(modelId)`; `ModelDescriptor(Id, Name,
    Capability, Licence, Uri, SizeBytes, Sha256, InputSpec)`. Consent is recorded in preferences
    (`AiDownloadConsent`: Unknown/Granted/Declined) — asked **once**.
  - Pure helpers in `Core.Vision`: `DataDetector` (URLs, e-mail, phone numbers, dates, IBAN-like numbers, with
    ranges into the text) and `OcrGeometry` (word/line quads → PDF points or image pixels via the M1 coordinate
    mappers; reading-order sort; selection hit-testing over quads).
- **Live Text state**: `TextLayer` (per page/frame: lines/words with quads in document space, source
  `Native|Ocr`, `LanguageTag`) and `ITextLayerProvider` (`GetTextLayerAsync(document, pageIndex, ct)` merging the PDF
  text layer with OCR for scanned pages/images, cached by page id + revision).
- **Forms** (`Abstractions.Forms`): `PersonalInfoProfile` (name parts, e-mail, phone, address lines, city, region,
  postal code, country, date of birth, company, custom key/values); `IPersonalInfoStore` (load/save, DPAPI);
  `FormFieldSuggestion(FieldId, ProfileKey, Value, Score)`; pure `AutoFillMatcher` (label text → profile key via a
  documented multilingual keyword table: en, de, fr, es, it, nl, pt, tr; Levenshtein/token scoring; date formatting by
  culture); `VirtualFormField` (detected or manual field: page, bounds in PDF points, kind, comb cells, value) and
  `IFormFieldService` (native AcroForm read/write via the PDF handle: `GetFieldsAsync`, `SetValueAsync(field, value)`
  for text/checkbox/radio/combo/list with undo through the CommandStack).
- **Signatures** (`Abstractions.Signatures`): `VectorSignature(Id, Name, CreatedAt, Strokes | Outlines, Bounds,
  Baseline, Source {Drawn, Camera, Image})` where strokes are pressure-carrying polylines and outlines are filled
  closed Bézier/polygon paths in a normalised coordinate space (height 1.0, baseline at y = 0.75); `ISignatureVault`
  (`List`, `Add`, `Rename`, `Delete` (tombstone), `Changed` event, `SyncAsync`); `ISignatureCapture`
  (`FromStrokes(points+pressure)`, `FromImageAsync(ImageFrameBuffer, SignatureCaptureOptions)` → `VectorSignature` +
  diagnostics); pure geometry in `Core.Signatures`: stroke smoothing (Catmull–Rom → cubic Bézier fitting, Schneider
  error-bounded), pressure-to-width outline expansion, normalisation.
- **Overlay**: new markup item `SignatureItem(SignatureId, VectorSignature snapshot, Bounds, Color)` (aspect-locked
  resize; colour black/blue/custom) and `FormTextItem` (flat-form value typed into a virtual field; comb spacing).
  PDF round-trip: SignatureItem ⇄ `/Stamp` annotation with a generated `/AP` (filled paths), marked with a private
  key so it re-imports as a signature; FormTextItem ⇄ `/FreeText` without border. Images: burned into pixels on save.
- **Versioning** (`Abstractions.Persistence`, extending the M1 declarations): `IVersionStore` gains `GetAsync(id)`,
  `OpenReadAsync(id) → Stream`, `DeleteAsync(id)`, `PruneAsync(RetentionPolicy, ct) → PruneReport`, `StatsAsync`,
  `ListByIdentityAsync(FileIdentity)`, `MarkAsync(id, VersionMark {LastOpened, LastSaved, BeforeRestore, Manual})`;
  `VersionInfo` gains init props `Identity`, `Mark`, `StoredBytes`, `DocumentKind`; `RetentionPolicy(KeepAllFor,
  HourlyFor, DailyFor, WeeklyFor, MaxBytesPerFile, MaxBytesTotal)` with defaults 24 h / 7 d / 30 d / 1 y / 512 MB /
  4 GB and pure `RetentionPlanner` (deterministic: which versions survive); `IAutoSaveCoordinator` (`Attach(document)`,
  idle debounce, `FlushAsync`, `Enabled`); `PersistenceMode.AutoSave` behaviour documented.
- **Preferences**: `DefaultSaveBehaviour` (Explicit/AutoSave, now enabled), `AiDownloadConsent`, `SignatureSyncFolder`,
  `LiveTextEnabled` (default true), `PreferredOcrLanguage`.
- **Integration additions** (accepted change requests; see ARCHITECTURE §9): `GpuAdapterInfo.Luid`,
  `IPdfDocumentHandle.Revision`, `FormDetectOptions.TextLines`/`ExistingWidgets`, `ISignatureVault.SyncFolder`,
  `PersonalInfoProfile.Custom` never null, radio `FormFieldValue` as export-value text.

## 2. Vision Service (V)

- Project `src/PreviewClone.Vision` (+ `tests/PreviewClone.Vision.Tests`), DI `AddPreviewCloneVision()` replacing
  `NullVisionService`.
- **Routing per capability** (first ready tier wins; readiness cached, refreshed on `ReadinessChanged`):

  | Capability | Tier 1 (NPU) | Tier 2 GPU/CPU | CPU fallback |
  |---|---|---|---|
  | TextRecognition | `TextRecognizer` | `Windows.Media.Ocr.OcrEngine` (installed language packs; pick by `PreferredOcrLanguage` → user profile languages) | — |
  | ForegroundExtraction | `ImageForegroundExtractor` | ONNX cutout model on DirectML | classical segmentation (below) |
  | ObjectExtraction | `ImageObjectExtractor` + hint | ONNX SAM-class model | foreground pipeline seeded by the prompt |
  | ImageDescription | `ImageDescriptionGenerator` | — (manual editor) | — |
  | FormLayoutDetection | — | optional ONNX layout model | **line/grid heuristic (always available)** |
  | TextSummarization | `TextSummarizer`/LanguageModel | — | — |

- **Model manager**: catalog JSON shipped with the app (`Assets/models.catalog.json`), consent sheet (model name, size,
  licence, source host; "Download" / "Not now"; remembered), progress UI, SHA-256 verification, corrupt-file recovery,
  Settings › General "On-device AI" card listing models with Delete. Network errors never crash; offline → readiness
  reason.
- **ONNX runner**: shared `OrtEnv`, one session per model, lazy; DirectML EP on the app adapter (falls back to CPU EP);
  inputs letterboxed/normalised per `InputSpec` (size, mean/std, layout NCHW, colour order); outputs resized back with
  bilinear + guided-filter refinement (radius ~ 8 px at source scale, eps 1e-3) for clean hair/edges.
- **CPU fallback segmentation** (no model, offline): border-seeded colour GMMs (5 components fg/bg) + graph cut
  (Boykov–Kolmogorov max-flow on a downscaled ≤ 512 px grid, 8-neighbourhood, contrast-sensitive pairwise term) +
  2 iterations (GrabCut-style) + guided-filter matte at full resolution. Reported as `CpuFallback` with "lower quality"
  reason so the UI can suggest the model.
- **Flat-form heuristic**: render page at 150–200 DPI grayscale → Sauvola binarisation → morphological horizontal/vertical
  line extraction (structuring elements ≈ 1/40 page width) → underline segments (≥ 0.6 in, no box above) = Text fields;
  rectangles from line intersections = boxes (square ≈ 0.12–0.3 in → Checkbox; wide boxes → Text; evenly divided
  boxes → Comb with cell count); fields overlapping existing text/AcroForm widgets are discarded; labels = nearest text
  to the left/above from the text layer. Deterministic, tested on generated forms.

## 3. Live Text (T)

- Images and **scanned PDF pages** (page has no/almost no native text but large image coverage) get an OCR text layer
  in the background after open (low priority, cancellable, cached per page revision; Settings toggle). Native PDF text
  always wins; OCR fills only pages/regions without native text.
- Interaction: I-beam over recognised text, drag-select across words/lines (reading order), Ctrl+C copies text,
  Ctrl+A on an image selects all recognised text, right-click → Copy / Look Up (opens default browser search only after
  explicit click) / Copy Link / Copy Phone / Copy Address; data detectors underline on hover.
- **Search** includes OCR text (hits drawn on canvas like native text; sidebar shows the page).
- Inspector shows recognised language and tier.
- Optional **Export › "Embed recognised text"** for PDFs with OCR pages: invisible text (render mode 3, standard font,
  per-word placement via `FPDFPageObj_CreateTextObj`/`FPDFText_SetText` + matrix) so the exported PDF is searchable.

## 4. Remove Background / Copy Subject (B)

- **Images**: toolbar *Remove Background* runs `ExtractForegroundAsync` on the current frame (EXIF-normalised) →
  undoable command applying the mask as alpha (premultiplied BGRA / FP16 for HDR). The **alpha guardrail** applies
  (JPEG/BMP etc. → Convert to PNG / Cancel first). Gain-map images: the gain map is dropped when alpha is added
  (documented). Marching-ants preview of the mask before commit is optional; Undo restores pixels exactly.
- **Copy Subject** (Edit menu + context menu, and long-press/right-click on the subject): `ExtractObjectAsync` with the
  click point as prompt (or full foreground when no point) → clipboard PNG with alpha + `DeviceIndependentBitmap`.
- Selections: *Instant Alpha* and *Smart Lasso* (SPEC §5) may reuse the mask machinery but are **not** required in M3.
- **PDF**: enabled when a single image object is selected on the page (click with the selection tool on an image
  region from M2's region inspection) → extract → replace the image object's pixels with the cut-out + `/SMask`
  (same technique as the M2 stencil-mask fix) as one undoable structural edit; Copy Subject works on any rendered PDF
  region.
- Busy UI: progress shimmer on the capsule; Esc cancels.

## 5. Alt-Text (A)

- Inspector › General "Alt Text" field for images (and selected PDF image objects): *Generate* (Tier 1
  `DescribeImageAsync`; hidden when unavailable) or type manually.
- Images: stored in XMP `Iptc4xmpCore:AltTextAccessibility` (+ `dc:description` if empty) through the Metadata
  writer; saved with the file.
- PDFs: tagged PDFs → `/Alt` on the `Figure` StructElem owning the image's MCID; untagged PDFs → explain that alt text
  needs a tagged PDF (no structure fabrication in M3).

## 6. Forms & AutoFill (F)

- **Form Filling row** (existing toggle): native AcroForm widgets get WinUI editors positioned over them (text incl.
  multiline/comb/max length, checkbox, radio, combo, list), Tab order = widget order, values written through
  `IFormFieldService` (PDFium `FPDFAnnot_SetStringValue` / appearance regeneration via `FPDF_FFLDraw`-compatible
  path or `FORM_` APIs), undoable, saved with the document.
- **Flat forms**: when the row opens on a page without AcroForm fields, run `DetectFormFieldsAsync` → show detected
  virtual fields (subtle accent outline); click to type → `FormTextItem`; checkbox click → ✓ item; comb fields space
  characters per cell. **Double-click** anywhere adds a manual text field at the baseline under the cursor.
- **AutoFill**: the row has an *AutoFill* button and per-field suggestion chips: `AutoFillMatcher` maps the field's
  label (AcroForm name/tooltip or nearby text) to the profile; one click fills all confident matches (≥ threshold) as one
  undo step. The profile is edited in Settings › General ("Personal information", DPAPI-protected, never synced).

## 7. Signature Vault (S)

- **Capture sheet** (Markup row › Sign › Create Signature…): tabs *Trackpad/Pen* (pointer canvas: pen pressure,
  touch, mouse; "Press any key when finished"; Clear), *Camera* (MediaCapture preview; user holds the signature on white
  paper; Capture freezes the frame; corners auto-detected and draggable), *Image file* (open PNG/JPEG/HEIC/PDF page).
- **Image pipeline** (Camera/Image, pure C#, testable): grayscale → paper quad detection (Canny-like gradients +
  contour → largest convex quad, fallback full frame) → perspective correction (homography, bilinear) → illumination
  flattening (large-radius background estimate division) → Sauvola binarisation → speck removal (connected components
  < k px) → **baseline detection** (robust line fit to the lowest stroke pixels per column / horizontal projection
  peak) → deskew → contour tracing (Moore neighbour, holes) → Potrace-style polygon optimisation + cubic Bézier
  fitting (≤ 0.5 px error) → normalised `VectorSignature` with `Outlines`. Drawn signatures keep `Strokes` (smoothed,
  pressure → width).
- **Vault**: `%AppData%\PreviewClone\SignatureVault\vault.bin` = DPAPI(CurrentUser)-protected JSON; atomic writes.
  **Optional sync** (Settings › General › Signature Vault sync folder, e.g. a OneDrive folder): mirror file
  `PreviewClone.signatures.vault` encrypted with AES-256-GCM, key from a user vault passphrase (PBKDF2-SHA256, 600 000
  iterations, random salt in the header); merge = per-signature last-writer-wins by `ModifiedAt` with tombstones;
  conflicts never lose a signature. No passphrase → sync off. The passphrase is never stored in plain text (DPAPI-cached
  derived key).
- **Placement**: Sign menu shows vault thumbnails; choosing one places a `SignatureItem` at the centre of the visible
  page (or where clicked), aspect-locked, colour picker; PDF save → `/Stamp` with `/AP` (§1), images → burned in.
  This is a visual signature, **not** a cryptographic digital signature (documented; PDF `/Sig` fields stay
  read-only).

## 8. Local Version Store, Revert, Auto-Save (L)

- Project `src/PreviewClone.Versioning` (+ tests), DI `AddPreviewCloneVersioning()`.
- **Identity**: `IFileIdentityService` via `CreateFile` (FILE_FLAG_BACKUP_SEMANTICS, share all) +
  `GetFileInformationByHandleEx(FileIdInfo)` (128-bit id + volume serial); fallback
  `GetFileInformationByHandle` (64-bit); non-NTFS/network → path-keyed with a flag. Renames/moves on the same volume
  keep history; a path whose identity changed (file replaced by another app) starts a new chain but old versions stay
  listable by path.
- **Store**: `%LocalAppData%\PreviewClone\Versions\versions.db` (Microsoft.Data.Sqlite, WAL, `user_version` schema
  migrations) + `blobs\ab\cd\<sha256>.br` (Brotli, content-addressed, dedup, refcounted). Tables: `files(id, volume,
  file_id_hi, file_id_lo, path, kind, created)`, `versions(id, file_id, created_utc, reason, mark, size, stored, hash,
  label)`, `blobs(hash, size, stored, refs)`. All writes in transactions; blob written + fsynced before the row; GC
  removes unreferenced blobs; crash-safe (orphan blob sweep on start).
- **When snapshots are taken**: first open in a session (`LastOpened`, only if content differs from the newest
  version), immediately **before** every save overwrites the file (pre-save state), after a successful save
  (`LastSaved`), before Restore (`BeforeRestore`), on Auto-Save flushes, and manual "Save a Version" (Ctrl+S in
  Auto-Save mode). Snapshots run off the UI thread; failures are logged and never block saving — except the
  `BeforeRestore` snapshot: Restore is destructive, so it is aborted with an error when the current file cannot be kept
  (fix step).
- **Permanent redaction and added passwords purge the history** (owner-level privacy rule, fix step): a save that
  applies staged redactions takes **no** pre-save snapshot and afterwards deletes every earlier version of the file's
  chain(s) (blobs garbage-collected), forgets the Last Opened version and keeps only the new Last Saved one; the same
  purge runs when a save or export re-writes the open file with a password or redactions. The redaction sheet says so.
  Otherwise File › Revert To would bring the "permanently" removed content back.
- **Retention** (`RetentionPlanner`, run at start-up and after snapshots, throttled): keep all for 24 h, hourly for
  7 days, daily for 30 days, weekly up to 1 year; per-file and total byte caps prune oldest first; `LastOpened` of open
  documents is never pruned; a chain's newest version is kept while its file still exists (a deleted file's history ages
  out like any other version), and if the store is still above the total cap the newest versions of the least recently
  touched chains go too, so the 4 GB cap holds. Settings › General › Version History shows the store size and offers
  *Delete All Versions…* (fix step).
- **UI**: File › Revert To › *Last Opened* / *Last Saved* / *Browse All Versions…* (replaces the M1 disabled item).
  **Version History browser**: full-window split view — left: the current document (live, read-only while browsing),
  right: the selected version rendered by the normal engines from a temp copy (read-only document); a vertical
  timeline of versions (date, reason, size) with keyboard navigation; buttons *Restore* (snapshot current first,
  atomic `File.Replace`, reload, undo cleared), *Restore a Copy* (writes "name (restored yyyy-MM-dd HHmm).ext" next
  to the file and opens it), *Done*. PDFs and images supported (3D later).
- **Auto-Save** (Settings › General › Default Save Behaviour, now enabled): documents save silently 5 s after the last
  edit, on window deactivate and on close (no "Save changes?" prompt), each flush preceded by the pre-save snapshot;
  title subtitle shows "Edited"/"Saved"; Undo still works within the session; staged redactions are never auto-saved
  (they require the explicit permanent-redaction confirmation) — documents with staged redactions fall back to
  explicit save; encrypted PDFs keep their password.

## 9. App integration and UX rules

- Replace the Milestone 3 disabled entries (Remove Background, Summarize with AI…, Sign, Revert To, Auto-Save choice)
  with working ones; capabilities that are not ready show a reason tooltip and, where a download would fix it, the
  consent sheet. Milestone 4 entries stay disabled.
- Every long operation is cancellable, off the UI thread, and shows progress in the capsule/sheet. All new UI follows
  `design/VISUAL-SPEC.md` (sheets drop from the top centre; Segoe Fluent Icons; no Apple branding).

## 10. Verification

- Unit tests for all pure logic (data detectors, OCR geometry, AutoFill matcher, retention planner, signature
  geometry/vectorisation on generated images incl. a perspective-warped synthetic signature, flat-form heuristic on
  generated forms, CPU segmentation on generated foreground/background images with IoU ≥ 0.9, ONNX runner with
  hand-built ONNX models, model manager with a local HTTP listener serving test files incl. resume and bad hash,
  version store CRUD/dedup/GC/crash-recovery/identity-follows-rename, Auto-Save debounce with a fake clock).
- Integration: OCR on a generated scanned PDF page and image using the installed Windows OCR language (skip with
  reason if none installed); screenshots `artifacts/screenshots/m3-*.png` of Live Text selection, Remove Background
  result (CPU fallback), consent sheet, flat-form fields + AutoFill, Signature capture sheet + placed signature,
  Version History browser.
