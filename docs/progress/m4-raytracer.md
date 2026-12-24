# M4 raytracer (key: raytracer) — handoff note

Owns src/PreviewClone.Rendering3D/Raytracing/**, tests/PreviewClone.Rendering3D.Tests/Raytracing/**, minimal hooks in
D3D12Scene3DRenderer / D3D12Scene3DRendererFactory / Internal/SceneRenderer (+FrameInputs) to route Raytracer + Photoreal.

## Design (decided)
- DXR 1.1 *inline* raytracing (RayQuery in a cs_6_5 compute megakernel): no state objects / shader tables.
- Own root signature (HLSL string in Raytracing/PathTracerShaders.cs; shaders are C# raw strings, no csproj edit).
  Bindless via unbounded descriptor tables bound at the 3D SRV heap start: material textures = renderer's material
  tables (DescriptorBlock.Start + slot), volume 3D textures = VolumeGpu.Table.Start, mesh VB/IB = transient raw SRVs.
- Materials: reuse SceneRenderer._materialBuffer (MaterialConstantsData, stride 768) as StructuredBuffer.
- BSDF: albedo-scaled layering (diffuse weight 1 - E_spec(mu)) so white diffuse in white furnace = 1.0 exactly;
  E_spec from a CPU-built LUT shared by GPU (uploaded) and CPU tracer. Transmission weight = 1 - opacity (ior=1: straight).
- Environment: CPU port of Environment.hlsl EnvironmentRadiance -> 512x256 equirect + marginal/conditional CDFs.
- Compositing: tracer writes radiance+device depth; SceneRenderer main pass draws a fullscreen composite (SV_Depth)
  instead of sky+meshes; grid, splats (rasterised, depth-tested), ID pass, output, overlays unchanged.
- WARP here reports RaytracingTier 1.1 + binding tier 3 (probe 2026-12-15), so DXR tests run on WARP.

## Checklist
- [x] 1. Shared math: RtMath.cs (Ggx, SpecularAlbedoLut, PcgRandom), EnvironmentDistribution.cs, RtLights.cs
- [x] 2. PathTracerShaders.cs (CSPathTrace RayQuery megakernel + composite VS/PS)
- [x] 3. PathTracer.cs (RaytracingSupport probe, BLAS cache, TLAS/dispatch, accumulation, Upload, Composite)
- [x] 4. CpuBvh.cs + CpuPathTracer.cs (CpuScene/CpuMaterial/CpuTexture/CpuVolume)
- [x] 5. Hooks done (code builds 0/0): SceneRenderer TracePass/AccumulateOffline/BuildPathTraceScene, FrameInputs.PathTrace,
      D3D12Scene3DRenderer (PhotorealEnvironment, internal ForceCpuPathTracer, IsAvailable, redraw while converging), factory.
      Removed public const RaytracerUnavailableReason; updated 2 obsolete asserts in CanvasAndBackendTests.
- [x] 6. Tests: PathTracerRenderTests 11/11 + RtMathTests 5/5 PASS on WARP (2026-12-15, session 2; cutout assert relaxed for key-light highlight)
- [x] 7. Real Intel Arc run outside the suite -> artifacts/m4/raytracer/arc-results.md (all PASS; harness source in arc-harness/*.txt)
- [x] 8. Build 0/0 + full Rendering3D tests 58/58 pass (2026-12-15). Added SM 6.5 / binding tier 2 reasons + background driver warm-up (first Arc PSO = 30 s).

## Next step
DONE. Optional: App build check (-p:Platform=x64) after other engineers land; nothing public changed in session 2.

## Gotchas
- Test runner: build, then run tests/.../bin/Debug/net10.0-windows10.0.26100.0/PreviewClone.Rendering3D.Tests.exe -class <FQN>
  (renderer note: dotnet test --filter flaky).
- Vortice: BuildRaytracingAccelerationStructureInputs{Type,Flags,DescriptorsCount,Layout,InstanceDescriptions,GeometryDescriptions[]};
  device.Options5.RaytracingTier; reflection tool: scratchpad/refl (dotnet bin/refl.dll libs <TypeName>...).
- Intel driver compiles the RayQuery megakernel ~30 s on first-ever PSO creation (then cached) -> RaytracingSupport.WarmUpDriver.
- xunit v3 exe: -class and -method filters are AND'ed; run them separately.
