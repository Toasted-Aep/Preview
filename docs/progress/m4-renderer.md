# M4 renderer (key: renderer) — handoff note

Owns src/PreviewClone.Rendering3D/** and tests/PreviewClone.Rendering3D.Tests/** (raytracer engineer adds Raytracing/ later).

## Checklist
- [x] 1. HLSL: Shaders/Common.hlsli (root sig RS, FrameConstants), Mesh.hlsl, Screen.hlsl, Environment.hlsl, Splat.hlsl, RadixSort.hlsl
- [x] 2. Internal GPU infra: ShaderLibrary, GpuContext (timeline/deferred release, descriptor heap, upload ring, immediate list), Pipelines
- [x] 3. Scene upload: MeshBuilder, TextureDecoder (IImageCodecRegistry), SceneGpuCache (per-object reuse => incremental)
- [x] 4. Environment (procedural cube, prefilter, SH, BRDF LUT), FramePlanner (lights, CSM, draw lists), FrameRecorder (passes)
- [x] 5. Splats (projection + GpuRadixSort + draw), volumes, external (Storm) frames, gizmo overlay, outline, picking
- [x] 6. Public: D3D12Scene3DRenderer, D3D12Scene3DRendererFactory, ExternalFrames, DI registration
- [x] 7. Tests (~35, WARP) + artifacts/m4/renderer/*.png
- [x] 8. Build 0/0 + tests pass

## Status (session 2)
Items 1-6 code exists (predecessor) and builds 0/0. Runtime fixes so far: no-blend PSO state for R32_UINT (Vortice BlendDescription.Opaque enables blending),
SH projection reduction (divided per thread -> x256), FrontCounterClockwise=true (USD CCW front faces), PSO failure messages include debug-layer text.
Tests: 42/42 PASS via `dotnet test` (2026-12-15): PbrRenderTests 19, SplatTests 4, VolumeAndPickingTests 6, CanvasAndBackendTests 9, smoke 4.
Artifacts: artifacts/m4/renderer/*.png (lit sphere, metal/rough grid, textured quad, studio scene+shadow, grid, splat, volume, canvas outline, gizmo) - checked visually.
Also fixed: splat SH direction normalised in prim space; Dispose doc: detach CanvasContent first.
DONE. Open items only for others: raytracer adds Raytracing/ and flips IsAvailable(Raytracer); Scene3D/App must call SetExternalFrameProvider for Storm.

## Next step
None (milestone item complete). Run tests with scratchpad rt.sh pattern: build both projects, then run tests/.../bin/Debug/net10.0-windows10.0.26100.0/PreviewClone.Rendering3D.Tests.exe -class <FQN> (dotnet test --filter is flaky here: 'No test matches').

## Gotchas
- Vortice 3.8.3: CreateRootSignature(byte[] blob) exists (root signatures come from HLSL [RootSignature(RS)]).
- Reflection dumps of Vortice: scratchpad refl tool (GetTypes throws ReflectionTypeLoadException; use e.Types).
- D3D12 debug layer IS installed (System32/D3D12SDKLayers.dll) and active in Debug test runs: GpuContext.DebugMessages() appends it to PSO errors.
- Internal test hooks: D3D12Scene3DRenderer.GpuScene, SceneRenderer.TryGetMeshGpu/Splats, GpuContext.ReadBuffer/WriteBuffer.
