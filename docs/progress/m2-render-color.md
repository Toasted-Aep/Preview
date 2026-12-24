# M2 render-color (key: render-color) — handoff

Owns src/PreviewClone.Rendering/**, tests/PreviewClone.Rendering.Tests/**.

## Checklist
- [done] Shaders/ColorPipeline.hlsli (decode, gain map, adjustments, OKLCH dark, mask mix) included by Canvas.hlsl and ImageCompute.hlsl (ShaderCompiler expands `#include "X"` from embedded resources; csproj embeds *.hlsli)
- [done] Root signature v2 (CanvasPipeline): b0 16 consts, t0 tile, t1 gain map, t2 mask (3 tables), b1 root CBV ColorParams (Internal/ColorParams.cs + ColorParamsBuilder), s0
- [done] Cache: CachedTile bundles main + gain-map + mask textures (LRU bytes updated by Remove+Add); identity = WeakReference to source buffer
- [done] Present: SetHdrState; scRGB = PresentToneMap (knee 1+0.75(H-1), exp shoulder) * SdrWhiteNits/80; Sdr8 = clamp + sRGB; gain-map weight uses effective headroom (1 when output is BGRA8)
- [done] Frame stages composite -> RecordPostComposite (ICanvasPostCompositePass) -> RecordPresent; SetGlassScene stores; GlassLuminanceSampled raised only via RaiseGlassLuminanceSampled; ReadbackPresentedFrame (internal) renders present into a probe texture
- [done] Existing 25 tests still pass after the renderer rewrite
- [done] HdrDisplayService (+ Internal/DisplayConfigInterop CCD P/Invoke; pure Compose / SdrWhiteLevelToNits)
- [done] GpuImageAdjustmentProcessor (Shaders/ImageCompute.hlsl CSAdjust + CSHistogram, Internal/ImageComputePipeline; 1024 blocks + 1px apron; CPU fallback) + DI (replaces CpuImageAdjustmentProcessor registrations, HdrDisplayService)
- [done] Tests (WARP, forced): 61 pass / 0 skipped (25 M1 + 36 new: ColorPipelineTests, PresentAndGlassSeamTests, GpuImageAdjustmentProcessorTests, HdrDisplayServiceTests) -- verified 2026-12-07

## Next step
Assignment complete. Possible follow-ups: pipeline the bake blocks (currently one submit+wait per 1024 block); glass engineer plugs into the seam below.

## Glass seam (for the glass engineer)
- Implement `Internal/ICanvasPostCompositePass` and set `D3D12CanvasRenderer.PostCompositePass` (renderer owns/disposes it).
- `Record(in CanvasPassContext)` gets device, open command list, FP16 canvas (+RTV, SRV), the renderer's shader-visible SRV heap (DescriptorAllocator: allocate own indices), frame UploadArena, size, composition scale, ToolbarBandPixels, GlassScene, HdrPresentationState, frame serial, device generation.
- Canvas is PixelShaderResource on entry and must be left so. Draw capsules into the canvas (present tone-maps everything). Release in ReleaseDeviceResources (device loss). Deliver luminance via `RaiseGlassLuminanceSampled`.

## Gotchas
- Debug layer active on this box: every draw binds all 5 root params (null SRV index 0 / per-frame neutral CBV).
- HLSL 2021: no vector ternaries -> Select3 helper.
- `python3` in Git Bash is the Store stub and hangs: never use it.
