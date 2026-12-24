# M2 contracts (Core) — handoff

Owner key: contracts. Owns src/PreviewClone.Core/**, tests/PreviewClone.Core.Tests/**, docs/ARCHITECTURE.md.

## Items
- [x] Color maths: ColorSpaces/LinearRgb/OkLab/OkLch, DarkAppearanceParameters/Math, ImageContentClassifier, PhotoMaskRasterizer
- [x] Gain maps: GainMapChannel/Metadata/Image, GainMapMath (log2 storage, see gotchas)
- [x] AdjustmentMath, ImageHistogram, LevelsSuggestion, IImageAdjustmentProcessor, CpuImageAdjustmentProcessor
- [x] HDR: HdrDisplayInfo, IHdrDisplayService, HdrPresentationState, HdrHeadroomController (Core.Session)
- [x] Glass DTOs, Redaction DTOs + IPdfRedactionService, PdfImageRegion, PdfSaveOptions.Sanitize
- [x] Additive members: CanvasTileLayer init props, ICanvasRenderer DIMs, IPdfDocumentHandle.GetImageRegionsAsync DIM, DecodedImage/ImageEncodeOptions/ImageDocState.GainMap
- [x] Tests: 87 new cases (ColorMath/*, Imaging/CpuImageAdjustmentProcessorTests, Session/HdrHeadroomControllerTests, Rendering/M2ContractTests); Core tests 626 pass
- [x] ARCHITECTURE.md §7 Milestone 2 contracts (old §7 fix-step notes renumbered §8)
- [x] Acceptance: slnx build 0 errors/0 warnings, Core tests 626/626, slnx rebuilt (2026-12-06)

## Next
- All items done. Layer engineers: see ARCHITECTURE.md section 7 for the new surface.

## Gotchas
- Gain-map GainMapMin/Max and HdrCapacityMin/Max are stored in log2 (stops) like XMP hdrgm and ISO 21496-1; weight formula identical to the linear-form one.
- ManualTimeProvider (tests) now overrides GetTimestamp/TimestampFrequency (HdrHeadroomController uses GetElapsedTime).
- RedactionOptions.PageOrder (init) added so IPdfRedactionService can resolve RedactionRect.PageId -> page index.
- New ICanvasRenderer members and IPdfDocumentHandle.GetImageRegionsAsync are default interface members (no-op / empty).
