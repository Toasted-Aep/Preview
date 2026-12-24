# Rendering layer progress (key: rendering)

Owner paths: src/PreviewClone.Rendering/**, tests/PreviewClone.Rendering.Tests/**

## Checklist
- [done] D3D12DeviceProvider (factory, debug layer DEBUG-only, HW high-perf -> WARP, ForceWarp option, DeviceLost/HandleDeviceRemoved, RemoveDeviceForTesting)
- [done] D3D12CanvasRenderer (2 frames in flight, RTV + shader-visible SRV heaps, root sig 16 root constants + SRV table + static sampler, DXC SM6.0 PSOs, FP16 canvas, tile upload via GetCopyableFootprints, LRU tile cache, composite, present FP16 scRGB / BGRA8 sRGB-encode, SetMatrixTransform, Resize, ReadbackCanvas, Dispose)
- [done] ICanvasTextureSource seam (internal) for the M2 glass pass
- [done] D3D12CanvasRendererFactory, DxgiOutputLocator (+ pure SelectBestOutputIndex), AddPreviewCloneRendering
- [done] Project builds clean (verified 2026-12-02)
- [done] Tests (forced WARP): 25 passing, 0 skipped (2026-12-02), D3D12 debug layer active on this box (d3d12SDKLayers.dll present) and AssertNoDebugLayerErrors clean

## Gotchas
- Vortice.Dxc 3.8.3 pulls Vortice.Dxc.Native 1.0.5 transitively: ships dxcompiler.dll + dxil.dll for win-x64 and win-arm64 -> no FXC fallback needed.
- ShaderCompiler rejects unsigned DXIL (dxil.dll not loaded) explicitly.
- Swap chain handle = borrowed IDXGISwapChain3*; App never AddRef/Release; re-attach on SwapChainChanged.
- Tests share one ForceWarp provider through the [Collection("Shared WARP device")] fixture (GpuTestSupport.cs); PresentSyncInterval=0 in tests.
- Not tested: real device removal (RemoveDeviceForTesting would remove the process-wide WARP singleton under the other tests).

## Next step
Assignment complete. Only revisit for M2 (glass pass consumes ICanvasTextureSource; HDR gate consumes DxgiOutputLocator).
