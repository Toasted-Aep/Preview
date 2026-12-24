using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;
using Vortice.Direct3D12;

namespace PreviewClone.Rendering.Internal;

/// <summary>
/// The Milestone 2 glass seam: a GPU pass recorded by <see cref="D3D12CanvasRenderer"/> between the canvas composite and the
/// present pass of every frame (and before <see cref="D3D12CanvasRenderer.ReadbackCanvas"/>), on the same command list. The
/// Liquid Glass refraction pass (M2-DESIGN §2) implements it: it reads the FP16 canvas (pyramid over the toolbar band and
/// around the capsules) and draws the capsules back into the canvas, so the present pass tone-maps glass and content
/// together and toolbar and content can never be out of sync.
/// </summary>
/// <remarks>
/// <para>Install it with <see cref="D3D12CanvasRenderer.PostCompositePass"/>; the renderer then owns it and disposes it.</para>
/// <para>On entry the canvas is in <see cref="ResourceStates.PixelShaderResource"/> and the pass must leave it in that state.
/// The pass may change any pipeline state (root signature, PSO, viewport, render targets); the present pass re-binds
/// everything it uses. Shader-visible descriptors must come from <see cref="CanvasPassContext.ShaderResourceHeap"/> (only one
/// CBV/SRV/UAV heap can be bound); allocate them once per device generation and free them in
/// <see cref="ReleaseDeviceResources"/>. Per-frame constants come from <see cref="CanvasPassContext.Uploads"/> (valid until
/// the frame's fence completes).</para>
/// <para>To deliver per-capsule luminance, read it back through a small ring of readback buffers (1–2 frames latency) and
/// call <see cref="D3D12CanvasRenderer.RaiseGlassLuminanceSampled"/> from the render thread.</para>
/// </remarks>
internal interface ICanvasPostCompositePass : IDisposable
{
    /// <summary>Records the pass for one frame.</summary>
    /// <param name="context">The frame context.</param>
    void Record(in CanvasPassContext context);

    /// <summary>Releases every device-dependent resource (device loss, renderer disposal). The next <see cref="Record"/> may
    /// come with a new device.</summary>
    void ReleaseDeviceResources();

    /// <summary>
    /// Harvests readbacks of frames the GPU has finished (never waits) and delivers their results. Called at the start of
    /// every <see cref="Record"/> by convention and by <see cref="D3D12CanvasRenderer.PollGlassLuminance"/> between frames.
    /// </summary>
    /// <param name="completedFrameSerial">The newest frame serial whose GPU work is known to be complete.</param>
    /// <returns>Whether readbacks are still waiting for the GPU.</returns>
    bool DeliverCompletedReadbacks(long completedFrameSerial) => false;
}

/// <summary>Everything a post-composite pass needs for one frame.</summary>
/// <param name="Device">The device.</param>
/// <param name="CommandList">The open command list of the frame.</param>
/// <param name="Canvas">The FP16 linear scRGB, premultiplied canvas texture (in <see cref="ResourceStates.PixelShaderResource"/>).</param>
/// <param name="CanvasRtv">The canvas render target view.</param>
/// <param name="CanvasSrv">The canvas SRV inside <paramref name="ShaderResourceHeap"/>.</param>
/// <param name="ShaderResourceHeap">The renderer's shader-visible CBV/SRV/UAV heap (allocate/free indices for the pass's own views).</param>
/// <param name="Uploads">The frame's upload arena (constant buffers need 256-byte alignment).</param>
/// <param name="Width">The canvas width in physical pixels.</param>
/// <param name="Height">The canvas height in physical pixels.</param>
/// <param name="CompositionScaleX">The horizontal DIP → physical pixel scale.</param>
/// <param name="CompositionScaleY">The vertical DIP → physical pixel scale.</param>
/// <param name="ToolbarBandPixels">The toolbar band (full width, <see cref="GlassScene.ToolbarBandHeightDips"/> tall) in physical pixels.</param>
/// <param name="Scene">The glass scene last passed to <see cref="D3D12CanvasRenderer.SetGlassScene"/>.</param>
/// <param name="Hdr">The HDR presentation state last passed to <see cref="D3D12CanvasRenderer.SetHdrState"/>.</param>
/// <param name="FrameSerial">A number that increases with every recorded frame.</param>
/// <param name="DeviceGeneration">The device generation (changes after device loss).</param>
/// <param name="ReservedDescriptorBase">The first index of a block of <paramref name="ShaderResourceHeap"/> descriptors reserved for the
/// pass for the renderer's lifetime (never handed to tiles, so the pass's views can always be created).</param>
/// <param name="ReservedDescriptorCount">The size of the reserved descriptor block.</param>
/// <param name="CompletedFrameSerial">The newest <paramref name="FrameSerial"/> whose GPU work has completed (readbacks of that frame or
/// older can be mapped without waiting).</param>
/// <param name="WaitForGpuIdle">Blocks until all submitted GPU work finished (only for rare resource reallocation; the current
/// command list is not yet submitted and is unaffected).</param>
/// <param name="AccentColor">The sRGB accent colour of accent-filled capsules (see <see cref="D3D12CanvasRenderer.GlassAccentColor"/>).</param>
internal readonly record struct CanvasPassContext(
    ID3D12Device Device,
    ID3D12GraphicsCommandList CommandList,
    ID3D12Resource Canvas,
    CpuDescriptorHandle CanvasRtv,
    GpuDescriptorHandle CanvasSrv,
    DescriptorAllocator ShaderResourceHeap,
    UploadArena Uploads,
    int Width,
    int Height,
    float CompositionScaleX,
    float CompositionScaleY,
    RectD ToolbarBandPixels,
    GlassScene Scene,
    HdrPresentationState Hdr,
    long FrameSerial,
    long DeviceGeneration,
    int ReservedDescriptorBase,
    int ReservedDescriptorCount,
    long CompletedFrameSerial,
    Action WaitForGpuIdle,
    ColorRgba AccentColor);
