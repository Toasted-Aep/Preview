using PreviewClone.Core.Abstractions.Rendering;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace PreviewClone.Rendering;

/// <summary>
/// GPU content drawn into a <see cref="D3D12CanvasRenderer"/>'s FP16 canvas (Milestone 4 seam; the 3D viewport of
/// <c>PreviewClone.Rendering3D</c> implements it). Attach it with <see cref="D3D12CanvasRenderer.SetContent"/>.
/// </summary>
/// <remarks>
/// <para><b>When.</b> Every canvas frame (<see cref="ICanvasRenderer.RenderFrame"/>, <see cref="ICanvasRenderer.ReadbackCanvas"/>)
/// calls <see cref="RecordCanvasContent"/> on the renderer's thread, on the frame's open command list, right after the canvas
/// was cleared to the backdrop and before the tile layers are composited. The Liquid Glass pass and the present pass then
/// sample the canvas as for PDFs and images.</para>
/// <para><b>Contract.</b> On entry the canvas is in <see cref="ResourceStates.RenderTarget"/> and bound as the only render
/// target; leave it in <see cref="ResourceStates.RenderTarget"/> (transition it yourself to copy or resolve into it). The
/// canvas is linear scRGB with premultiplied alpha in <see cref="Format.R16G16B16A16_Float"/>: write scene-referred linear
/// values (1.0 = SDR white) and let the present pass tone-map. Any pipeline state, root signature, viewport and descriptor
/// heap may be changed; the renderer re-binds its own afterwards. Use your own shader-visible heaps. Per-frame GPU memory may
/// be reused once <see cref="CanvasContentContext.CompletedFrameSerial"/> reaches the <see cref="CanvasContentContext.FrameSerial"/>
/// it was recorded in.</para>
/// <para><b>Device loss.</b> <see cref="ReleaseDeviceResources"/> is called (under the renderer's lock, possibly more than once)
/// when the device is lost or the renderer is disposed; the next <see cref="RecordCanvasContent"/> may come with a new
/// device. Exceptions other than device loss are logged by the renderer and the frame continues without the content.</para>
/// </remarks>
public interface ICanvasContentSource : ICanvasContent
{
    /// <summary>Records the content into the canvas for one frame.</summary>
    /// <param name="context">The frame context.</param>
    void RecordCanvasContent(in CanvasContentContext context);

    /// <summary>Releases every device-dependent resource (idempotent).</summary>
    void ReleaseDeviceResources();
}

/// <summary>Everything a <see cref="ICanvasContentSource"/> needs for one frame.</summary>
/// <param name="Device">The shared device.</param>
/// <param name="DirectQueue">The shared direct queue the frame is submitted to.</param>
/// <param name="CommandList">The frame's open command list.</param>
/// <param name="Canvas">The canvas texture (in <see cref="ResourceStates.RenderTarget"/>).</param>
/// <param name="CanvasRtv">The canvas render target view (already bound).</param>
/// <param name="CanvasFormat">The canvas format (<see cref="Format.R16G16B16A16_Float"/>).</param>
/// <param name="Width">The canvas width in physical pixels.</param>
/// <param name="Height">The canvas height in physical pixels.</param>
/// <param name="CompositionScaleX">The horizontal DIP → physical pixel scale (DPI).</param>
/// <param name="CompositionScaleY">The vertical DIP → physical pixel scale (DPI).</param>
/// <param name="Hdr">The HDR presentation state (headroom, SDR white).</param>
/// <param name="PresentsScRgb">Whether the swap chain presents FP16 scRGB (HDR-capable) rather than 8-bit sRGB.</param>
/// <param name="FrameSerial">A number that increases with every recorded frame.</param>
/// <param name="CompletedFrameSerial">The newest frame serial whose GPU work has completed.</param>
/// <param name="DeviceGeneration">The device generation (changes after device loss).</param>
/// <param name="WaitForGpuIdle">Blocks until all previously submitted GPU work finished (rare reallocation only).</param>
public readonly record struct CanvasContentContext(
    ID3D12Device Device,
    ID3D12CommandQueue DirectQueue,
    ID3D12GraphicsCommandList CommandList,
    ID3D12Resource Canvas,
    CpuDescriptorHandle CanvasRtv,
    Format CanvasFormat,
    int Width,
    int Height,
    float CompositionScaleX,
    float CompositionScaleY,
    HdrPresentationState Hdr,
    bool PresentsScRgb,
    long FrameSerial,
    long CompletedFrameSerial,
    long DeviceGeneration,
    Action WaitForGpuIdle);
