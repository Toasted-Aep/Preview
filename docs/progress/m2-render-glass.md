# M2 render-glass (key: render-glass) — handoff

Owns src/PreviewClone.Rendering/**, tests/PreviewClone.Rendering.Tests/**.

## Checklist
- [done] Shaders/Glass.hlsl: VSFullscreen/VSQuad, PSDown/PSUp (dual Kawase, continuous blur depth), PSLuminance (64x1 R32), PSBand, PSCapsule (SDF, circular lighting normal + slope-limited refraction normal, Snell + dispersion, blur/sharp mix, band applied inside, adaptive tint, Fresnel rim + 1 px highlight, accent fill, drop shadow)
- [done] Internal/GlassPipeline.cs (root sig: b0 8 consts, t0/t1/t2 tables, b1 root CBV, s0) ; Internal/GlassLayout.cs (pure plan: DIP->px, per-kind bevel, intensity mapping, region = band + capsule neighbourhoods aligned to 2^levels) ; Internal/GlassPass.cs
- [done] Renderer wiring: GlassPass installed by default in ctor; reserved SRV block (GlassSrvBase=2, GlassPass.DescriptorCount=12, never given to tiles); FrameContext.Serial + CompletedFrameSerial(); CanvasPassContext += ReservedDescriptorBase/Count, CompletedFrameSerial, WaitForGpuIdle, AccentColor; luminance event queued and raised after the lock; public GlassAccentColor (default #0078D4), PollGlassLuminance(); internal GlassPass accessor
- [done] Tests: GlassPassTests (12) + GlassShowcaseTests (4, writes PNGs when PREVIEWCLONE_ARTIFACT_DIR set). Full Rendering suite 77/77 pass (WARP) — verified 2026-12-07
- [done] Screenshots: artifacts/m2/render-glass/glass-{light,dark}-i*.png

## Next step
Assignment complete. App integration (not mine): App calls SetGlassScene each layout/scroll change; casts to D3D12CanvasRenderer for GlassAccentColor (UISettings accent) and calls PollGlassLuminance() after on-demand RenderFrame until false.

## Gotchas
- python in Git Bash = Store stub (hangs) even as 'python -'; use node or the Edit tool.
- Core already has PreviewClone.Core.Geometry.PixelRect -> glass uses GlassRect.
- Circular bevel normal for refraction folds content over near the rim; refraction uses slope 2*x^2 (max d(offset)/d(depth) ~0.72 at thickness=bevel, loupe scale 1.2 -> ~0.86).
- Vortice: Map<byte>(0) only (no Range overload for Map<T>); Box(left, top, front, right, bottom, back).
- Shaders are embedded resources: rebuild Rendering after editing .hlsl.
- Build tests with -p:BuildProjectReferences=false (otherwise Core rebuilds).
