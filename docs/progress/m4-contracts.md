# M4 contracts (key: contracts) — handoff note

Owner: Core contracts + solution structure. Owns src/PreviewClone.Core/**, tests/PreviewClone.Core.Tests/**, Rendering seam,
docs/ARCHITECTURE.md, docs/MILESTONES.md, PreviewClone.slnx, new project skeletons, App csproj ProjectReference lines + composition root call.

## Checklist
- [x] 1. Core §1 additions (DTOs, ports, pure logic, prefs, AutoSaveEligibility) — Core builds 0/0. Files: Core/Scene3D/*, Core/Abstractions/Scene3D/*, Core/Abstractions/Rendering/CanvasContent.cs (+ ICanvasRenderer.SupportsContent/SetContent defaults)
- [x] 2. Skeleton projects Scene3D / Rendering3D (+ tests), slnx, App refs + DI calls (App.xaml.cs .AddPreviewCloneScene3D().AddPreviewCloneRendering3D())
- [x] 3. Rendering public seam: D3D12DeviceProvider.SharedDevice (D3D12SharedDevice record), public DeviceRemoving, HlslCompiler, ICanvasContentSource + CanvasContentContext, D3D12CanvasRenderer.SetContent/Content/SupportsContent; smoke tests in Rendering3D.Tests
- [x] 4. Core tests: tests/PreviewClone.Core.Tests/M4/*.cs (86 cases) — Core 904/904 pass. Fixed Covariance2D.ToString stack overflow (PrintMembers) + EulerXyzFromRotation pole conditioning
- [x] 5. Docs: ARCHITECTURE §1 (MSVC x64, no ARM64 C++), §2 layout, §6 (M4 approved 2026-12-14), §10 new; MILESTONES M4 table (all ⬜)
- [x] 6. Acceptance (2026-12-14 ~19:15): slnx build 0/0 → Core 904/904, Scene3D 1/1, Rendering3D 4/4 (WARP), Rendering 79/79 → slnx build 0/0 again. Logs artifacts/m4/contracts/

## Next step
ALL ITEMS DONE. Only follow-ups: the native engineer adds the C ABI summary to ARCHITECTURE §10; core change requests from layer engineers.

## Old next step (done)
Rendering seam: public D3D12DeviceProvider accessors (Device/DirectQueue/Factory, DeviceRemoving public), public HlslCompiler (DXC, any SM incl lib_6_3), public ICanvasContentSource + CanvasContentContext; D3D12CanvasRenderer.SetContent records content after backdrop clear, before tiles.

## Gotchas
- record structs with a property of their own type recurse forever in ToString: override PrintMembers.
- Spans cannot be captured by local functions (CS8175/CS9108) — use static helpers.
- System.Numerics Quaternion has no / operator; use Quaternion.Normalize.
