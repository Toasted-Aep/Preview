# M3 Vision (key: vision) — handoff checklist

Owned: src/PreviewClone.Vision/**, tests/PreviewClone.Vision.Tests/**.

- [x] 0 csproj: Microsoft.WindowsAppSDK.AI 2.7.0 compile-only (VersionOverride, PrivateAssets=all) + embedded catalog
- [x] 1 ModelManager + embedded catalog + HttpListener tests
- [x] 2 OnnxRunner (+DXGI adapter locator, preprocessing, guided filter) + tiny ONNX protobuf builder tests
- [x] 3 CPU segmentation (GMM + BK max-flow GrabCut) + IoU tests
- [x] 4 Windows.Media.Ocr backend + integration test
- [x] 5 Tier 1 adapter (Windows AI) behind internal seam + fake tests
- [x] 6 VisionService routing + DI + tests
- [x] 7 Flat-form detector + tests
- [x] 8 TextLayerProvider + tests
- [x] 9 Real catalog metadata (sha/size via public HF API metadata only)

Next step: DONE (all items 0-9). Final state 2026-12-08: Vision builds clean (0 warnings); Vision.Tests 57 pass / 0 skip (DirectML + Windows OCR run here). 12 MP CPU segmentation 1107 ms (budget < 1.5 s). Open for others: App onnxruntime.dll conflict fix (App csproj, not owned) + ARCHITECTURE §9 note; Core change requests in final report.
Gotchas:
- WinAppSDK 2.7.0 AI has NO ImageForegroundExtractor -> Tier 1 foreground = ImageObjectExtractor with whole-image rect hint.
- GpuAdapterInfo has no LUID -> Vision matches DXGI adapter by VisionOptions.AdapterLuid, else by description (coreChangeRequest).
- IPdfDocumentHandle has no Revision (only concrete PdfiumDocumentHandle.Revision) -> TextLayerProvider reads a public
  long Revision property by reflection when present (coreChangeRequest).
- ONNX: Onnx/ (DxgiAdapterLocator, TensorPreprocessor+InputPlacement (top-left letterbox), MaskPostprocessor, OnnxRunner,
  OnnxModelSession (float tensors only), OnnxSegmenter cutout+SAM). Tests: TestSupport/OnnxModelBuilder (protobuf, IR8/opset13);
  7 Onnx tests pass incl. DirectML EP (works on this machine in the test process: 1.24.4 onnxruntime.dll + DirectML.dll).
- OCR: Ocr/WindowsMediaOcrEngine (internal IOcrBackend seam; ResolveLanguage static + ResolveLanguageFor instance; x2 upscale
  < 1000 px). OCR langs here: en-GB, it-IT, tr. Tests use TestSupport/TextRaster (GDI DIB text; test csproj AllowUnsafeBlocks). 3 pass.
- Tool gotcha: a stray "sed: unterminated s" line appears in Bash output from the shell profile; ignore it.
- Tier 1: WindowsAi/ IWindowsAiPlatform (seam) + WindowsAiPlatform (only file touching Microsoft.Windows.AI.*, NoInlining) +
  WindowsAiBackend (status cache, precise reasons, StatusChanged, BuildHint). In tests the real platform -> NoRuntimeReason. 9 tests pass.
- Code written (builds): VisionService.cs (routing, readiness cache, EnsureReady downloads w/ consent), Forms/FlatFormDetector +
  FormDetectionContext (VisionService.DetectFormFieldsAsync OCRs the page for labels when no context), TextLayers/TextLayerProvider
  (native words via GetTextRectsAsync, y-up quads TL=(X,Y+H); scanned = <20 chars && image coverage >= 0.4; OCR at 300 DPI;
  ref-counted cancellable pending passes), DI in ServiceCollectionExtensions (removes NullVisionService registrations).
- Catalog: birefnet-lite (MIT, HF onnx-community rev de15b22), mobilesam encoder+decoder multi (MIT, HF Acly rev 0d3b403); sha/size from HF LFS API. SAM encoder input adapts to rank-3 HWC raw (built-in preprocess) exports. Full run: 57 pass / 0 skip.
