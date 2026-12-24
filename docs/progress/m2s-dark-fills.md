# m2s-dark-fills — M2-DESIGN §3 Bucket 3 (chromatic vector fills keep their colours)

Owner paths: src/PreviewClone.Core/**, tests/PreviewClone.Core.Tests/**, src/PreviewClone.Pdf/**,
tests/PreviewClone.Pdf.Tests/**, App canvas dark-appearance tile/thumbnail mask code only.

## Checklist
- [x] Core: ImageContentClass.ChromaticFill (appended), PdfFillRule, PdfImageRegion Outline/FillRule/Clip/KeepsOriginalColors/
      FromOutline (positional ctor + FromQuad unchanged), DarkAppearanceParameters PreserveChromaticFills / ChromaticFillMinChroma
      (0.035) / ChromaticFillMinAreaFraction (0.0005) / ChromaticFillMaxAreaFraction (0.6), ChromaticFillClassifier
      (Chroma/IsChromatic/IsAreaInRange/Qualifies/FillArea), internal PolygonFill (S-H ring clip, slab area, 16-subrow AA)
- [x] Core: PhotoMaskRasterizer outline path (nonzero/even-odd, clip, tile clip), IsKept, overload with parameters,
      SnapRectangularFills (emulates PDFium's pixel-snapped axis-aligned rect fill -> no edge fringe)
- [x] Core tests: ColorMath/ChromaticFillTests.cs, ChromaticFillMaskTests.cs — Core.Tests 675/675 pass
- [x] Pdf: Engine/NativeDocument.Fills.cs (ReadChromaticFill/ReadFillOutline/ReadClipBounds), VisitImages path case +
      clip chain (form object clip inherited by children; image regions now carry Clip too), RedactionGeometry.Flatten
      (tolerance) overload, PageRedactor.ReadSegments internal. No new exports needed (all already bound); explicit
      export-resolution test added (InteropAndWorkerTests). Tests: ChromaticFillRegionTests.cs — Pdf.Tests 97/97 pass
- [x] App: DarkAppearanceTiles.RasterizeMask snaps rect fills, touch test uses IsKept + clip, passes Parameters;
      thumbnails go through the same path. App builds (-p:Platform=x64)
- [x] SampleGen: page 4 of m2-dark-reference.pdf has a labelled colour disc; verifier checks page-1 fills (22) + disc.
      (SampleGen needed an offline restore: `dotnet restore ... --no-dependencies --source %USERPROFILE%/.nuget/packages`.)
- [x] Visual check (CPU reference: render + PhotoMaskRasterizer + DarkAppearanceMath) matches the macOS reference.

## Next step
None — done. Integration: ARCHITECTURE.md §7 should list the new Core contracts (not my path).

## Gotchas
- PDFium (8179) drops a rectangular clip that fully contains its object (CPDF_ContentParser kCheckClip), so a form child
  inside its /BBox has NO clip path; a child crossing the /BBox has the mapped BBox as clip. Form object clips stay on the
  form object (not copied to children) -> VisitImages passes an inherited page-space clip down.
- Clip paths live in the containing stream space (form content space for form children): transform by `parent`.
- PDFium fills axis-aligned rects pixel-snapped (outer rect, trims the less-covered column/row on a tie the right/bottom);
  an exact-AA mask leaves a light 1-px fringe -> App calls PhotoMaskRasterizer.SnapRectangularFills before Rasterize.
